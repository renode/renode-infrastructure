//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.MTD;

// The caliptra-mcu-sw emulator flash controller (emulator/periph/src/flash_ctrl.rs),
// used by the MCU ROM flash boot path and the MCU runtime flash driver.
// Register layout follows registers/generated-firmware/src/primary_flash_ctrl.rs.
//
// Writing FL_CONTROL with START (only while CTRL_REGWEN.EN is set) clears
// CTRL_REGWEN.EN and, after `operationDelayUs` of virtual time, moves one
// 256-byte page between the flash array and PAGE_ADDR on the system bus
// (read/write), or erases the whole 4 KB sector holding the page (erase).
// On completion OP_STATUS gets DONE or ERR and FL_INTERRUPT_STATE gets EVENT
// or ERROR. CTRL_REGWEN.EN is restored when software clears the interrupt
// state, as in the reference emulator.
//
// PAGE_SIZE always reads back the 256-byte flash page size; the value software
// writes there is the transfer size, which must cover a whole page for an
// operation to succeed.
//
// Page transfers may only target the two DMA windows of the reference
// emulator (MCU SRAM and the ROM-dedicated RAM by default). With
// `checkDmaTargetMapped` set, a transfer whose window is not backed by a
// peripheral on the system bus also fails with a DMA address error.
//
// The flash array (64 MB by default) is kept in memory, sparse per page, starts
// erased (0xFF) and survives resets. LoadImage, LoadFileAt, Read, Write and
// SaveImage give scripts access to it.
public class Caliptra_MCU_FlashController : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_MCU_FlashController(IMachine machine, IPeripheral dmaContext = null, ulong operationDelayUs = 2,
        ulong flashSize = DefaultFlashSize,
        ulong dmaWindow0Start = 0x40000000, ulong dmaWindow0Size = 0x100000,
        ulong dmaWindow1Start = 0x50000000, ulong dmaWindow1Size = 0x40000,
        bool checkDmaTargetMapped = true) : base(machine)
    {
        if(flashSize == 0 || flashSize % SectorSize != 0 || flashSize / PageSize > uint.MaxValue)
        {
            throw new ConstructionException($"flashSize must be a non-zero multiple of the {SectorSize}-byte sector size, got 0x{flashSize:X}");
        }
        if(dmaWindow0Start + dmaWindow0Size < dmaWindow0Start || dmaWindow1Start + dmaWindow1Size < dmaWindow1Start)
        {
            throw new ConstructionException("DMA window overflows the address space");
        }
        this.dmaContext = dmaContext;
        this.operationDelayUs = operationDelayUs;
        this.checkDmaTargetMapped = checkDmaTargetMapped;
        maxPages = (uint)(flashSize / PageSize);
        dmaWindows = new[]
        {
            new DmaWindow(dmaWindow0Start, dmaWindow0Size),
            new DmaWindow(dmaWindow1Start, dmaWindow1Size),
        };
        ErrorIRQ = new GPIO();
        EventIRQ = new GPIO();
        pages = new Dictionary<uint, byte[]>();
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        controlRegisterWriteEnabled = true;
        transferSize = 0;
        // Cancel any operation still in flight.
        operationGeneration++;
        UpdateInterrupts();
        // The flash array is non-volatile, so it is not cleared here.
    }

    public void LoadImage(string path)
    {
        var data = ReadFile(path);
        if((ulong)data.Length > FlashSize)
        {
            throw new RecoverableException($"Flash image {path} is larger than the {FlashSize} byte flash");
        }
        pages.Clear();
        for(var offset = 0; offset < data.Length; offset += (int)PageSize)
        {
            var page = ErasedPage();
            Array.Copy(data, offset, page, 0, Math.Min((int)PageSize, data.Length - offset));
            pages[(uint)(offset / PageSize)] = page;
        }
        this.InfoLog("Flash image: {0} bytes from {1}", data.Length, path);
    }

    public void LoadFileAt(string path, long offset)
    {
        var data = ReadFile(path);
        Write(offset, data);
        this.InfoLog("Flash: {0} bytes from {1} at 0x{2:X}", data.Length, path, offset);
    }

    public byte[] Read(long offset, int length)
    {
        CheckRange(offset, length);
        var data = new byte[length];
        for(var i = 0; i < length;)
        {
            var pageNumber = (uint)((offset + i) / PageSize);
            var inPage = (int)((offset + i) % PageSize);
            var count = Math.Min((int)PageSize - inPage, length - i);
            Array.Copy(ReadPage(pageNumber), inPage, data, i, count);
            i += count;
        }
        return data;
    }

    public void Write(long offset, byte[] data)
    {
        CheckRange(offset, data.Length);
        for(var i = 0; i < data.Length;)
        {
            var pageNumber = (uint)((offset + i) / PageSize);
            var inPage = (int)((offset + i) % PageSize);
            var count = Math.Min((int)PageSize - inPage, data.Length - i);
            var page = ReadPage(pageNumber);
            Array.Copy(data, i, page, inPage, count);
            pages[pageNumber] = page;
            i += count;
        }
    }

    // Dumps the flash up to the last written page.
    public void SaveImage(string path)
    {
        var last = 0u;
        foreach(var pageNumber in pages.Keys)
        {
            last = Math.Max(last, pageNumber + 1);
        }
        try
        {
            using(var file = File.Create(path))
            {
                for(var pageNumber = 0u; pageNumber < last; pageNumber++)
                {
                    file.Write(ReadPage(pageNumber), 0, (int)PageSize);
                }
            }
        }
        catch(Exception e) when(e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
        {
            throw new RecoverableException($"Cannot write flash image {path}: {e.Message}");
        }
    }

    public GPIO ErrorIRQ { get; }

    public GPIO EventIRQ { get; }

    public long Size => 0x800;

    private void DefineRegisters()
    {
        Registers.InterruptState.Define(this)
            .WithFlag(0, out errorInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "ERROR")
            .WithFlag(1, out eventInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "EVENT")
            .WithReservedBits(2, 30)
            .WithWriteCallback((_, value) =>
            {
                if((value & 0x3) != 0)
                {
                    // The operation is complete once software has acknowledged it.
                    controlRegisterWriteEnabled = true;
                }
                UpdateInterrupts();
            });

        Registers.InterruptEnable.Define(this)
            .WithFlag(0, out errorInterruptEnable, name: "ERROR")
            .WithFlag(1, out eventInterruptEnable, name: "EVENT")
            .WithReservedBits(2, 30)
            .WithWriteCallback((_, __) => UpdateInterrupts());

        // Reads back the flash page size; software writes the transfer size.
        Registers.PageSize.Define(this)
            .WithValueField(0, 32, valueProviderCallback: _ => PageSize, writeCallback: (_, value) => transferSize = (uint)value, name: "PAGE_SIZE");

        Registers.PageNumber.Define(this)
            .WithValueField(0, 32, out pageNumberField, name: "PAGE_NUM");

        Registers.PageAddress.Define(this)
            .WithValueField(0, 32, out pageAddress, name: "PAGE_ADDR");

        Registers.Control.Define(this)
            .WithValueField(0, 32, out control, writeCallback: (previous, value) =>
            {
                if(!controlRegisterWriteEnabled)
                {
                    this.DebugLog("FL_CONTROL write 0x{0:X} ignored, operation pending", value);
                    control.Value = previous;
                    return;
                }
                if((value & ControlStart) == 0)
                {
                    return;
                }
                controlRegisterWriteEnabled = false;
                var generation = ++operationGeneration;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(operationDelayUs), _ =>
                {
                    if(generation == operationGeneration)
                    {
                        ProcessOperation();
                    }
                });
            }, name: "FL_CONTROL");

        Registers.OperationStatus.Define(this)
            .WithValueField(0, 32, out operationStatus, name: "OP_STATUS");

        Registers.ControlRegisterWriteEnable.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => controlRegisterWriteEnabled, name: "EN")
            .WithReservedBits(1, 31);
    }

    private void ProcessOperation()
    {
        var controlValue = (uint)control.Value;
        if((controlValue & ControlStart) == 0)
        {
            return;
        }
        var operation = (Operation)((controlValue >> ControlOperationShift) & ControlOperationMask);
        Error? error;
        switch(operation)
        {
        case Operation.Read:
            error = DoRead();
            break;
        case Operation.Write:
            error = DoWrite();
            break;
        case Operation.Erase:
            error = DoErase();
            break;
        default:
            error = Error.InvalidOperation;
            break;
        }

        if(error.HasValue)
        {
            this.WarningLog("Flash {0} of page {1} at 0x{2:X8} failed: {3}", operation, pageNumberField.Value, pageAddress.Value, error.Value);
            operationStatus.Value = (operationStatus.Value & ~OperationStatusErrorMask) | (((ulong)error.Value << OperationStatusErrorShift) & OperationStatusErrorMask);
            errorInterrupt.Value = true;
        }
        else
        {
            this.DebugLog("Flash {0} of page {1} at 0x{2:X8} done", operation, pageNumberField.Value, pageAddress.Value);
            operationStatus.Value |= OperationStatusDone;
            eventInterrupt.Value = true;
        }
        UpdateInterrupts();
    }

    private bool PageArgumentsValid()
    {
        return pageNumberField.Value < maxPages && transferSize >= PageSize;
    }

    private bool DmaAddressValid()
    {
        var address = pageAddress.Value;
        foreach(var window in dmaWindows)
        {
            if(address >= window.Start && address + PageSize <= window.Start + window.Size)
            {
                return !checkDmaTargetMapped
                    || (sysbus.WhatIsAt(address, dmaContext) != null && sysbus.WhatIsAt(address + PageSize - 1, dmaContext) != null);
            }
        }
        return false;
    }

    private Error? DoRead()
    {
        if(!PageArgumentsValid())
        {
            return Error.Read;
        }
        if(!DmaAddressValid())
        {
            return Error.DmaAddress;
        }
        sysbus.WriteBytes(ReadPage((uint)pageNumberField.Value), pageAddress.Value, false, dmaContext);
        return null;
    }

    private Error? DoWrite()
    {
        if(!PageArgumentsValid())
        {
            return Error.Write;
        }
        if(!DmaAddressValid())
        {
            return Error.DmaAddress;
        }
        // As in the reference emulator, the page is replaced rather than ANDed into.
        pages[(uint)pageNumberField.Value] = sysbus.ReadBytes(pageAddress.Value, (int)PageSize, false, dmaContext);
        return null;
    }

    private Error? DoErase()
    {
        if(!PageArgumentsValid())
        {
            return Error.Erase;
        }
        var pageNumber = (uint)pageNumberField.Value;
        var first = pageNumber - pageNumber % PagesPerSector;
        for(var n = first; n < first + PagesPerSector; n++)
        {
            pages.Remove(n);
        }
        return null;
    }

    private byte[] ReadPage(uint pageNumber)
    {
        return pages.TryGetValue(pageNumber, out var page) ? (byte[])page.Clone() : ErasedPage();
    }

    private void CheckRange(long offset, int length)
    {
        if(offset < 0 || length < 0 || (ulong)offset + (ulong)length > FlashSize)
        {
            throw new RecoverableException($"0x{length:X} bytes at 0x{offset:X} do not fit in the {FlashSize} byte flash");
        }
    }

    private ulong FlashSize => (ulong)maxPages * PageSize;

    private void UpdateInterrupts()
    {
        ErrorIRQ.Set(errorInterrupt.Value && errorInterruptEnable.Value);
        EventIRQ.Set(eventInterrupt.Value && eventInterruptEnable.Value);
    }

    private static byte[] ReadFile(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch(Exception e)
        {
            throw new RecoverableException($"Cannot read {path}: {e.Message}");
        }
    }

    private static byte[] ErasedPage()
    {
        var page = new byte[PageSize];
        Array.Fill(page, (byte)0xFF);
        return page;
    }

    private bool controlRegisterWriteEnabled;
    private ulong operationGeneration;
    private uint transferSize;

    private IFlagRegisterField errorInterrupt;
    private IFlagRegisterField eventInterrupt;
    private IFlagRegisterField errorInterruptEnable;
    private IFlagRegisterField eventInterruptEnable;
    private IValueRegisterField pageNumberField;
    private IValueRegisterField pageAddress;
    private IValueRegisterField control;
    private IValueRegisterField operationStatus;

    private readonly Dictionary<uint, byte[]> pages;
    private readonly IPeripheral dmaContext;
    private readonly ulong operationDelayUs;
    private readonly bool checkDmaTargetMapped;
    private readonly uint maxPages;
    private readonly DmaWindow[] dmaWindows;

    private const uint ControlStart = 1u << 0;
    private const int ControlOperationShift = 1;
    private const uint ControlOperationMask = 0x3;

    private const ulong OperationStatusDone = 1u << 0;
    private const int OperationStatusErrorShift = 1;
    private const ulong OperationStatusErrorMask = 0x7u << OperationStatusErrorShift;

    private const uint PageSize = 256;
    private const uint SectorSize = 4096;
    private const uint PagesPerSector = SectorSize / PageSize;
    private const ulong DefaultFlashSize = 64 * 1024 * 1024;

    private struct DmaWindow
    {
        public DmaWindow(ulong start, ulong size)
        {
            Start = start;
            Size = size;
        }

        public ulong Start { get; }

        public ulong Size { get; }
    }

    private enum Operation
    {
        Read = 1,
        Write = 2,
        Erase = 3,
    }

    private enum Error
    {
        Read = 0,
        Write = 1,
        Erase = 2,
        InvalidOperation = 3,
        DmaAddress = 4,
    }

    private enum Registers
    {
        InterruptState = 0x00,
        InterruptEnable = 0x04,
        PageSize = 0x08,
        PageNumber = 0x0C,
        PageAddress = 0x10,
        Control = 0x14,
        OperationStatus = 0x18,
        ControlRegisterWriteEnable = 0x1C,
    }
}
