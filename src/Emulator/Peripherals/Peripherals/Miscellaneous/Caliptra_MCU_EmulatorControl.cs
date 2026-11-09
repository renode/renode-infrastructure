//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

// The caliptra-mcu-sw emulator control block (emulator/periph/src/emu_ctrl.rs).
// A 32-bit store of an exit code to EXIT ends the reference emulator; the MCU
// ROM and runtime use it from their fatal error handlers and exit paths.
// EXIT reads as 0.
//
// Here the code is logged (as an error when non-zero) and latched in ExitCode
// and Exited so that scripts and tests can check it, ExitRequested is raised,
// and `cpu` (if set) is halted, since the firmware does not stop on its own
// after the store. With `pauseOnExit` set, the emulation is paused as well.
//
// Only the EXIT register at offset 0 is decoded. The reference emulator maps
// just those 4 bytes; the 4 KB window reported by Size is the granule the
// block is placed in on the MCU bus, and accesses to the rest of it are
// reported as unhandled.
public class Caliptra_MCU_EmulatorControl : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_MCU_EmulatorControl(IMachine machine, ICPU cpu = null, bool pauseOnExit = false) : base(machine)
    {
        this.cpu = cpu;
        this.pauseOnExit = pauseOnExit;
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        ExitCode = 0;
        Exited = false;
    }

    public event Action<uint> ExitRequested;

    public uint ExitCode { get; private set; }

    public bool Exited { get; private set; }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.Exit.Define(this)
            .WithValueField(0, 32, FieldMode.Write, writeCallback: (_, value) => Exit((uint)value), name: "EXIT");
    }

    private void Exit(uint code)
    {
        ExitCode = code;
        Exited = true;
        this.Log(code == 0 ? LogLevel.Info : LogLevel.Error, "MCU exit code: 0x{0:X8}", code);
        if(cpu != null)
        {
            cpu.IsHalted = true;
        }
        ExitRequested?.Invoke(code);
        if(pauseOnExit)
        {
            machine.PauseAndRequestEmulationPause();
        }
    }

    private readonly ICPU cpu;
    private readonly bool pauseOnExit;

    private enum Registers
    {
        Exit = 0x0,
    }
}
