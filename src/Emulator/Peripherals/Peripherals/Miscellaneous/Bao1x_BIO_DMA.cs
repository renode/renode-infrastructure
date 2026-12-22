//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The addresses of the host, from 0x40000000 to 0x7fffffff, as a BIO core sees them:
    // through the windows of the BIO.
    public class Bao1x_BIO_DMA : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public Bao1x_BIO_DMA(IMachine machine, Bao1x_BIO bio, ICPU host)
        {
            machineOfBus = machine;
            this.bio = bio;
            this.host = host;
        }

        public byte ReadByte(long offset)
        {
            return SystemBus.ReadByte(bio.Translate(Start + (ulong)offset), host);
        }

        public void WriteByte(long offset, byte value)
        {
            SystemBus.WriteByte(bio.Translate(Start + (ulong)offset), value, host);
        }

        public ushort ReadWord(long offset)
        {
            return SystemBus.ReadWord(bio.Translate(Start + (ulong)offset), host);
        }

        public void WriteWord(long offset, ushort value)
        {
            SystemBus.WriteWord(bio.Translate(Start + (ulong)offset), value, host);
        }

        public uint ReadDoubleWord(long offset)
        {
            return SystemBus.ReadDoubleWord(bio.Translate(Start + (ulong)offset), host);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            SystemBus.WriteDoubleWord(bio.Translate(Start + (ulong)offset), value, host);
        }

        public void Reset()
        {
        }

        public long Size => 0x40000000;

        private IBusController SystemBus => machineOfBus.GetSystemBus(this);

        private readonly IMachine machineOfBus;
        private readonly Bao1x_BIO bio;
        private readonly ICPU host;

        private const ulong Start = 0x40000000;
    }
}
