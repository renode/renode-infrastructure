//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Bus.Wrappers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // Every generation: the RTC calibration, which completes at once.
    // ESP32: also T0, T1 and LACT, which count at APB / DIVIDER from virtual time, their alarms, the interrupts, and
    // the watchdog's registers under WDTWPROTECT; the watchdog counts feeds and does not expire.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class ESP32_TIMG : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32_TIMG(IMachine machine, ESP32Generation generation = ESP32Generation.ESP32S3, ulong xtalFrequency = 40000000,
            ulong apbFrequency = 80000000) : base(machine)
        {
            this.generation = generation;
            this.xtalFrequency = xtalFrequency;
            this.apbFrequency = apbFrequency;
            generationMapper = new RegisterMapper(typeof(Registers));
            generationMapper.RegisterEnumMapping(generation switch
            {
                ESP32Generation.ESP32 => typeof(RegistersESP32),
                ESP32Generation.ESP32S2 => typeof(RegistersESP32S2),
                ESP32Generation.ESP32S3 => typeof(RegistersESP32S3),
                _ => throw new ConstructionException($"{generation} is not supported by this model"),
            });
            // The clocks of the calibration: RC_SLOW, and RC_FAST / 256 as rcFastCalibrationFrequency /
            // rcFastCalibrationDivider. The ESP32 has its own (ESP-IDF
            // components/soc/esp32/include/soc/clk_tree_defs.h), 8.5 MHz / 256 counted exactly; the ESP32-S2 and
            // ESP32-S3 keep 136 kHz, at which ESP32_RTC_CNTL counts their RTC timer, and 68359 Hz.
            if(generation == ESP32Generation.ESP32)
            {
                rcSlowFrequency = RcSlowFrequencyESP32;
                rcFastCalibrationFrequency = RcFastFrequencyESP32;
                rcFastCalibrationDivider = RcFastDividerESP32;
            }
            else
            {
                rcSlowFrequency = RcSlowFrequency;
                rcFastCalibrationFrequency = RcFastDividedFrequency;
                rcFastCalibrationDivider = 1;
            }
            for(var i = 0; i < InterruptCount; i++)
            {
                levelInterrupts[i] = new GPIO();
                edgeInterrupts[i] = new GPIO();
            }
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            calibrationValue = 0;
            foreach(var counter in counters)
            {
                counter.Reset();
            }
            watchdogLocked = false;
            WatchdogFeeds = 0;
            foreach(var interrupt in levelInterrupts)
            {
                interrupt.Unset();
            }
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            if(watchdogLocked && offset >= (long)Registers.WatchdogConfig0 && offset <= (long)Registers.WatchdogFeed)
            {
                this.Log(LogLevel.Debug, "Write of 0x{0:X} to {1} ignored: the watchdog registers are write-protected", value, OffsetToString(offset));
                return;
            }
            base.WriteDoubleWord(offset, value);
        }

        public override string OffsetToString(long offset) => generationMapper.ToString(offset);

        public long Size => 0x100;

        // Level interrupts: INT_ST with the LEVEL_INT_EN of the source
        public GPIO Timer0IRQ => levelInterrupts[Timer0Interrupt];

        public GPIO Timer1IRQ => levelInterrupts[Timer1Interrupt];

        public GPIO WatchdogIRQ => levelInterrupts[WatchdogInterrupt];

        public GPIO LactIRQ => levelInterrupts[LactInterrupt];

        // Edge interrupts: a pulse when the source raises INT_RAW, with INT_ENA and the EDGE_INT_EN of the source
        public GPIO Timer0EdgeIRQ => edgeInterrupts[Timer0Interrupt];

        public GPIO Timer1EdgeIRQ => edgeInterrupts[Timer1Interrupt];

        public GPIO WatchdogEdgeIRQ => edgeInterrupts[WatchdogInterrupt];

        public GPIO LactEdgeIRQ => edgeInterrupts[LactInterrupt];

        // Writes to WDTFEED while WDTWPROTECT holds the key
        public ulong WatchdogFeeds { get; private set; }

        private void DefineRegisters()
        {
            Registers.RtcCalibrationConfig.Define(this, 0x0001_3000)
                .WithReservedBits(0, 12)
                .WithFlag(12, name: "RTC_CALI_START_CYCLING")
                .WithValueField(13, 2, out clockSelect, name: "RTC_CALI_CLK_SEL")
                .WithFlag(15, FieldMode.Read, valueProviderCallback: _ => true, name: "RTC_CALI_RDY")
                .WithValueField(16, 15, out maxCycles, name: "RTC_CALI_MAX")
                .WithFlag(31, FieldMode.Read | FieldMode.Write, valueProviderCallback: _ => false,
                    writeCallback: (_, value) => { if(value) { Calibrate(); } }, name: "RTC_CALI_START");

            Registers.RtcCalibrationConfig1.Define(this)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "RTC_CALI_CYCLING_DATA_VLD")
                .WithReservedBits(1, 6)
                .WithValueField(7, 25, FieldMode.Read, valueProviderCallback: _ => calibrationValue, name: "RTC_CALI_VALUE");

            // RTCCALICFG2 holds the calibration timeout; the ESP32 has no such register.
            switch(generation)
            {
            case ESP32Generation.ESP32S2:
                DefineCalibrationTimeout((long)RegistersESP32S2.RtcCalibrationConfig2);
                break;
            case ESP32Generation.ESP32S3:
                DefineCalibrationTimeout((long)RegistersESP32S3.RtcCalibrationConfig2);
                break;
            }

            if(generation == ESP32Generation.ESP32)
            {
                DefineCounters();
                DefineWatchdog();
                DefineInterrupts((long)RegistersESP32.InterruptEnableTimers, (long)RegistersESP32.InterruptRawTimers,
                    (long)RegistersESP32.InterruptStatusTimers, (long)RegistersESP32.InterruptClearTimers);
                RegistersESP32.NTimersDate.Define(this, NTimersDateESP32)
                    .WithValueField(0, 28, FieldMode.Read, name: "NTIMERS_DATE")
                    .WithReservedBits(28, 4);
            }
        }

        private void DefineCalibrationTimeout(long offset)
        {
            RegistersCollection.DefineRegister(offset, 0xFFFF_FF98)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => false, name: "RTC_CALI_TIMEOUT")
                .WithReservedBits(1, 2)
                .WithValueField(3, 4, name: "RTC_CALI_TIMEOUT_RST_CNT")
                .WithValueField(7, 25, name: "RTC_CALI_TIMEOUT_THRES");
        }

        private void DefineCounters()
        {
            var timer0 = new Counter(this, "T0", Timer0Interrupt);
            timer0.DefineRegisters((long)Registers.Timer0Config, (long)Registers.Timer0Low, CounterConfigResetValue,
                out levelInterruptEnables[Timer0Interrupt], out edgeInterruptEnables[Timer0Interrupt])
                .WithReservedBits(0, 10);

            var timer1 = new Counter(this, "T1", Timer1Interrupt);
            timer1.DefineRegisters((long)Registers.Timer1Config, (long)Registers.Timer1Low, CounterConfigResetValue,
                out levelInterruptEnables[Timer1Interrupt], out edgeInterruptEnables[Timer1Interrupt])
                .WithReservedBits(0, 10);

            var lact = new Counter(this, "LACT", LactInterrupt);
            lact.DefineRegisters((long)RegistersESP32.LactConfig, (long)RegistersESP32.LactLow, LactConfigResetValue,
                out levelInterruptEnables[LactInterrupt], out edgeInterruptEnables[LactInterrupt])
                .WithReservedBits(0, 7)
                .WithFlag(7, name: "LACT_RTC_ONLY")
                .WithFlag(8, name: "LACT_CPST_EN")
                .WithFlag(9, name: "LACT_LAC_EN");

            RegistersESP32.LactRtc.Define(this)
                .WithReservedBits(0, 6)
                .WithValueField(6, 26, name: "LACT_RTC_STEP_LEN");

            counters.AddRange(new[] { timer0, timer1, lact });
        }

        private void DefineWatchdog()
        {
            Registers.WatchdogConfig0.Define(this, 0x0004_C000)
                .WithReservedBits(0, 14)
                .WithFlag(14, name: "WDT_FLASHBOOT_MOD_EN")
                .WithValueField(15, 3, name: "WDT_SYS_RESET_LENGTH")
                .WithValueField(18, 3, name: "WDT_CPU_RESET_LENGTH")
                .WithFlag(21, out levelInterruptEnables[WatchdogInterrupt], name: "WDT_LEVEL_INT_EN")
                .WithFlag(22, out edgeInterruptEnables[WatchdogInterrupt], name: "WDT_EDGE_INT_EN")
                .WithValueField(23, 2, name: "WDT_STG3")
                .WithValueField(25, 2, name: "WDT_STG2")
                .WithValueField(27, 2, name: "WDT_STG1")
                .WithValueField(29, 2, name: "WDT_STG0")
                .WithFlag(31, name: "WDT_EN")
                .WithWriteCallback((_, __) => UpdateInterrupts());

            Registers.WatchdogConfig1.Define(this, 0x0001_0000)
                .WithReservedBits(0, 16)
                .WithValueField(16, 16, name: "WDT_CLK_PRESCALE");

            Registers.WatchdogConfig2.Define(this, 26000000)
                .WithValueField(0, 32, name: "WDT_STG0_HOLD");

            Registers.WatchdogConfig3.Define(this, 0x07FF_FFFF)
                .WithValueField(0, 32, name: "WDT_STG1_HOLD");

            Registers.WatchdogConfig4.Define(this, 0x000F_FFFF)
                .WithValueField(0, 32, name: "WDT_STG2_HOLD");

            Registers.WatchdogConfig5.Define(this, 0x000F_FFFF)
                .WithValueField(0, 32, name: "WDT_STG3_HOLD");

            Registers.WatchdogFeed.Define(this)
                .WithValueField(0, 32, FieldMode.Write, writeCallback: (_, __) => WatchdogFeeds++, name: "WDT_FEED");

            // Any value but the key locks WDTCONFIG0..5 and WDTFEED against writes
            Registers.WatchdogWriteProtect.Define(this, WatchdogWriteKey)
                .WithValueField(0, 32, writeCallback: (_, value) => watchdogLocked = value != WatchdogWriteKey, name: "WDT_WKEY");
        }

        private void DefineInterrupts(long enableOffset, long rawOffset, long statusOffset, long clearOffset)
        {
            var enable = RegistersCollection.DefineRegister(enableOffset).WithWriteCallback((_, __) => UpdateInterrupts());
            var raw = RegistersCollection.DefineRegister(rawOffset);
            var status = RegistersCollection.DefineRegister(statusOffset);
            var clear = RegistersCollection.DefineRegister(clearOffset).WithWriteCallback((_, __) => UpdateInterrupts());
            for(var i = 0; i < InterruptCount; i++)
            {
                var interrupt = i;
                enable.WithFlag(i, out interruptEnables[i], name: $"{InterruptNames[i]}_INT_ENA");
                raw.WithFlag(i, out rawInterrupts[i], FieldMode.Read, name: $"{InterruptNames[i]}_INT_RAW");
                status.WithFlag(i, FieldMode.Read, valueProviderCallback: _ => IsPending(interrupt), name: $"{InterruptNames[i]}_INT_ST");
                clear.WithFlag(i, FieldMode.Write, writeCallback: (_, value) => { if(value) { rawInterrupts[interrupt].Value = false; } },
                    name: $"{InterruptNames[i]}_INT_CLR");
            }
            foreach(var register in new[] { enable, raw, status, clear })
            {
                register.WithReservedBits(InterruptCount, 32 - InterruptCount);
            }
        }

        private void Calibrate()
        {
            ulong clockFrequency;
            ulong clockDivider = 1;
            switch(clockSelect.Value)
            {
            case 1:
                clockFrequency = rcFastCalibrationFrequency;
                clockDivider = rcFastCalibrationDivider;
                break;
            case 2:
                clockFrequency = Xtal32kFrequency;
                break;
            default:
                clockFrequency = rcSlowFrequency;
                break;
            }
            // The hardware counts crystal cycles over `maxCycles` periods of the selected clock.
            calibrationValue = (uint)((maxCycles.Value * xtalFrequency * clockDivider / clockFrequency) & CalibrationValueMask);
        }

        private bool IsPending(int interrupt) => rawInterrupts[interrupt].Value && interruptEnables[interrupt].Value;

        private void UpdateInterrupts()
        {
            for(var i = 0; i < InterruptCount; i++)
            {
                levelInterrupts[i].Set(IsPending(i) && levelInterruptEnables[i].Value);
            }
        }

        private void RaiseInterrupt(int interrupt)
        {
            rawInterrupts[interrupt].Value = true;
            UpdateInterrupts();
            if(interruptEnables[interrupt].Value && edgeInterruptEnables[interrupt].Value)
            {
                edgeInterrupts[interrupt].Blink();
            }
        }

        // Virtual time in nanoseconds as the core that accesses the peripheral sees it: a core reports its progress at
        // the end of its quantum, so an access from it syncs it first.
        private ulong Now()
        {
            if(BusController.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
            return Machine.ElapsedVirtualTime.TimeElapsed.TotalNanoseconds;
        }

        private uint calibrationValue;
        private IValueRegisterField clockSelect;
        private IValueRegisterField maxCycles;
        private bool watchdogLocked;

        private readonly ESP32Generation generation;
        private readonly ulong xtalFrequency;
        private readonly ulong apbFrequency;
        private readonly ulong rcSlowFrequency;
        private readonly ulong rcFastCalibrationFrequency;
        private readonly ulong rcFastCalibrationDivider;
        private readonly RegisterMapper generationMapper;
        private readonly List<Counter> counters = new List<Counter>();
        private readonly GPIO[] levelInterrupts = new GPIO[InterruptCount];
        private readonly GPIO[] edgeInterrupts = new GPIO[InterruptCount];
        private readonly IFlagRegisterField[] levelInterruptEnables = new IFlagRegisterField[InterruptCount];
        private readonly IFlagRegisterField[] edgeInterruptEnables = new IFlagRegisterField[InterruptCount];
        private readonly IFlagRegisterField[] interruptEnables = new IFlagRegisterField[InterruptCount];
        private readonly IFlagRegisterField[] rawInterrupts = new IFlagRegisterField[InterruptCount];

        private const ulong RcSlowFrequency = 136000;
        private const ulong RcFastDividedFrequency = 68359; // RC_FAST divided by 256
        private const ulong Xtal32kFrequency = 32768;
        private const ulong RcSlowFrequencyESP32 = 150000;
        private const ulong RcFastFrequencyESP32 = 8500000;
        private const ulong RcFastDividerESP32 = 256;
        private const ulong CalibrationValueMask = 0x1FFFFFF;
        private const ulong NanosecondsPerSecond = 1000000000;
        private const uint CounterConfigResetValue = 0x6000_2000; // INCREASE, AUTORELOAD, DIVIDER 1
        private const uint LactConfigResetValue = 0x6000_2300; // and LAC_EN, CPST_EN
        private const uint WatchdogWriteKey = 0x50D8_3AA1;
        private const uint NTimersDateESP32 = 0x0160_4290;
        private const int InterruptCount = 4;
        // Bits of INT_ENA/RAW/ST/CLR
        private const int Timer0Interrupt = 0;
        private const int Timer1Interrupt = 1;
        private const int WatchdogInterrupt = 2;
        private const int LactInterrupt = 3;

        private static readonly string[] InterruptNames = { "T0", "T1", "WDT", "LACT" };

        // A 64-bit counter: CONFIG, and LO, HI, UPDATE, ALARMLO, ALARMHI, LOADLO, LOADHI and LOAD from LO on.
        // UPDATE latches the count into LO/HI, LOAD loads LOADLO/LOADHI. The alarm fires when the count reaches
        // ALARMLO/HI moving towards it (an alarm the count has already passed would need a wrap and does not fire),
        // clears ALARM_EN, reloads the count with AUTORELOAD and raises the counter's interrupt.
        private class Counter
        {
            public Counter(ESP32_TIMG parent, string name, int interrupt)
            {
                this.parent = parent;
                this.name = name;
                this.interrupt = interrupt;
                alarmTimer = new LimitTimer(parent.Machine.ClockSource, NanosecondsPerSecond, parent, $"{name} alarm", limit: 1,
                    direction: Direction.Ascending, enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
                alarmTimer.LimitReached += OnAlarm;
            }

            // Returns CONFIG for the bits below ALARM_EN, which differ between the counters
            public DoubleWordRegister DefineRegisters(long configOffset, long lowOffset, uint configResetValue,
                out IFlagRegisterField levelInterruptEnable, out IFlagRegisterField edgeInterruptEnable)
            {
                var config = parent.RegistersCollection.DefineRegister(configOffset, configResetValue)
                    .WithFlag(10, out alarmEnable, name: $"{name}_ALARM_EN")
                    .WithFlag(11, out levelInterruptEnable, name: $"{name}_LEVEL_INT_EN")
                    .WithFlag(12, out edgeInterruptEnable, name: $"{name}_EDGE_INT_EN")
                    .WithValueField(13, 16, out divider, name: $"{name}_DIVIDER")
                    .WithFlag(29, out autoReload, name: $"{name}_AUTORELOAD")
                    .WithFlag(30, out increase, name: $"{name}_INCREASE")
                    .WithFlag(31, out enable, name: $"{name}_EN")
                    .WithWriteCallback((_, __) => OnConfigWrite());

                parent.RegistersCollection.DefineRegister(lowOffset)
                    .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => (uint)latched, name: $"{name}_LO");

                parent.RegistersCollection.DefineRegister(lowOffset + HighOffset)
                    .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => (uint)(latched >> 32), name: $"{name}_HI");

                parent.RegistersCollection.DefineRegister(lowOffset + UpdateOffset)
                    .WithValueField(0, 32, FieldMode.Write, writeCallback: (_, __) => latched = ValueAt(parent.Now()), name: $"{name}_UPDATE");

                parent.RegistersCollection.DefineRegister(lowOffset + AlarmLowOffset)
                    .WithValueField(0, 32, out alarmLow, writeCallback: (_, __) => Arm(parent.Now()), name: $"{name}_ALARM_LO");

                parent.RegistersCollection.DefineRegister(lowOffset + AlarmHighOffset)
                    .WithValueField(0, 32, out alarmHigh, writeCallback: (_, __) => Arm(parent.Now()), name: $"{name}_ALARM_HI");

                parent.RegistersCollection.DefineRegister(lowOffset + LoadLowOffset)
                    .WithValueField(0, 32, out loadLow, name: $"{name}_LOAD_LO");

                parent.RegistersCollection.DefineRegister(lowOffset + LoadHighOffset)
                    .WithValueField(0, 32, out loadHigh, name: $"{name}_LOAD_HI");

                parent.RegistersCollection.DefineRegister(lowOffset + LoadOffset)
                    .WithValueField(0, 32, FieldMode.Write, writeCallback: (_, __) => Load(), name: $"{name}_LOAD");

                return config;
            }

            public void Reset()
            {
                alarmTimer.Reset();
                latched = 0;
                start = 0;
                startNs = parent.Now();
                rate = ConfiguredRate();
            }

            private void OnConfigWrite()
            {
                var now = parent.Now();
                // Rebasing floors the count and drops the fraction of a count since the last one: only a write that
                // changes how the counter counts (EN, INCREASE, DIVIDER) does it. esp_timer writes CONFIG (ALARM_EN)
                // on every alarm.
                var configuredRate = ConfiguredRate();
                if(configuredRate != rate)
                {
                    start = ValueAt(now);
                    startNs = now;
                    rate = configuredRate;
                }
                Arm(now);
                parent.UpdateInterrupts();
            }

            private void Load()
            {
                start = LoadValue;
                startNs = parent.Now();
                Arm(startNs);
            }

            // Counts per nanosecond as CONFIG sets them: negative when counting down, 0 when stopped
            private decimal ConfiguredRate()
            {
                if(!enable.Value)
                {
                    return 0;
                }
                var countDivider = divider.Value == 0 ? DividerOfZero : divider.Value;
                var countsPerNanosecond = (decimal)parent.apbFrequency / (countDivider * (decimal)NanosecondsPerSecond);
                return increase.Value ? countsPerNanosecond : -countsPerNanosecond;
            }

            private ulong ValueAt(ulong now)
            {
                var counts = (ulong)decimal.Floor((now - startNs) * Math.Abs(rate));
                return rate < 0 ? start - counts : start + counts;
            }

            private void Arm(ulong now)
            {
                alarmTimer.Enabled = false;
                if(rate == 0 || !alarmEnable.Value)
                {
                    return;
                }
                var speed = Math.Abs(rate);
                var current = ValueAt(now);
                var ahead = rate > 0 ? Alarm - current : current - Alarm;
                if(ahead == 0 || ahead / speed > MaxAlarmNanoseconds)
                {
                    return;
                }
                var fromStart = rate > 0 ? Alarm - start : start - Alarm;
                alarmNs = startNs + (ulong)decimal.Ceiling(fromStart / speed);
                alarmTimer.Limit = Math.Max(1, alarmNs - now);
                alarmTimer.Value = 0;
                alarmTimer.Enabled = true;
            }

            private void OnAlarm()
            {
                alarmEnable.Value = false;
                if(autoReload.Value)
                {
                    start = LoadValue;
                    startNs = alarmNs;
                }
                parent.RaiseInterrupt(interrupt);
            }

            private ulong Alarm => (alarmHigh.Value << 32) | alarmLow.Value;

            private ulong LoadValue => (loadHigh.Value << 32) | loadLow.Value;

            private ulong latched;
            // The count was `start` at the virtual time `startNs` and has run at `rate` since
            private ulong start;
            private ulong startNs;
            private decimal rate;
            private ulong alarmNs;
            private IFlagRegisterField alarmEnable;
            private IFlagRegisterField autoReload;
            private IFlagRegisterField increase;
            private IFlagRegisterField enable;
            private IValueRegisterField divider;
            private IValueRegisterField alarmLow;
            private IValueRegisterField alarmHigh;
            private IValueRegisterField loadLow;
            private IValueRegisterField loadHigh;

            private readonly ESP32_TIMG parent;
            private readonly string name;
            private readonly int interrupt;
            private readonly LimitTimer alarmTimer;

            private const ulong DividerOfZero = 65536;
            private const long HighOffset = 0x4;
            private const long UpdateOffset = 0x8;
            private const long AlarmLowOffset = 0xC;
            private const long AlarmHighOffset = 0x10;
            private const long LoadLowOffset = 0x14;
            private const long LoadHighOffset = 0x18;
            private const long LoadOffset = 0x1C;
            // About three years: an alarm further away, one the count has passed among them, is not scheduled
            private const decimal MaxAlarmNanoseconds = 1e17m;
        }

        // Shared
        private enum Registers : long
        {
            Timer0Config          = 0x000, // TIMG_T0CONFIG
            Timer0Low             = 0x004, // TIMG_T0LO
            Timer0High            = 0x008, // TIMG_T0HI
            Timer0Update          = 0x00C, // TIMG_T0UPDATE
            Timer0AlarmLow        = 0x010, // TIMG_T0ALARMLO
            Timer0AlarmHigh       = 0x014, // TIMG_T0ALARMHI
            Timer0LoadLow         = 0x018, // TIMG_T0LOADLO
            Timer0LoadHigh        = 0x01C, // TIMG_T0LOADHI
            Timer0Load            = 0x020, // TIMG_T0LOAD
            Timer1Config          = 0x024, // TIMG_T1CONFIG
            Timer1Low             = 0x028, // TIMG_T1LO
            Timer1High            = 0x02C, // TIMG_T1HI
            Timer1Update          = 0x030, // TIMG_T1UPDATE
            Timer1AlarmLow        = 0x034, // TIMG_T1ALARMLO
            Timer1AlarmHigh       = 0x038, // TIMG_T1ALARMHI
            Timer1LoadLow         = 0x03C, // TIMG_T1LOADLO
            Timer1LoadHigh        = 0x040, // TIMG_T1LOADHI
            Timer1Load            = 0x044, // TIMG_T1LOAD
            WatchdogConfig0       = 0x048, // TIMG_WDTCONFIG0
            WatchdogConfig1       = 0x04C, // TIMG_WDTCONFIG1
            WatchdogConfig2       = 0x050, // TIMG_WDTCONFIG2
            WatchdogConfig3       = 0x054, // TIMG_WDTCONFIG3
            WatchdogConfig4       = 0x058, // TIMG_WDTCONFIG4
            WatchdogConfig5       = 0x05C, // TIMG_WDTCONFIG5
            WatchdogFeed          = 0x060, // TIMG_WDTFEED
            WatchdogWriteProtect  = 0x064, // TIMG_WDTWPROTECT
            RtcCalibrationConfig  = 0x068, // TIMG_RTCCALICFG
            RtcCalibrationConfig1 = 0x06C, // TIMG_RTCCALICFG1
        }

        private enum RegistersESP32 : long
        {
            LactConfig            = 0x070, // TIMG_LACTCONFIG
            LactRtc               = 0x074, // TIMG_LACTRTC
            LactLow               = 0x078, // TIMG_LACTLO
            LactHigh              = 0x07C, // TIMG_LACTHI
            LactUpdate            = 0x080, // TIMG_LACTUPDATE
            LactAlarmLow          = 0x084, // TIMG_LACTALARMLO
            LactAlarmHigh         = 0x088, // TIMG_LACTALARMHI
            LactLoadLow           = 0x08C, // TIMG_LACTLOADLO
            LactLoadHigh          = 0x090, // TIMG_LACTLOADHI
            LactLoad              = 0x094, // TIMG_LACTLOAD
            InterruptEnableTimers = 0x098, // TIMG_INT_ENA_TIMERS
            InterruptRawTimers    = 0x09C, // TIMG_INT_RAW_TIMERS
            InterruptStatusTimers = 0x0A0, // TIMG_INT_ST_TIMERS
            InterruptClearTimers  = 0x0A4, // TIMG_INT_CLR_TIMERS
            NTimersDate           = 0x0F8, // TIMG_NTIMERS_DATE
            TimerGroupClock       = 0x0FC, // TIMG_TIMGCLK
        }

        private enum RegistersESP32S2 : long
        {
            LactConfig            = 0x070, // TIMG_LACTCONFIG
            LactRtc               = 0x074, // TIMG_LACTRTC
            LactLow               = 0x078, // TIMG_LACTLO
            LactHigh              = 0x07C, // TIMG_LACTHI
            LactUpdate            = 0x080, // TIMG_LACTUPDATE
            LactAlarmLow          = 0x084, // TIMG_LACTALARMLO
            LactAlarmHigh         = 0x088, // TIMG_LACTALARMHI
            LactLoadLow           = 0x08C, // TIMG_LACTLOADLO
            LactLoadHigh          = 0x090, // TIMG_LACTLOADHI
            LactLoad              = 0x094, // TIMG_LACTLOAD
            InterruptEnableTimers = 0x098, // TIMG_INT_ENA_TIMERS
            InterruptRawTimers    = 0x09C, // TIMG_INT_RAW_TIMERS
            InterruptStatusTimers = 0x0A0, // TIMG_INT_ST_TIMERS
            InterruptClearTimers  = 0x0A4, // TIMG_INT_CLR_TIMERS
            RtcCalibrationConfig2 = 0x0A8, // TIMG_RTCCALICFG2
            TimersDate            = 0x0F8, // TIMG_TIMERS_DATE
            RegisterClock         = 0x0FC, // TIMG_REGCLK
        }

        private enum RegistersESP32S3 : long
        {
            InterruptEnableTimers = 0x070, // TIMG_INT_ENA_TIMERS
            InterruptRawTimers    = 0x074, // TIMG_INT_RAW_TIMERS
            InterruptStatusTimers = 0x078, // TIMG_INT_ST_TIMERS
            InterruptClearTimers  = 0x07C, // TIMG_INT_CLR_TIMERS
            RtcCalibrationConfig2 = 0x080, // TIMG_RTCCALICFG2
            NTimersDate           = 0x0F8, // TIMG_NTIMERS_DATE
            RegisterClock         = 0x0FC, // TIMG_REGCLK
        }
    }
}
