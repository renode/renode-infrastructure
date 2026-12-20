//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 timer group TIMG0/TIMG1: MWDT watchdog and RTC calibration.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/timer_group_reg.h
//     WDTCONFIG0 0x48 (EN 31, STG0 30:29, STG1 28:27, STG2 26:25, STG3 24:23, CONF_UPDATE_EN 22),
//     WDTCONFIG1 0x4C (CLK_PRESCALE 31:16, DIVCNT_RST 0), WDTCONFIG2..5 0x50..0x5C (stage 0..3 timeouts),
//     WDTFEED 0x60, WDTWPROTECT 0x64 (key 0x50D83AA1), RTCCALICFG 0x68/0x6C/0x80,
//     INT_ENA 0x70, INT_RAW 0x74, INT_ST 0x78, INT_CLR 0x7C (bit 1 = WDT), REGCLK 0xFC
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/mwdt_ll.h (40 MHz XTAL clock,
//     default prescaler 20000 -> 500 us tick), hal/wdt_hal_iram.c
//   ESP-IDF v5.3.1 components/esp_system/task_wdt/task_wdt_impl_timergroup.c (TWDT = MWDT0),
//     esp_system/int_wdt.c (IWDT = MWDT1)
//   ESP32-C6 TRM, chapter "Watchdog Timers (WDT)": stage action 0 = none, 1 = interrupt,
//     2 = CPU reset, 3 = system reset
//
// MWDT: when EN = 1, the current stage expires after WDTCONFIG(2+n) ticks (prescaler / 40 MHz); its action
// runs and the next stage starts (stage 3 wraps to 0). WDTFEED returns to stage 0. CPU or system reset requests
// a machine reset, with the reset cause given in the .repl (TIMG0: CPU0_MWDT0 0x0B / CORE_MWDT0 0x07,
// TIMG1: CPU0_MWDT1 0x11 / CORE_MWDT1 0x08). RTC calibration: RDY set at once, VALUE = XTAL cycles in RTC_CALI_MAX cycles of the selected
// clock (RC_SLOW 136 kHz, RC_FAST 17.5 MHz, 32 kHz). The general purpose timer T0 (0x00..0x24) is stored without effect
// (ESP-IDF uses SYSTIMER for esp_timer).
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.UserInterface;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_TimerGroup : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_TimerGroup(IMachine machine, string name = "timg", ESP32C6_LpClkRst clkrst = null,
            uint cpuResetCause = 0x0B, uint systemResetCause = 0x07) : base(machine)
        {
            this.name = name;
            this.clkrst = clkrst;
            this.cpuResetCause = cpuResetCause;
            this.systemResetCause = systemResetCause;
            IRQ = new GPIO();
            // MWDT clock: 40 MHz XTAL; the limit is in XTAL cycles (prescaler x timeout)
            wdtTimer = new LimitTimer(machine.ClockSource, XtalHz, this, "mwdt", limit: 1, direction: Direction.Ascending,
                enabled: false, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
            wdtTimer.LimitReached += OnStageExpired;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            locked = true;
            stage = 0;
            intRaw = 0;
            wdtTimer.Reset();
            UpdateInterrupt();
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            // MWDT registers are write protected until the key is written
            if(locked && offset >= 0x48 && offset <= 0x60)
            {
                this.Log(LogLevel.Debug, "MWDT write ignored (locked) 0x{0:X2} <- 0x{1:X8}", offset, value);
                return;
            }
            base.WriteDoubleWord(offset, value);
        }

        /// <summary>Stops (true) or resumes (false) the MWDT count, e.g. while the HP system sleeps (PMU).</summary>
        public void Suspend(bool suspend)
        {
            suspended = suspend;
            if(suspend)
            {
                wdtTimer.Enabled = false;
            }
            else if(enabled.Value && wdtTimer.Value < wdtTimer.Limit)
            {
                wdtTimer.Enabled = true;        // carries on with the count left
            }
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        /// <summary>Number of resets requested by this watchdog since the start.</summary>
        public int WatchdogResets { get; private set; }

        /// <summary>MWDT state.</summary>
        public string WatchdogState => $"EN={enabled.Value} stage={stage} prescaler={prescale.Value} " +
            $"timeouts=[{stageTimeout[0].Value},{stageTimeout[1].Value},{stageTimeout[2].Value},{stageTimeout[3].Value}] " +
            $"actions=[{stageAction[0].Value},{stageAction[1].Value},{stageAction[2].Value},{stageAction[3].Value}] locked={locked}";

        private void DefineRegisters()
        {
            // T0 and other registers: stored
            foreach(var offset in new long[] { 0x00, 0x04, 0x08, 0x0C, 0x10, 0x14, 0x18, 0x1C, 0x20, 0x24, 0x84, 0x88, 0x8C })
            {
                ((Registers)offset).Define(this).WithValueField(0, 32, name: $"T0_0x{offset:X2}");
            }
            Registers.WdtConfig0.Define(this, 0x0004C000)
                .WithValueField(0, 22, name: "WDT_CFG_LOW")
                .WithFlag(22, name: "WDT_CONF_UPDATE_EN", valueProviderCallback: _ => false, writeCallback: (_, __) => Apply())
                .WithValueField(23, 2, out stageAction[3], name: "WDT_STG3")
                .WithValueField(25, 2, out stageAction[2], name: "WDT_STG2")
                .WithValueField(27, 2, out stageAction[1], name: "WDT_STG1")
                .WithValueField(29, 2, out stageAction[0], name: "WDT_STG0")
                .WithFlag(31, out enabled, name: "WDT_EN")
                .WithWriteCallback((_, __) => Apply());
            Registers.WdtConfig1.Define(this, 0x00010000)
                .WithFlag(0, name: "WDT_DIVCNT_RST", valueProviderCallback: _ => false)
                .WithReservedBits(1, 15)
                .WithValueField(16, 16, out prescale, name: "WDT_CLK_PRESCALE");
            for(var i = 0; i < 4; i++)
            {
                ((Registers)(0x50 + 4 * i)).Define(this, i == 0 ? 26000000u : 0x7FFFFFFu)
                    .WithValueField(0, 32, out stageTimeout[i], name: $"WDT_STG{i}_HOLD");
            }
            Registers.WdtFeed.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "WDT_FEED", writeCallback: (_, __) => Feed());
            Registers.WdtWprotect.Define(this, 0x50D83AA1)
                .WithValueField(0, 32, name: "WDT_WKEY", valueProviderCallback: _ => locked ? 0u : WriteKey,
                    writeCallback: (_, v) => locked = v != WriteKey);
            // RTC calibration (rtc_clk_cal): RDY always set; VALUE = XTAL cycles in RTC_CALI_MAX cycles of the selected clock
            Registers.RtcCaliCfg.Define(this, 0x00013000)
                .WithValueField(0, 13, name: "RTC_CALI_CFG_LOW")
                .WithValueField(13, 2, out calibrationClock, name: "RTC_CALI_CLK_SEL")
                .WithFlag(15, FieldMode.Read, name: "RTC_CALI_RDY", valueProviderCallback: _ => true)
                .WithValueField(16, 15, out calibrationCycles, name: "RTC_CALI_MAX")
                .WithFlag(31, name: "RTC_CALI_START");
            Registers.RtcCaliCfg1.Define(this)
                .WithFlag(0, FieldMode.Read, name: "RTC_CALI_CYCLING_DATA_VLD", valueProviderCallback: _ => true)
                .WithValueField(1, 6, name: "RTC_CALI_CFG1_LOW")
                .WithValueField(7, 25, FieldMode.Read, name: "RTC_CALI_VALUE", valueProviderCallback: _ => CalibrationValue());
            Registers.RtcCaliCfg2.Define(this)
                .WithFlag(0, FieldMode.Read, name: "RTC_CALI_TIMEOUT", valueProviderCallback: _ => false)
                .WithValueField(1, 31, name: "RTC_CALI_CFG2");
            Registers.IntEna.Define(this)
                .WithValueField(0, 2, out intEna, name: "INT_ENA", changeCallback: (_, __) => UpdateInterrupt())
                .WithReservedBits(2, 30);
            Registers.IntRaw.Define(this)
                .WithValueField(0, 2, FieldMode.Read, name: "INT_RAW", valueProviderCallback: _ => intRaw)
                .WithReservedBits(2, 30);
            Registers.IntSt.Define(this)
                .WithValueField(0, 2, FieldMode.Read, name: "INT_ST", valueProviderCallback: _ => intRaw & (uint)intEna.Value)
                .WithReservedBits(2, 30);
            Registers.IntClr.Define(this)
                .WithValueField(0, 2, FieldMode.Write, name: "INT_CLR", writeCallback: (_, v) => { intRaw &= ~(uint)v; UpdateInterrupt(); })
                .WithReservedBits(2, 30);
            Registers.RegClk.Define(this, 0x10000000).WithValueField(0, 32, name: "REGCLK");
            Registers.Date.Define(this, 0x2003071).WithValueField(0, 32, name: "NTIMERS_DATE");
        }

        private void Apply()
        {
            wdtTimer.Enabled = false;
            if(!enabled.Value)
            {
                return;
            }
            stage = 0;
            Arm();
        }

        private void Feed()
        {
            if(!enabled.Value)
            {
                return;
            }
            stage = 0;
            Arm();
        }

        private void Arm()
        {
            var ticks = Math.Max(1UL, stageTimeout[stage].Value);
            var cycles = ticks * Math.Max(1UL, prescale.Value);
            wdtTimer.Enabled = false;
            wdtTimer.Value = 0;
            wdtTimer.Limit = cycles;
            wdtTimer.Enabled = !suspended;
            this.Log(LogLevel.Debug, "{0}: stage {1} armed, {2} ticks x {3} = {4:F3} ms (virtual t = {5:F4} s)",
                name, stage, ticks, prescale.Value, cycles * 1000.0 / XtalHz, VirtualSeconds);
        }

        private void OnStageExpired()
        {
            var action = stageAction[stage].Value;
            this.Log(LogLevel.Info, "{0}: stage {1} expired, action {2} (virtual t = {3:F4} s)", name, stage, action, VirtualSeconds);
            switch(action)
            {
            case 1:
                intRaw |= WdtInt;
                UpdateInterrupt();
                break;
            case 2:
            case 3:
                this.Log(LogLevel.Warning, "{0}: watchdog {1} reset", name, action == 2 ? "CPU" : "system");
                WatchdogResets++;
                wdtTimer.Enabled = false;
                RequestReset(action == 2 ? cpuResetCause : systemResetCause);
                return;
            }
            stage = (stage + 1) % 4;
            Arm();
        }

        private void RequestReset(uint cause)
        {
            if(clkrst != null)
            {
                clkrst.RequestReset(cause);
            }
            else
            {
                Machine.RequestReset();
            }
        }

        // CLK_SEL 0 RC_SLOW (136 kHz), 1 RC_FAST (17.5 MHz, counted through a /32 divider on chips >= v0.1, which
        // ESP-IDF rtc_time.c compensates with >> 5), 2 32 kHz clocks (32768 Hz)
        private ulong CalibrationValue()
        {
            var cycles = calibrationCycles == null ? 1024 : calibrationCycles.Value;
            var clock = calibrationClock == null ? 0 : calibrationClock.Value;
            var hz = clock == 1 ? 17.5e6 / 32 : clock == 2 ? 32768.0 : 136000.0;
            return (ulong)Math.Round(cycles * XtalHz / hz) & 0x1FFFFFF;
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(intEna != null && (intRaw & (uint)intEna.Value) != 0);
        }

        private double VirtualSeconds => Machine.LocalTimeSource.ElapsedVirtualTime.TotalSeconds;

        private IFlagRegisterField enabled;

        private bool suspended;

        private IValueRegisterField calibrationClock;

        private IValueRegisterField calibrationCycles;

        private IValueRegisterField prescale;

        private IValueRegisterField intEna;

        private bool locked;

        private int stage;

        private uint intRaw;

        private readonly string name;

        private readonly ESP32C6_LpClkRst clkrst;

        private readonly uint cpuResetCause;

        private readonly uint systemResetCause;

        private readonly LimitTimer wdtTimer;

        private readonly IValueRegisterField[] stageAction = new IValueRegisterField[4];

        private readonly IValueRegisterField[] stageTimeout = new IValueRegisterField[4];

        private const long XtalHz = 40000000;

        private const uint WriteKey = 0x50D83AA1;

        private const uint WdtInt = 1u << 1;

        private enum Registers : long
        {
            WdtConfig0 = 0x48,
            WdtConfig1 = 0x4C,
            WdtFeed = 0x60,
            WdtWprotect = 0x64,
            RtcCaliCfg = 0x68,
            RtcCaliCfg1 = 0x6C,
            IntEna = 0x70,
            IntRaw = 0x74,
            IntSt = 0x78,
            IntClr = 0x7C,
            RtcCaliCfg2 = 0x80,
            RegClk = 0xFC,
            Date = 0x1FC,
        }
    }
}
