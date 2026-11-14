//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Miscellaneous.S32K3XX_FlexIOModel;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public abstract class UARTDirectionBase
    {
        public UARTDirectionBase(IEmulationElement owner, Shifter shifter)
        {
            this.owner = owner;
            this.shifter = shifter;
            shifter.ControlOrConfigurationChanged += () => warningsShown = false;
        }

        public virtual void Reset()
        {
            warningsShown = false;
        }

        // The following properties support also unexpected configurations.
        public uint BaudRateDivider
        {
            get
            {
                var timer = shifter.Timer;
                return (((timer?.Compare ?? 0) & 0xFF) + 1) * 2 * (timer?.Divider ?? 1);
            }
        }

        public Bits StopBits => shifter.StopBit == ShifterStopBitConfiguration ? Bits.One : Bits.None;

        public Shifter Shifter => shifter;

        protected void LogWarnings()
        {
            if(warningsShown)
            {
                return;
            }
            warningsShown = true;

            LogCommonWarnings();
            LogSpecificWarnings();
        }

        protected void LogWarningNonEqual(uint given, uint expected, string configuration, string block)
        {
            if(given != expected)
            {
                owner.Log(LogLevel.Warning, "{0}{1} of {2} is unexpected, given 0x{3:X}, expected 0x{4:X}", WarningPrefix, configuration, block, given, expected);
            }
        }

        protected void LogWarningNotIn(uint given, string configuration, string block, params uint[] expected)
        {
            foreach(var e in expected)
            {
                if(given == e)
                {
                    return;
                }
            }

            owner.Log(LogLevel.Warning, "{0}{1} of {2} is unexpected, given 0x{3:X}, expected one of {4}", WarningPrefix, configuration, block, given, expected.ToLazyHexString());
        }

        protected void LogWarning(Logger.WarningLogInterpolatedStringHandler handler)
        {
            handler.AddPrefix(WarningPrefix);
            owner.WarningLog(handler);
        }

        protected abstract void LogSpecificWarnings();

        protected abstract string WarningPrefix { get; }

        protected readonly IEmulationElement owner;

        protected readonly Shifter shifter;
        protected const uint Compare8bitShift = 2 * 8 - 1;
        protected const uint Compare16bitShift = 2 * 16 - 1;
        protected const uint Compare32bitShift = 2 * 32 - 1;
        protected const uint ShifterStopBitConfiguration = 0b11;

        private void LogCommonWarnings()
        {
            LogWarningNonEqual(shifter.StartBit, 0b10, "start bit", shifter.Name);
            LogWarningNonEqual(shifter.StopBit, ShifterStopBitConfiguration, "stop bit", shifter.Name);

            if(shifter.Timer == null)
            {
                LogWarning($"No timer set for {shifter.Name}");
                return;
            }

            LogWarningNotIn((uint)shifter.Timer.Compare >> 8, "compare value (upper bits)", shifter.Timer.Name, Compare8bitShift, Compare16bitShift, Compare32bitShift);
            LogWarningNonEqual((uint)shifter.Timer.StartBit, (uint)TimerStartBit.Always, "start bit", shifter.Timer.Name);
            LogWarningNonEqual((uint)shifter.Timer.StopBit, (uint)TimerStopBit.OnTimerDisable, "stop bit", shifter.Timer.Name);
            LogWarningNonEqual((uint)shifter.Timer.Mode, (uint)TimerMode.DualBaud, "mode", shifter.Timer.Name);
            LogWarningNonEqual((uint)shifter.Timer.OneTimeOperation, (uint)TimerTriggerOneTimeOperation.Normal, "one time operation", shifter.Timer.Name);
        }

        private bool warningsShown;
    }
}
