//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

#nullable enable

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public class SiFive_GPIO : BaseGPIOPort, IDoubleWordPeripheral, IKnownSize
    {
        public SiFive_GPIO(IMachine machine) : base(machine, NumberOfPins)
        {
            locker = new object();

            var registersMap = new Dictionary<long, DoubleWordRegister>
            {
                // Put before PinValue to avoid CS8602
                {(long)Registers.PinInputEnable, new DoubleWordRegister(this)
                    .WithFlags(0, NumberOfPins, out inputEnable)
                },
                {(long)Registers.PinValue, new DoubleWordRegister(this)
                    .WithFlags(0, NumberOfPins, FieldMode.Read, valueProviderCallback: (pin, _) => inputEnable[pin].Value && State[pin])
                },
                {(long)Registers.PinOutputEnable, new DoubleWordRegister(this)
                    .WithFlags(0, NumberOfPins, out outputEnable, changeCallback: (pin, _, __) => UpdateOutput(pin))
                },
                {(long)Registers.OutputPortValue, new DoubleWordRegister(this)
                    .WithFlags(0, NumberOfPins, out outputValue, changeCallback: (pin, _, __) => UpdateOutput(pin))
                },
                {(long)Registers.FallInterruptPending, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out fallInterruptPending, FieldMode.Read | FieldMode.WriteOneToClear)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.FallInterruptEnable, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out fallInterruptEnable)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.RiseInterruptPending, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out riseInterruptPending, FieldMode.Read | FieldMode.WriteOneToClear)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.RiseInterruptEnable, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out riseInterruptEnable)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.HighInterruptPending, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out highInterruptPending, FieldMode.Read | FieldMode.WriteOneToClear)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.HighInterruptEnable, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out highInterruptEnable)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.LowInterruptPending, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out lowInterruptPending, FieldMode.Read | FieldMode.WriteOneToClear)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                },
                {(long)Registers.LowInterruptEnable, new DoubleWordRegister(this)
                    .WithFlags(0, 32, out lowInterruptEnable)
                    .WithWriteCallback((_, __) =>
                    {
                        UpdateInterrupts();
                    })
                }
            };

            registers = new DoubleWordRegisterCollection(this, registersMap);
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                return registers.Read(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                registers.Write(offset, value);
            }
        }

        public override void OnGPIO(int number, bool value)
        {
            if(!CheckPinNumber(number))
            {
                return;
            }

            lock(locker)
            {
                externalPinLevels[number] = value;
                if(!outputEnable[number].Value)
                {
                    UpdatePinState(number, value);
                }
            }
        }

        public override void Reset()
        {
            lock(locker)
            {
                base.Reset();
                registers.Reset();
                Array.Clear(externalPinLevels, 0, externalPinLevels.Length);
                foreach(var irq in IRQs)
                {
                    irq.Unset();
                }
            }
        }

        public long Size => 0x1000;

        public readonly GPIO[] IRQs = Enumerable.Range(0, NumberOfPins).Select(_ => new GPIO()).ToArray();

        private void UpdateInterrupts()
        {
            for(var i = 0; i < State.Length; i++)
            {
                var value = State[i];
                highInterruptPending[i].Value = value;
                lowInterruptPending[i].Value = !value;
            }

            for(var i = 0; i < NumberOfPins; i++)
            {
                var falling = fallInterruptEnable[i].Value && fallInterruptPending[i].Value;
                var rising = riseInterruptEnable[i].Value && riseInterruptPending[i].Value;
                var high = highInterruptEnable[i].Value && highInterruptPending[i].Value;
                var low = lowInterruptEnable[i].Value && lowInterruptPending[i].Value;

                IRQs[i].Set(falling || rising || high || low);
            }
        }

        private void UpdateOutput(int pin)
        {
            var enabled = outputEnable[pin].Value;
            var value = enabled && outputValue[pin].Value;
            UpdatePinState(pin, enabled ? value : externalPinLevels[pin]);
            Connections[pin].Set(value);
        }

        private void UpdatePinState(int pin, bool value)
        {
            var previousValue = State[pin];
            State[pin] = value;

            // Edge pending flags are latched on every transition, regardless of whether the interrupt is enabled.
            if(!previousValue && value)
            {
                riseInterruptPending[pin].Value = true;
            }
            else if(previousValue && !value)
            {
                fallInterruptPending[pin].Value = true;
            }
            UpdateInterrupts();
        }

        private readonly IFlagRegisterField[] inputEnable;
        private readonly IFlagRegisterField[] outputEnable;
        private readonly IFlagRegisterField[] outputValue;

        private readonly IFlagRegisterField[] fallInterruptEnable;
        private readonly IFlagRegisterField[] fallInterruptPending;
        private readonly IFlagRegisterField[] riseInterruptEnable;
        private readonly IFlagRegisterField[] riseInterruptPending;
        private readonly IFlagRegisterField[] highInterruptEnable;
        private readonly IFlagRegisterField[] highInterruptPending;
        private readonly IFlagRegisterField[] lowInterruptEnable;
        private readonly IFlagRegisterField[] lowInterruptPending;

        private readonly DoubleWordRegisterCollection registers;
        private readonly object locker;
        private readonly bool[] externalPinLevels = new bool[NumberOfPins];

        private const int NumberOfPins = 32;

        private enum Registers : long
        {
            PinValue = 0x00,
            PinInputEnable = 0x04,
            PinOutputEnable = 0x08,
            OutputPortValue = 0x0C,
            InternalPullUpEnable = 0x10,
            PinDriveStrength = 0x14,
            RiseInterruptEnable = 0x18,
            RiseInterruptPending = 0x1C,
            FallInterruptEnable = 0x20,
            FallInterruptPending = 0x24,
            HighInterruptEnable = 0x28,
            HighInterruptPending = 0x2C,
            LowInterruptEnable = 0x30,
            LowInterruptPending = 0x34,
            HwIOFunctionEnable = 0x38,
            HwIOFunctionSelect = 0x3C,
            OutputXor = 0x40
        }
    }
}
