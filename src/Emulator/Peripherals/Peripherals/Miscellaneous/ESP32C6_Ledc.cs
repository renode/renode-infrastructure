//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LED PWM controller (LEDC): 4 timers, 6 channels, hardware fades through the gamma RAM.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/ledc_reg.h
//     CHn (n = 0..5, base 0x14 * n): CONF0 0x00 (TIMER_SEL 1:0, SIG_OUT_EN 2, IDLE_LV 3, PARA_UP 4),
//     HPOINT 0x04, DUTY 0x08 (duty << 4), CONF1 0x0C (DUTY_START 31), DUTY_R 0x10 (current duty << 4)
//     TIMERn_CONF 0xA0 + 8n (DUTY_RES 4:0, CLK_DIV 22:5 in 1/256, PAUSE 23, RST 24, PARA_UP 26), TIMERn_VALUE 0xA4 + 8n
//     INT_RAW 0xC0, INT_ST 0xC4, INT_ENA 0xC8, INT_CLR 0xCC (TIMERn_OVF 0..3, DUTY_CHNG_END_CHn 4..9, OVF_CNT_CHn 10..15)
//     CHn_GAMMA_WR 0x100 + 0x10 n (DUTY_INC 0, DUTY_CYCLE 10:1, SCALE 20:11, DUTY_NUM 30:21), _WR_ADDR +4,
//     _RD_ADDR +8, _RD_DATA +0xC; CHn_GAMMA_CONF 0x180 + 4n (ENTRY_NUM 4:0, PAUSE 5, RESUME 6); CONF 0x1F0; DATE 0x1FC
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/ledc_ll.h: a gamma entry is committed to the RAM when
//     GAMMA_WR_ADDR is written; the clock source is PCR_LEDC_SCLK_CONF.LEDC_SCLK_SEL (1 PLL 80 MHz,
//     2 RC_FAST 17.5 MHz, 3 XTAL 40 MHz)
//
// PWM period = 2^DUTY_RES * (CLK_DIV / 256) / f_clk. DUTY_START runs the gamma entries of the channel in order:
// every DUTY_CYCLE periods the duty changes by +/-SCALE, DUTY_NUM times; then DUTY_CHNG_END is raised.
// A plain duty update is a one-entry run (ESP-IDF writes DUTY_NUM = 1, SCALE = 0). The current duty (DUTY_R)
// follows the run in virtual time. Pins are not driven: Frequency(ch), Duty(ch) and DutyValue(ch) give the output.
// Not modeled: HPOINT phase, timer overflow interrupts and counters, gamma pause/resume, ETM.
// IRQ source 45 (ETS_LEDC_INTR_SOURCE).
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Ledc : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Ledc(IMachine machine, ulong pcrSclkConfAddress = 0x60096038)
        {
            this.machine = machine;
            this.pcrSclkConfAddress = pcrSclkConfAddress;
            IRQ = new GPIO();
            for(var i = 0; i < Channels; i++)
            {
                channels[i] = new Channel();
            }
            Reset();
        }

        /// <summary>PWM frequency of a channel in Hz (0 if its timer is not configured).</summary>
        public double Frequency(int channel)
        {
            var period = PeriodSeconds(TimerOf(channel));
            return period > 0 ? 1.0 / period : 0;
        }

        /// <summary>Current duty of a channel, 0..1.</summary>
        public double Duty(int channel)
        {
            var max = Math.Pow(2, DutyResolution(TimerOf(channel)));
            return Math.Min(1.0, DutyValue(channel) / max);
        }

        /// <summary>Current duty of a channel in timer ticks (integer part of DUTY_R).</summary>
        public double DutyValue(int channel)
        {
            return CurrentDuty16(channel) / 16.0;
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < ChannelArea)
            {
                var ch = (int)(offset / ChannelStride);
                switch(offset % ChannelStride)
                {
                case 0x00: return channels[ch].Conf0;
                case 0x04: return channels[ch].Hpoint;
                case 0x08: return channels[ch].Duty;
                case 0x0C: return channels[ch].Conf1 | (channels[ch].Running ? DutyStart : 0);
                case 0x10: return (uint)CurrentDuty16(ch);
                }
            }
            if(offset >= TimerBase && offset < TimerBase + 8 * Timers)
            {
                var t = (int)((offset - TimerBase) / 8);
                return (offset - TimerBase) % 8 == 0 ? timerConf[t] : TimerValue(t);
            }
            if(offset >= GammaBase && offset < GammaBase + 0x10 * Channels)
            {
                var ch = (int)((offset - GammaBase) / 0x10);
                switch((offset - GammaBase) % 0x10)
                {
                case 0x0: return channels[ch].GammaWr;
                case 0x4: return channels[ch].GammaWrAddr;
                case 0x8: return channels[ch].GammaRdAddr;
                case 0xC: return channels[ch].Gamma[channels[ch].GammaRdAddr & 0xF];
                }
            }
            if(offset >= GammaConfBase && offset < GammaConfBase + 4 * Channels)
            {
                return channels[(offset - GammaConfBase) / 4].GammaConf;
            }
            switch(offset)
            {
            case IntRaw: return intRaw;
            case IntSt: return intRaw & intEna;
            case IntEna: return intEna;
            case Date: return 0x2208230;
            default: return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < ChannelArea)
            {
                var ch = (int)(offset / ChannelStride);
                var c = channels[ch];
                switch(offset % ChannelStride)
                {
                case 0x00: c.Conf0 = value & ~ParaUp; return;
                case 0x04: c.Hpoint = value; return;
                case 0x08: c.Duty = value & 0x1FFFFFF; return;
                case 0x0C:
                    c.Conf1 = value & ~DutyStart;
                    if((value & DutyStart) != 0)
                    {
                        StartRun(ch);
                    }
                    return;
                case 0x10: return;
                }
            }
            if(offset >= TimerBase && offset < TimerBase + 8 * Timers)
            {
                var t = (int)((offset - TimerBase) / 8);
                if((offset - TimerBase) % 8 == 0)
                {
                    timerConf[t] = value & ~TimerParaUp;
                    if((value & TimerReset) != 0 || timerStart[t] == TimeInterval.Empty)
                    {
                        timerStart[t] = Now;
                    }
                }
                return;
            }
            if(offset >= GammaBase && offset < GammaBase + 0x10 * Channels)
            {
                var c = channels[(offset - GammaBase) / 0x10];
                switch((offset - GammaBase) % 0x10)
                {
                case 0x0: c.GammaWr = value; return;
                case 0x4:
                    c.GammaWrAddr = value & 0xF;
                    c.Gamma[c.GammaWrAddr] = c.GammaWr;     // the entry is committed when the address is written
                    return;
                case 0x8: c.GammaRdAddr = value & 0xF; return;
                case 0xC: return;
                }
            }
            if(offset >= GammaConfBase && offset < GammaConfBase + 4 * Channels)
            {
                channels[(offset - GammaConfBase) / 4].GammaConf = value & 0x1F;
                return;
            }
            switch(offset)
            {
            case IntEna:
                intEna = value;
                UpdateInterrupt();
                return;
            case IntClr:
                intRaw &= ~value;
                UpdateInterrupt();
                return;
            case IntRaw:
                return;
            default:
                registers[offset] = value;
                return;
            }
        }

        public void Reset()
        {
            foreach(var c in channels)
            {
                c.Reset();
            }
            for(var t = 0; t < Timers; t++)
            {
                timerConf[t] = TimerReset;
                timerStart[t] = TimeInterval.Empty;
            }
            registers.Clear();
            intRaw = 0;
            intEna = 0;
            UpdateInterrupt();
        }

        public long Size => 0x200;

        public GPIO IRQ { get; }

        private static uint Cycles(uint entry) => Math.Max(1, (entry >> 1) & 0x3FF);

        private static uint Scale(uint entry) => (entry >> 11) & 0x3FF;

        private static uint Steps(uint entry) => (entry >> 21) & 0x3FF;

        private int TimerOf(int channel) => (int)(channels[channel].Conf0 & 0x3);

        private int DutyResolution(int timer) => (int)(timerConf[timer] & 0x1F);

        private double ClockHz()
        {
            var sel = (machine.GetSystemBus(this).ReadDoubleWord(pcrSclkConfAddress) >> 20) & 0x3;
            return sel == 1 ? 80e6 : sel == 2 ? 17.5e6 : sel == 3 ? 40e6 : 0;
        }

        private double PeriodSeconds(int timer)
        {
            var div = ((timerConf[timer] >> 5) & 0x3FFFF) / 256.0;
            var clk = ClockHz();
            if(div == 0 || clk == 0)
            {
                return 0;
            }
            return Math.Pow(2, DutyResolution(timer)) * div / clk;
        }

        private uint TimerValue(int timer)
        {
            var period = PeriodSeconds(timer);
            if(period == 0 || (timerConf[timer] & (TimerReset | TimerPause)) != 0)
            {
                return 0;
            }
            var ticks = Math.Pow(2, DutyResolution(timer));
            var phase = ((Now - timerStart[timer]).TotalSeconds % period) / period;
            return (uint)(phase * ticks) & 0xFFFFF;
        }

        private void StartRun(int ch)
        {
            var c = channels[ch];
            var entries = Math.Max(1, (int)(c.GammaConf & 0x1F));
            c.Generation++;
            c.Running = true;
            c.RunStart = Now;
            c.RunStartDuty16 = c.Duty;
            c.RunEntries = entries;
            c.RunPeriod = PeriodSeconds(TimerOf(ch));
            var total = 0.0;
            for(var e = 0; e < entries; e++)
            {
                total += Steps(c.Gamma[e]) * Cycles(c.Gamma[e]) * c.RunPeriod;
            }
            var generation = c.Generation;
            this.Log(LogLevel.Debug, "channel {0}: {1} gamma entries, {2:F4} s", ch, entries, total);
            if(total <= 0)
            {
                EndRun(ch, generation);
                return;
            }
            machine.ScheduleAction(TimeInterval.FromSeconds(total), _ => EndRun(ch, generation));
        }

        private void EndRun(int ch, int generation)
        {
            var c = channels[ch];
            if(c.Generation != generation || !c.Running)
            {
                return;
            }
            c.Running = false;
            c.Duty16 = DutyAfter(c, double.MaxValue);
            c.Duty = (uint)c.Duty16;
            intRaw |= 1u << (4 + ch);
            UpdateInterrupt();
        }

        private long CurrentDuty16(int ch)
        {
            var c = channels[ch];
            return c.Running ? DutyAfter(c, (Now - c.RunStart).TotalSeconds) : c.Duty16;
        }

        // Duty (1/16 units) after "elapsed" seconds of the current run
        private long DutyAfter(Channel c, double elapsed)
        {
            long duty = c.RunStartDuty16;
            for(var e = 0; e < c.RunEntries; e++)
            {
                var entry = c.Gamma[e];
                var stepTime = Cycles(entry) * c.RunPeriod;
                var steps = Steps(entry);
                var done = stepTime <= 0 ? steps : (long)Math.Min(steps, Math.Floor(elapsed / stepTime));
                var delta = (long)Scale(entry) * 16 * done;
                duty += (entry & 1) != 0 ? delta : -delta;
                if(done < steps)
                {
                    break;
                }
                elapsed -= steps * stepTime;
            }
            return Math.Max(0, Math.Min(duty, 0x1FFFFFF));
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private TimeInterval Now => machine.LocalTimeSource.ElapsedVirtualTime;

        private uint intRaw;

        private uint intEna;

        private readonly IMachine machine;

        private readonly ulong pcrSclkConfAddress;

        private readonly Channel[] channels = new Channel[Channels];

        private readonly uint[] timerConf = new uint[Timers];

        private readonly TimeInterval[] timerStart = new TimeInterval[Timers];

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const int Channels = 6, Timers = 4;

        private const long ChannelStride = 0x14, ChannelArea = 0x14 * Channels;

        private const long TimerBase = 0xA0, GammaBase = 0x100, GammaConfBase = 0x180;

        private const long IntRaw = 0xC0, IntSt = 0xC4, IntEna = 0xC8, IntClr = 0xCC, Date = 0x1FC;

        private const uint ParaUp = 1u << 4, DutyStart = 1u << 31;

        private const uint TimerPause = 1u << 23, TimerReset = 1u << 24, TimerParaUp = 1u << 26;

        private class Channel
        {
            public void Reset()
            {
                Conf0 = Hpoint = Duty = Conf1 = GammaWr = GammaWrAddr = GammaRdAddr = GammaConf = 0;
                Array.Clear(Gamma, 0, Gamma.Length);
                Duty16 = 0;
                Running = false;
                Generation++;
            }

            public uint Conf0, Hpoint, Duty, Conf1, GammaWr, GammaWrAddr, GammaRdAddr, GammaConf;

            public long Duty16;

            public bool Running;

            public int Generation;

            public TimeInterval RunStart;

            public long RunStartDuty16;

            public int RunEntries;

            public double RunPeriod;

            public readonly uint[] Gamma = new uint[16];
        }
    }
}
