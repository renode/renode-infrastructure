//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class BitAccess : BasicBusPeripheral, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral
    {
        public BitAccess(IMachine machine, ulong address, BitAccessMode mode) : base(machine)
        {
            this.address = address;
            switch(mode)
            {
            case BitAccessMode.Set:
                operation = (register, mask) => (register | mask);
                break;
            case BitAccessMode.Clear:
                operation = (register, mask) => (register & ~mask);
                break;
            }
        }

        public override void Reset()
        {
            // intentionally left empty
        }

        public byte ReadByte(long offset)
        {
            this.Log(LogLevel.Warning, "Reading from BitAccess is not supported.");
            return 0x0;
        }

        public void WriteByte(long offset, byte mask)
        {
            BusController.WriteByte(address + (ulong)offset, (byte)operation(BusController.ReadByte(address + (ulong)offset), mask));
        }

        public ushort ReadWord(long offset)
        {
            this.Log(LogLevel.Warning, "Reading from BitAccess is not supported.");
            return 0;
        }

        public void WriteWord(long offset, ushort mask)
        {
            BusController.WriteWord(address + (ulong)offset, (ushort)operation(BusController.ReadWord(address + (ulong)offset), mask));
        }

        public uint ReadDoubleWord(long offset)
        {
            this.Log(LogLevel.Warning, "Reading from BitAccess is not supported.");
            return 0;
        }

        public void WriteDoubleWord(long offset, uint mask)
        {
            BusController.WriteDoubleWord(address + (ulong)offset, (uint)operation(BusController.ReadDoubleWord(address + (ulong)offset), mask));
        }

        private readonly ulong address;
        private readonly Func<uint, uint, uint> operation;

        public enum BitAccessMode
        {
            Set,
            Clear,
        }
    }
}