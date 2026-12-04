//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;

namespace Antmicro.Renode.Peripherals
{
    public class SimpleDMA : BasicDoubleWordPeripheral, IKnownSize
    {
        public SimpleDMA(IMachine machine) : base(machine)
        {
            Registers.Data.Define(this)
                .WithValueField(0, 32, out data);

            Registers.WriteTo.Define(this)
                .WithValueField(0, 32, FieldMode.Write,
                    writeCallback: (_, address) =>
                    {
                        BusController.WriteDoubleWord(address, (uint)data.Value);
                    }
                );

            Registers.ReadFrom.Define(this)
                .WithValueField(0, 32, FieldMode.Write,
                    writeCallback: (_, address) =>
                    {
                        data.Value = BusController.ReadDoubleWord(address);
                    }
                );
        }

        public long Size => 0x100;

        private readonly IValueRegisterField data;

        private enum Registers : long
        {
            Data = 0x0,
            WriteTo = 0x04,
            ReadFrom = 0x08
        }
    }
}