//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.SPI.NORFlash;

namespace Antmicro.Renode.Peripherals.SPI
{
    // XMC XM25QH serial NOR flash (XM25QH32, XM25QH64, ...): JEDEC ID 20 40 and the capacity code of its size.
    // On top of GenericSpiFlash: status register 2, read with 35 and written as the second byte of 01 (the way
    // ESP-IDF's bootloader reads and clears the protection bits of a chip it has no driver for), programming that
    // clears bits only (AND with the array), and chip erase only with the write enable latch set. The protection
    // bits are storage and protect nothing. Status register 2 keeps its bits over a reset, as the non-volatile bits
    // of the chip do.
    public class XMC_XM25QH : GenericSpiFlash
    {
        public XMC_XM25QH(MappedMemory underlyingMemory)
            : base(underlyingMemory, manufacturerId: ManufacturerId, memoryType: MemoryType,
                   writeStatusCanSetWriteEnable: false)
        {
            statusRegister2 = new ByteRegister(this)
                .WithFlag(0, name: "SRP1 (status register protect 1)")
                .WithFlag(1, name: "QE (quad enable)")
                .WithValueField(2, 6, name: "STATUS2");
        }

        protected override void WriteToMemory(byte val)
        {
            if(!TryVerifyWriteToMemory(out var position))
            {
                return;
            }
            var currentVal = underlyingMemory.ReadByte(position);
            underlyingMemory.WriteByte(position, (byte)(val & currentVal));
        }

        protected override void RecognizeOperation(byte firstByte)
        {
            switch(firstByte)
            {
            case (byte)Commands.ChipErase:
            case (byte)Commands.BulkErase:
                // As a die erase: GenericSpiFlash checks the write enable latch, erases the array once the command is
                // decoded and clears the latch at the end of the transfer
                currentOperation.Operation = DecodedOperation.OperationType.Erase;
                currentOperation.EraseSize = DecodedOperation.OperationEraseSize.Die;
                currentOperation.State = DecodedOperation.OperationState.HandleNoDataCommand;
                break;
            case ReadStatusRegister2Command:
                currentOperation.Operation = DecodedOperation.OperationType.ReadRegister;
                currentOperation.Register = (uint)InternalRegisters.Status2;
                currentOperation.State = DecodedOperation.OperationState.HandleCommand;
                currentOperation.DummyBytesRemaining = 0;
                break;
            default:
                base.RecognizeOperation(firstByte);
                return;
            }
            this.Log(LogLevel.Noisy, "Decoded operation: {0}, write enabled {1}", currentOperation, WriteEnable);
        }

        protected override byte ReadRegister(Register register)
        {
            if((uint)register == (uint)InternalRegisters.Status2)
            {
                return statusRegister2.Read();
            }
            return base.ReadRegister(register);
        }

        // 01 writes status register 1, then status register 2
        protected override void WriteRegister(Register register, byte data)
        {
            if(register != Register.Status)
            {
                base.WriteRegister(register, data);
                return;
            }

            if(!WriteEnable)
            {
                this.Log(LogLevel.Error, "Trying to write a register, but write enable latch is not set");
                return;
            }

            switch(currentOperation.CommandBytesHandled)
            {
            case 0:
                statusRegister.Write(0, data);
                break;
            case 1:
                statusRegister2.Write(0, data);
                break;
            default:
                this.Log(LogLevel.Warning, "Trying to write the status registers with more than 2 bytes");
                break;
            }
        }

        private readonly ByteRegister statusRegister2;

        private const byte ManufacturerId = 0x20;
        private const byte MemoryType = 0x40;
        private const byte ReadStatusRegister2Command = 0x35;

        private enum InternalRegisters : uint
        {
            Status2 = Register.FirstNonstandardRegister,
        }
    }
}
