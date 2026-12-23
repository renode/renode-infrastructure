//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 GPIO matrix (31 pins).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gpio_reg.h
//     OUT 0x04 (+W1TS 0x08, W1TC 0x0C), ENABLE 0x20 (+0x24, 0x28), IN 0x3C,
//     STATUS 0x44 (+0x48, 0x4C), PCPU_INT 0x5C, PIN_n 0x74 + 4n, FUNC_IN_SEL 0x154 + 4s,
//     FUNC_OUT_SEL 0x554 + 4n, CLOCK_GATE 0x62C, DATE 0x6FC
//     PIN_n: INT_TYPE bits 9:7, INT_ENA bits 17:13
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/soc_caps.h (SOC_GPIO_PIN_COUNT = 31)
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/gpio_ll.h
//   ESP32-C6 TRM, chapter "IO MUX and GPIO Matrix"
//
// - output of pin n (Connections[n]) = OUT[n] if ENABLE[n] and FUNC_OUT_SEL[n] = 128 (plain GPIO),
//   else the peripheral signal set by SetPeripheralOutput (LEDC...), else the input level;
// - input of pin n: OnGPIO(n, level) (button, sensor interrupt...), idle level set with SetIdleLevel;
// - IN = pin level; per-pin interrupts (edges / levels), STATUS, IRQ output (source 30);
// - peripheral input signal s (FUNC_IN_SEL s: IN_SEL 5:0, inverted 6, through the matrix 7): GetInputSignal(s),
//   the level of the selected pin or the constant 1 (0x38) / 0 (0x3C); PinChanged is raised on every pin change.
// The pad (IO_MUX: pull-up, drive strength, function) is not modeled.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public class ESP32C6_GPIO : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput,
        IRegisterablePeripheral<IGPIOReceiver, NumberRegistrationPoint<int>>,
        IRegisterablePeripheral<IGPIOSender, NumberRegistrationPoint<int>>
    {
        public ESP32C6_GPIO(IMachine machine) : base(machine)
        {
            IRQ = new GPIO();
            var outputs = new Dictionary<int, IGPIO>();
            for(var i = 0; i < PinCount; i++)
            {
                outputs[i] = new GPIO();
            }
            Connections = outputs;
            DefineRegisters();
            Reset();
        }

        /// <summary>Level of the peripheral input signal s (gpio_sig_map.h) through the GPIO matrix.</summary>
        public bool GetInputSignal(int signal)
        {
            if(signal < 0 || signal >= InputSignalCount || inSel[signal] == null || (inSel[signal].Value & 0x80) == 0)
            {
                return false;
            }
            var cfg = inSel[signal].Value;
            var source = (int)(cfg & 0x3F);
            var level = source == ConstOneInput ? true : source == ConstZeroInput ? false : source < PinCount && PinLevel(source);
            return level ^ ((cfg & 0x40) != 0);
        }

        /// <summary>Pin selected for the peripheral input signal s, -1 when not routed through the matrix.</summary>
        public int GetInputPin(int signal)
        {
            if(signal < 0 || signal >= InputSignalCount || inSel[signal] == null || (inSel[signal].Value & 0x80) == 0)
            {
                return -1;
            }
            return (int)(inSel[signal].Value & 0x3F);
        }

        /// <summary>Peripheral output signal routed to a pin (FUNC_OUT_SEL, gpio_sig_map.h), 128 = plain GPIO.</summary>
        public int GetOutputSignal(int pin)
        {
            return pin < 0 || pin >= PinCount || outSel[pin] == null ? -1 : (int)outSel[pin].Value;
        }

        public override void Reset()
        {
            base.Reset();
            for(var i = 0; i < PinCount; i++)
            {
                inputLevel[i] = idleLevel[i];
                peripheralDriven[i] = false;
                peripheralLevel[i] = false;
            }
            status = 0;
            UpdateAll();
        }

        // Allows "led: Miscellaneous.LED @ gpio 4" (LEDs, buttons... as children of this port)
        public void Register(IGPIOReceiver peripheral, NumberRegistrationPoint<int> registrationPoint)
        {
            Machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
        }

        public void Unregister(IGPIOReceiver peripheral)
        {
            Machine.UnregisterAsAChildOf(this, peripheral);
        }

        // Allows "button: Miscellaneous.Button @ gpio 9" (the button then drives the input with "-> gpio@9")
        public void Register(IGPIOSender peripheral, NumberRegistrationPoint<int> registrationPoint)
        {
            Machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
        }

        public void Unregister(IGPIOSender peripheral)
        {
            Machine.UnregisterAsAChildOf(this, peripheral);
        }

        /// <summary>Input level of an undriven pin (e.g. external pull-up = true).</summary>
        public void SetIdleLevel(int pin, bool level)
        {
            idleLevel[pin] = level;
            inputLevel[pin] = level;
            UpdateAll();
        }

        /// <summary>Output signal of a peripheral routed to the pin (LEDC, UART...). null releases the pin.</summary>
        public void SetPeripheralOutput(int pin, bool? level)
        {
            peripheralDriven[pin] = level.HasValue;
            peripheralLevel[pin] = level ?? false;
            UpdatePin(pin);
        }

        /// <summary>Current level of a pin (monitor and tests).</summary>
        public bool GetPinLevel(int pin) => PinLevel(pin);

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= PinCount)
            {
                return;
            }
            var old = PinLevel(number);
            inputLevel[number] = value;
            var now = PinLevel(number);
            CheckInterrupt(number, old, now);
            UpdatePin(number);
        }

        public long Size => 0x800;

        public GPIO IRQ { get; }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        /// <summary>Raised with the pin number when the level of a pin changes (peripheral inputs: PCNT...).</summary>
        public event Action<int> PinChanged;

        private void DefineRegisters()
        {
            Registers.Out.Define(this)
                .WithValueField(0, PinCount, out outReg, name: "OUT", changeCallback: (_, __) => UpdateAll())
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.OutW1ts.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "OUT_W1TS", writeCallback: (_, v) => { outReg.Value |= v; UpdateAll(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.OutW1tc.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "OUT_W1TC", writeCallback: (_, v) => { outReg.Value &= ~v; UpdateAll(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.Enable.Define(this)
                .WithValueField(0, PinCount, out enableReg, name: "ENABLE", changeCallback: (_, __) => UpdateAll())
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.EnableW1ts.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "ENABLE_W1TS", writeCallback: (_, v) => { enableReg.Value |= v; UpdateAll(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.EnableW1tc.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "ENABLE_W1TC", writeCallback: (_, v) => { enableReg.Value &= ~v; UpdateAll(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            // STRAP 0x38: GPIO8 = 1, GPIO9 = 1 -> normal SPI boot (TRM "Chip Boot Control")
            Registers.Strap.Define(this, 0x0C).WithValueField(0, 16, FieldMode.Read, name: "STRAPPING").WithReservedBits(16, 16);
            Registers.In.Define(this)
                .WithValueField(0, PinCount, FieldMode.Read, name: "IN", valueProviderCallback: _ =>
                {
                    ulong v = 0;
                    for(var i = 0; i < PinCount; i++)
                    {
                        if(PinLevel(i))
                        {
                            v |= 1UL << i;
                        }
                    }
                    return v;
                })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.Status.Define(this)
                .WithValueField(0, PinCount, name: "STATUS", valueProviderCallback: _ => status,
                    writeCallback: (_, v) => { status = (uint)v; UpdateIrq(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.StatusW1ts.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "STATUS_W1TS", writeCallback: (_, v) => { status |= (uint)v; UpdateIrq(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.StatusW1tc.Define(this)
                .WithValueField(0, PinCount, FieldMode.Write, name: "STATUS_W1TC", writeCallback: (_, v) => { status &= ~(uint)v; UpdateLevelInterrupts(); UpdateIrq(); })
                .WithReservedBits(PinCount, 32 - PinCount);
            Registers.PcpuInt.Define(this)
                .WithValueField(0, PinCount, FieldMode.Read, name: "PROCPU_INT", valueProviderCallback: _ => CpuInterruptMask())
                .WithReservedBits(PinCount, 32 - PinCount);

            for(var n = 0; n < PinCount; n++)
            {
                var pin = n;
                ((Registers)((long)Registers.Pin0 + 4 * pin)).Define(this)
                    .WithValueField(0, 7, name: "SYNC_PAD_DRIVER")
                    .WithValueField(7, 3, out intType[pin], name: "INT_TYPE", changeCallback: (_, __) => { UpdateLevelInterrupts(); UpdateIrq(); })
                    .WithValueField(10, 3, name: "WAKEUP_CFG")
                    .WithValueField(13, 5, out intEna[pin], name: "INT_ENA", changeCallback: (_, __) => UpdateIrq())
                    .WithReservedBits(18, 14);
                ((Registers)((long)Registers.FuncOutSel0 + 4 * pin)).Define(this, 0x80)
                    .WithValueField(0, 8, out outSel[pin], name: "OUT_SEL", changeCallback: (_, __) => UpdatePin(pin))
                    .WithValueField(8, 4, name: "INV_OEN_SEL")
                    .WithReservedBits(12, 20);
            }
            // FUNC_IN_SEL 0x154..0x550: routing of peripheral input signals (GetInputSignal)
            for(var s = 0; s < InputSignalCount; s++)
            {
                ((Registers)((long)Registers.FuncInSel0 + 4 * s)).Define(this)
                    .WithValueField(0, 8, out inSel[s], name: "IN_SEL_CFG")
                    .WithReservedBits(8, 24);
            }
            Registers.ClockGate.Define(this, 1).WithFlag(0, name: "CLK_EN").WithReservedBits(1, 31);
            Registers.Date.Define(this, 0x2201120).WithValueField(0, 28, name: "DATE").WithReservedBits(28, 4);
        }

        private bool OutputDriven(int pin)
        {
            return outSel[pin] != null && outSel[pin].Value == SimpleGpioOut && (enableReg.Value & (1UL << pin)) != 0;
        }

        private bool PinLevel(int pin)
        {
            if(outReg == null)
            {
                return inputLevel[pin];
            }
            if(OutputDriven(pin))
            {
                return (outReg.Value & (1UL << pin)) != 0;
            }
            if(peripheralDriven[pin])
            {
                return peripheralLevel[pin];
            }
            return inputLevel[pin];
        }

        private void CheckInterrupt(int pin, bool old, bool now)
        {
            if(intType[pin] == null)
            {
                return;
            }
            // gpio_ll_set_intr_type: 1 rising edge, 2 falling edge, 3 both, 4 low level, 5 high level
            var t = intType[pin].Value;
            var fire = (t == 1 && !old && now) || (t == 2 && old && !now) || (t == 3 && old != now) || (t == 4 && !now) || (t == 5 && now);
            if(fire)
            {
                status |= 1u << pin;
                UpdateIrq();
            }
        }

        private void UpdateLevelInterrupts()
        {
            for(var i = 0; i < PinCount; i++)
            {
                if(intType[i] == null)
                {
                    return;
                }
                var t = intType[i].Value;
                var level = PinLevel(i);
                if((t == 4 && !level) || (t == 5 && level))
                {
                    status |= 1u << i;
                }
            }
        }

        private ulong CpuInterruptMask()
        {
            ulong mask = 0;
            for(var i = 0; i < PinCount; i++)
            {
                // INT_ENA bit 0 (register bit 13): interrupt to the HP CPU (GPIO_LL_PRO_CPU_INTR_ENA)
                if(intEna[i] != null && (intEna[i].Value & 0x1) != 0 && (status & (1u << i)) != 0)
                {
                    mask |= 1UL << i;
                }
            }
            return mask;
        }

        private void UpdateIrq()
        {
            IRQ.Set(CpuInterruptMask() != 0);
        }

        private void UpdatePin(int pin)
        {
            var old = Connections[pin].IsSet;
            var now = PinLevel(pin);
            Connections[pin].Set(now);
            if(old != now)
            {
                PinChanged?.Invoke(pin);
            }
        }

        private void UpdateAll()
        {
            if(outReg == null || enableReg == null)
            {
                return;
            }
            for(var i = 0; i < PinCount; i++)
            {
                var old = Connections[i].IsSet;
                var now = PinLevel(i);
                if(old != now)
                {
                    CheckInterrupt(i, old, now);
                }
                Connections[i].Set(now);
                if(old != now)
                {
                    PinChanged?.Invoke(i);
                }
            }
        }

        private IValueRegisterField outReg;

        private IValueRegisterField enableReg;

        private uint status;

        private readonly bool[] inputLevel = new bool[PinCount];

        private readonly bool[] idleLevel = new bool[PinCount];

        private readonly bool[] peripheralDriven = new bool[PinCount];

        private readonly bool[] peripheralLevel = new bool[PinCount];

        private readonly IValueRegisterField[] intType = new IValueRegisterField[PinCount];

        private readonly IValueRegisterField[] intEna = new IValueRegisterField[PinCount];

        private readonly IValueRegisterField[] outSel = new IValueRegisterField[PinCount];

        private readonly IValueRegisterField[] inSel = new IValueRegisterField[InputSignalCount];

        private const int PinCount = 31;     // SOC_GPIO_PIN_COUNT

        private const ulong SimpleGpioOut = 0x80; // SIG_GPIO_OUT_IDX = 128

        private const int InputSignalCount = 128;

        private const int ConstOneInput = 0x38, ConstZeroInput = 0x3C;   // soc/gpio_pins.h

        private enum Registers : long
        {
            Out = 0x04,
            OutW1ts = 0x08,
            OutW1tc = 0x0C,
            Enable = 0x20,
            EnableW1ts = 0x24,
            EnableW1tc = 0x28,
            Strap = 0x38,
            In = 0x3C,
            Status = 0x44,
            StatusW1ts = 0x48,
            StatusW1tc = 0x4C,
            PcpuInt = 0x5C,
            Pin0 = 0x74,
            FuncInSel0 = 0x154,
            FuncOutSel0 = 0x554,
            ClockGate = 0x62C,
            Date = 0x6FC,
        }
    }
}
