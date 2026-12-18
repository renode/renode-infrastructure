//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class RTS5817_OTP : BasicDoubleWordPeripheral, IKnownSize
    {
        public RTS5817_OTP(IMachine machine) : base(machine)
        {
            cfgRegisters = new DoubleWordRegisterCollection(this, BuildCfgRegisterMap());
        }

        public override void Reset()
        {
            base.Reset();
            cfgRegisters.Reset();
        }

        public long Size => 0x600;

        public override uint ReadDoubleWord(long offset)
        {
            return ReadDoubleWordFromOtp(offset);
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            WriteDoubleWordToOtp(offset, value);
        }

        [ConnectionRegion("otp")]
        public uint ReadDoubleWordFromOtp(long offset)
        {
            if(offset + sizeof(uint) > OtpCellsSize)
            {
                this.Log(LogLevel.Debug, "Unimplemented read from the OCOTP offset 0x{0:X}", offset);
                return 0;
            }

            return (uint)(otpCells[offset]
                | otpCells[offset + 1] << 8
                | otpCells[offset + 2] << 16
                | otpCells[offset + 3] << 24);
        }

        [ConnectionRegion("otp")]
        public void WriteDoubleWordToOtp(long offset, uint value)
        {
            if(offset + sizeof(uint) > OtpCellsSize)
            {
                this.Log(LogLevel.Debug, "Unimplemented write to the OCOTP offset 0x{0:X}", offset);
                return;
            }

            for(var i = 0; i < sizeof(uint); i++)
            {
                // OTP cells can only be programmed from 0 to 1, writing a 0 has no effect.
                otpCells[offset + i] |= (byte)(value >> (8 * i));
            }
        }

        [ConnectionRegion("cfg")]
        public uint ReadDoubleWordFromCfg(long offset)
        {
            return cfgRegisters.Read(offset);
        }

        [ConnectionRegion("cfg")]
        public void WriteDoubleWordToCfg(long offset, uint value)
        {
            cfgRegisters.Write(offset, value);
        }

        private Dictionary<long, DoubleWordRegister> BuildCfgRegisterMap()
        {
            return new Dictionary<long, DoubleWordRegister>
            {
                {(long)CfgRegisters.Status, new DoubleWordRegister(this)
                    // 1 while the PUFrt hard macro is in sleep mode; the macro is always active here
                    .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => false, name: "BUSY")
                    .WithReservedBits(1, 31)
                },
            };
        }

        private readonly byte[] otpCells = new byte[OtpCellsSize];

        private readonly DoubleWordRegisterCollection cfgRegisters;

        private const int OtpCellsSize = 0x300;

        private enum CfgRegisters : long
        {
            Status = 0x20,
        }
    }
}
