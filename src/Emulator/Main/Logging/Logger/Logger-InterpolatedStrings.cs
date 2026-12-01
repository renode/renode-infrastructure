//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

/********************************************************
*
* Warning!
* This file was generated automatically.
* Please do not edit. Changes should be made in the
* appropriate *.tt file.
*
*/

using System;
using System.Runtime.CompilerServices;  // for InterpolatedStringHandler and InterpolatedStringHandlerArguments
using System.Text;

using Antmicro.Renode.Core;

// Interpolated string handler structs are interleaved with methods using them and getting rid of that would overcomplicate the template.
#pragma warning disable renode_class_members_order

#nullable enable

namespace Antmicro.Renode.Logging;

public static partial class Logger
{
    public static void Log(this IEmulationElement e, LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] LogInterpolatedStringHandler handler)
    {
        LogAs(e, level, handler);
    }

    public static void Log(LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] LogInterpolatedStringHandler handler)
    {
        LogAs(null, level, handler);
    }

    private static void LogAs(object? o, LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] LogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `LogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct LogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with LogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator LogInterpolatedStringHandler(string message)
        {
            return new LogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public LogInterpolatedStringHandler(int literalLength, int _, LogLevel level, out bool minLevelReached)
        {
            Valid = minLevelReached = level >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
            Level = level;
        }

        private LogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] LogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            // Level can be null if it's an implicitly-converted string.
            if((Level ?? level) != level)
            {
                throw new ArgumentException($"AddPrefix's '{nameof(level)}' argument has to match the one from handler's " +
                                            $"constructor ({Level}), was: {level}");
            }
            Prefix = handler.ToString();
        }

        /// <summary>
        /// The only purpose of this obsolete method is to warn when `AddPrefix` is used with an interpolated string
        /// but without `level` argument. Without this method, such calls would be handled by `AddPrefix(string)`, due
        /// to implicit conversion of interpolated strings to strings, and prefix arguments would be always evaluated.
        ///
        /// The `AddPrefix(string)` method itself isn't obsolete as it's perfectly fine to use it with regular strings.
        /// </summary>

        [Obsolete($"Using {nameof(AddPrefix)} with interpolated string without passing level as the first argument " +
                  $"is heavily discouraged; use the `AddPrefix(level, $\"...\") for lazy prefix evaluation")]
        public void AddPrefix(DefaultInterpolatedStringHandler handler)
        {
            if(!Valid)
            {
                return;
            }
            Prefix = handler.ToString();
        }

        /// <remarks>
        /// Consider using `AddPrefix(level, $"...")` with non-constant prefixes for lazy prefix evaluation.
        /// </remarks>
        public void AddPrefix(string prefix)
        {
            if(!Valid)
            {
                return;
            }
            Prefix = prefix;
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public LogLevel? Level { get; }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }

    public static void NoisyLog(this IEmulationElement e, NoisyLogInterpolatedStringHandler handler)
    {
        LogAs(e, handler);
    }

    public static void NoisyLog(NoisyLogInterpolatedStringHandler handler)
    {
        LogAs(null, handler);
    }

    private static void LogAs(object? o, NoisyLogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `NoisyLogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, LogLevel.Noisy, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct NoisyLogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with NoisyLogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator NoisyLogInterpolatedStringHandler(string message)
        {
            return new NoisyLogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public NoisyLogInterpolatedStringHandler(int literalLength, int _, out bool minLevelReached)
        {
            Valid = minLevelReached = LogLevel.Noisy >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
        }

        private NoisyLogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(NoisyLogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            Prefix = handler.ToString();
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }

    public static void DebugLog(this IEmulationElement e, DebugLogInterpolatedStringHandler handler)
    {
        LogAs(e, handler);
    }

    public static void DebugLog(DebugLogInterpolatedStringHandler handler)
    {
        LogAs(null, handler);
    }

    private static void LogAs(object? o, DebugLogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `DebugLogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, LogLevel.Debug, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct DebugLogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with DebugLogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator DebugLogInterpolatedStringHandler(string message)
        {
            return new DebugLogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public DebugLogInterpolatedStringHandler(int literalLength, int _, out bool minLevelReached)
        {
            Valid = minLevelReached = LogLevel.Debug >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
        }

        private DebugLogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(DebugLogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            Prefix = handler.ToString();
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }

    public static void InfoLog(this IEmulationElement e, InfoLogInterpolatedStringHandler handler)
    {
        LogAs(e, handler);
    }

    public static void InfoLog(InfoLogInterpolatedStringHandler handler)
    {
        LogAs(null, handler);
    }

    private static void LogAs(object? o, InfoLogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `InfoLogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, LogLevel.Info, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct InfoLogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with InfoLogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator InfoLogInterpolatedStringHandler(string message)
        {
            return new InfoLogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public InfoLogInterpolatedStringHandler(int literalLength, int _, out bool minLevelReached)
        {
            Valid = minLevelReached = LogLevel.Info >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
        }

        private InfoLogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(InfoLogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            Prefix = handler.ToString();
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }

    public static void WarningLog(this IEmulationElement e, WarningLogInterpolatedStringHandler handler)
    {
        LogAs(e, handler);
    }

    public static void WarningLog(WarningLogInterpolatedStringHandler handler)
    {
        LogAs(null, handler);
    }

    private static void LogAs(object? o, WarningLogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `WarningLogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, LogLevel.Warning, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct WarningLogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with WarningLogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator WarningLogInterpolatedStringHandler(string message)
        {
            return new WarningLogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public WarningLogInterpolatedStringHandler(int literalLength, int _, out bool minLevelReached)
        {
            Valid = minLevelReached = LogLevel.Warning >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
        }

        private WarningLogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(WarningLogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            Prefix = handler.ToString();
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }

    public static void ErrorLog(this IEmulationElement e, ErrorLogInterpolatedStringHandler handler)
    {
        LogAs(e, handler);
    }

    public static void ErrorLog(ErrorLogInterpolatedStringHandler handler)
    {
        LogAs(null, handler);
    }

    private static void LogAs(object? o, ErrorLogInterpolatedStringHandler handler)
    {
        // Log level was lower than `minLevel` in the `ErrorLogInterpolatedStringHandler` constructor.
        // Level isn't compared with `minLevel` here so that `handler.ToString()` isn't called even if `minLevel` changed after
        // the handler's construction.
        if(!handler.Valid)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, LogLevel.Error, handler.ToString());
        }
    }

    [InterpolatedStringHandler]
    public struct ErrorLogInterpolatedStringHandler
    {
        // Enables passing regular strings to the methods with ErrorLogInterpolatedStringHandler argument.
        // Otherwise, even `""` isn't accepted as an argument (although `$""` is).
        public static implicit operator ErrorLogInterpolatedStringHandler(string message)
        {
            return new ErrorLogInterpolatedStringHandler(message);
        }

        // The constructor params is the only difference between string handler structs for different log levels
        // but there's no way to pass `level` to this constructor if the method doesn't have an argument with LogLevel
        // which is the case for `NoisyLog` etc. methods.
        //
        // The last `out bool` param, if set to `false` in the constructor, prevents calling `Append*` for any argument.
        public ErrorLogInterpolatedStringHandler(int literalLength, int _, out bool minLevelReached)
        {
            Valid = minLevelReached = LogLevel.Error >= minLevel;
            if(!Valid)
            {
                return;
            }

            builder = new StringBuilder(literalLength);
        }

        private ErrorLogInterpolatedStringHandler(string message)
        {
            builder = new StringBuilder(message);
            Valid = true;
        }

        /// <summary>Adds a prefix that is a lazily-evaluated interpolated string itself.</summary>
        public void AddPrefix(ErrorLogInterpolatedStringHandler handler)
        {
            if(!Valid || !handler.Valid)
            {
                return;
            }

            Prefix = handler.ToString();
        }

        public void AppendLiteral(string s)
        {
            builder!.Append(s);
        }

        public void AppendFormatted<T>(T entity)
        {
            builder!.Append(entity?.ToString());
        }

        public void AppendFormatted<T>(T formattable, string format)
            where T : IFormattable
        {
            builder!.Append(formattable?.ToString(format, formatProvider: null));
        }

        // From https://learn.microsoft.com/en-us/dotnet/csharp/advanced-topics/performance/interpolated-string-handler
        public void AppendFormatted<T>(T formattable, int alignment, string format)
            where T : IFormattable
        {
            var formatString = $"{alignment}:{format}";
            builder!.Append(string.Format($"{{0,{formatString}}}", formattable));
        }

        public override string ToString()
        {
            if(!Valid)
            {
                throw new ArgumentException($"{nameof(ToString)} called on an invalid interpolated string handler, i.e., " +
                                            $"one that wasn't supposed to be evaluated due to an insufficient log level!");
            }

            if(Prefix is not null)
            {
                builder!.Insert(0, Prefix);
            }
            return builder!.ToString();
        }

        public string? Prefix { get; private set; }

        public bool Valid { get; }

        // All uses marked with `!` because `Append*` aren't called on invalid handlers and `ToString` throws in such cases.
        private readonly StringBuilder? builder;
    }
}