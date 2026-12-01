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
using System.Globalization;

using Antmicro.Renode.Core;

namespace Antmicro.Renode.Logging;

// Private and public methods are interleaved and getting rid of that would overcomplicate the template.
#pragma warning disable renode_class_members_order

#nullable enable

public static partial class Logger
{
    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void Log(this IEmulationElement e, LogLevel level, string message, params object[] args)
    {
        LogAs(e, level, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void Log(LogLevel level, string message, params object[] args)
    {
        LogAs(null, level, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void LogAs(object? o, LogLevel level, string message, params object[] args)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, args);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log(this IEmulationElement e, LogLevel level, string message)
    {
        LogAs(e, level, message);
    }

    public static void Log(LogLevel level, string message)
    {
        LogAs(null, level, message);
    }

    public static void LogAs(object? o, LogLevel level, string message)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = message;
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1>(this IEmulationElement e, LogLevel level, string message, T1 arg1)
    {
        LogAs(e, level, message, arg1);
    }

    public static void Log<T1>(LogLevel level, string message, T1 arg1)
    {
        LogAs(null, level, message, arg1);
    }

    public static void LogAs<T1>(object? o, LogLevel level, string message, T1 arg1)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, level, message, arg1, arg2);
    }

    public static void Log<T1, T2>(LogLevel level, string message, T1 arg1, T2 arg2)
    {
        LogAs(null, level, message, arg1, arg2);
    }

    public static void LogAs<T1, T2>(object? o, LogLevel level, string message, T1 arg1, T2 arg2)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, level, message, arg1, arg2, arg3);
    }

    public static void Log<T1, T2, T3>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, level, message, arg1, arg2, arg3);
    }

    public static void LogAs<T1, T2, T3>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4);
    }

    public static void Log<T1, T2, T3, T4>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4);
    }

    public static void LogAs<T1, T2, T3, T4>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void Log<T1, T2, T3, T4, T5>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void LogAs<T1, T2, T3, T4, T5>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void Log<T1, T2, T3, T4, T5, T6>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void LogAs<T1, T2, T3, T4, T5, T6>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5, arg6);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void LogAs<T1, T2, T3, T4, T5, T6, T7>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void LogAs<T1, T2, T3, T4, T5, T6, T7, T8>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8, T9>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void LogAs<T1, T2, T3, T4, T5, T6, T7, T8, T9>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void Log<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, level, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void LogAs<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(object? o, LogLevel level, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(level < minLevel)
        {
            return;
        }

        var emulationManager = EmulationManager.Instance;
        if(emulationManager is not null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, level, formattedMessage);
        }
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void NoisyLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Noisy, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void NoisyLog(string message, params object[] args)
    {
        LogAs(null, LogLevel.Noisy, message, args);
    }

    public static void NoisyLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Noisy, message);
    }

    public static void NoisyLog(string message)
    {
        LogAs(null, LogLevel.Noisy, message);
    }

    public static void NoisyLog<T1>(this IEmulationElement e, string message, T1 arg1)
    {
        LogAs(e, LogLevel.Noisy, message, arg1);
    }

    public static void NoisyLog<T1>(string message, T1 arg1)
    {
        LogAs(null, LogLevel.Noisy, message, arg1);
    }

    public static void NoisyLog<T1, T2>(this IEmulationElement e, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2);
    }

    public static void NoisyLog<T1, T2>(string message, T1 arg1, T2 arg2)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2);
    }

    public static void NoisyLog<T1, T2, T3>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3);
    }

    public static void NoisyLog<T1, T2, T3>(string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3);
    }

    public static void NoisyLog<T1, T2, T3, T4>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4);
    }

    public static void NoisyLog<T1, T2, T3, T4>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void NoisyLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, LogLevel.Noisy, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void DebugLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Debug, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void DebugLog(string message, params object[] args)
    {
        LogAs(null, LogLevel.Debug, message, args);
    }

    public static void DebugLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Debug, message);
    }

    public static void DebugLog(string message)
    {
        LogAs(null, LogLevel.Debug, message);
    }

    public static void DebugLog<T1>(this IEmulationElement e, string message, T1 arg1)
    {
        LogAs(e, LogLevel.Debug, message, arg1);
    }

    public static void DebugLog<T1>(string message, T1 arg1)
    {
        LogAs(null, LogLevel.Debug, message, arg1);
    }

    public static void DebugLog<T1, T2>(this IEmulationElement e, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2);
    }

    public static void DebugLog<T1, T2>(string message, T1 arg1, T2 arg2)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2);
    }

    public static void DebugLog<T1, T2, T3>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3);
    }

    public static void DebugLog<T1, T2, T3>(string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3);
    }

    public static void DebugLog<T1, T2, T3, T4>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4);
    }

    public static void DebugLog<T1, T2, T3, T4>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4);
    }

    public static void DebugLog<T1, T2, T3, T4, T5>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void DebugLog<T1, T2, T3, T4, T5>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void DebugLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, LogLevel.Debug, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void InfoLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Info, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void InfoLog(string message, params object[] args)
    {
        LogAs(null, LogLevel.Info, message, args);
    }

    public static void InfoLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Info, message);
    }

    public static void InfoLog(string message)
    {
        LogAs(null, LogLevel.Info, message);
    }

    public static void InfoLog<T1>(this IEmulationElement e, string message, T1 arg1)
    {
        LogAs(e, LogLevel.Info, message, arg1);
    }

    public static void InfoLog<T1>(string message, T1 arg1)
    {
        LogAs(null, LogLevel.Info, message, arg1);
    }

    public static void InfoLog<T1, T2>(this IEmulationElement e, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2);
    }

    public static void InfoLog<T1, T2>(string message, T1 arg1, T2 arg2)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2);
    }

    public static void InfoLog<T1, T2, T3>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3);
    }

    public static void InfoLog<T1, T2, T3>(string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3);
    }

    public static void InfoLog<T1, T2, T3, T4>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4);
    }

    public static void InfoLog<T1, T2, T3, T4>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4);
    }

    public static void InfoLog<T1, T2, T3, T4, T5>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void InfoLog<T1, T2, T3, T4, T5>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void InfoLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, LogLevel.Info, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void WarningLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Warning, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void WarningLog(string message, params object[] args)
    {
        LogAs(null, LogLevel.Warning, message, args);
    }

    public static void WarningLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Warning, message);
    }

    public static void WarningLog(string message)
    {
        LogAs(null, LogLevel.Warning, message);
    }

    public static void WarningLog<T1>(this IEmulationElement e, string message, T1 arg1)
    {
        LogAs(e, LogLevel.Warning, message, arg1);
    }

    public static void WarningLog<T1>(string message, T1 arg1)
    {
        LogAs(null, LogLevel.Warning, message, arg1);
    }

    public static void WarningLog<T1, T2>(this IEmulationElement e, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2);
    }

    public static void WarningLog<T1, T2>(string message, T1 arg1, T2 arg2)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2);
    }

    public static void WarningLog<T1, T2, T3>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3);
    }

    public static void WarningLog<T1, T2, T3>(string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3);
    }

    public static void WarningLog<T1, T2, T3, T4>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4);
    }

    public static void WarningLog<T1, T2, T3, T4>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4);
    }

    public static void WarningLog<T1, T2, T3, T4, T5>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void WarningLog<T1, T2, T3, T4, T5>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void WarningLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, LogLevel.Warning, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void ErrorLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Error, message, args);
    }

    [Obsolete("Methods allowing to pass array and more than 10 log arguments are obsolete and will be removed " +
        "in the near future! Pass interpolated string instead for improved performance")]
    public static void ErrorLog(string message, params object[] args)
    {
        LogAs(null, LogLevel.Error, message, args);
    }

    public static void ErrorLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Error, message);
    }

    public static void ErrorLog(string message)
    {
        LogAs(null, LogLevel.Error, message);
    }

    public static void ErrorLog<T1>(this IEmulationElement e, string message, T1 arg1)
    {
        LogAs(e, LogLevel.Error, message, arg1);
    }

    public static void ErrorLog<T1>(string message, T1 arg1)
    {
        LogAs(null, LogLevel.Error, message, arg1);
    }

    public static void ErrorLog<T1, T2>(this IEmulationElement e, string message, T1 arg1, T2 arg2)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2);
    }

    public static void ErrorLog<T1, T2>(string message, T1 arg1, T2 arg2)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2);
    }

    public static void ErrorLog<T1, T2, T3>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3);
    }

    public static void ErrorLog<T1, T2, T3>(string message, T1 arg1, T2 arg2, T3 arg3)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3);
    }

    public static void ErrorLog<T1, T2, T3, T4>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4);
    }

    public static void ErrorLog<T1, T2, T3, T4>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(this IEmulationElement e, string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }

    public static void ErrorLog<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string message, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8, T9 arg9, T10 arg10)
    {
        LogAs(null, LogLevel.Error, message, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, arg9, arg10);
    }
}