//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Globalization;

using Antmicro.Renode.Core;

namespace Antmicro.Renode.Logging;

public static partial class Logger
{
    public static void Log(LogLevel type, string message, params object[] args)
    {
        LogAs(null, type, message, args);
    }

    public static void Log(LogLevel type, string message)
    {
        LogAs(null, type, message);
    }

    public static void Log(LogLevel type, string message, object arg1)
    {
        LogAs(null, type, message, arg1);
    }

    public static void Log(LogLevel type, string message, object arg1, object arg2)
    {
        LogAs(null, type, message, arg1, arg2);
    }

    public static void Log(LogLevel type, string message, object arg1, object arg2, object arg3)
    {
        LogAs(null, type, message, arg1, arg2, arg3);
    }

    public static void ErrorLog(string message)
    {
        LogAs(null, LogLevel.Error, message);
    }

    public static void WarningLog(string message)
    {
        LogAs(null, LogLevel.Warning, message);
    }

    public static void InfoLog(string message)
    {
        LogAs(null, LogLevel.Info, message);
    }

    public static void DebugLog(string message)
    {
        LogAs(null, LogLevel.Debug, message);
    }

    public static void NoisyLog(string message)
    {
        LogAs(null, LogLevel.Noisy, message);
    }

    public static void ErrorLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Error, message, args);
    }

    public static void ErrorLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Error, message);
    }

    public static void ErrorLog(this IEmulationElement e, string message, object arg1)
    {
        LogAs(e, LogLevel.Error, message, arg1);
    }

    public static void ErrorLog(this IEmulationElement e, string message, object arg1, object arg2)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2);
    }

    public static void ErrorLog(this IEmulationElement e, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, LogLevel.Error, message, arg1, arg2, arg3);
    }

    public static void WarningLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Warning, message, args);
    }

    public static void WarningLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Warning, message);
    }

    public static void WarningLog(this IEmulationElement e, string message, object arg1)
    {
        LogAs(e, LogLevel.Warning, message, arg1);
    }

    public static void WarningLog(this IEmulationElement e, string message, object arg1, object arg2)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2);
    }

    public static void WarningLog(this IEmulationElement e, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, LogLevel.Warning, message, arg1, arg2, arg3);
    }

    public static void InfoLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Info, message, args);
    }

    public static void InfoLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Info, message);
    }

    public static void InfoLog(this IEmulationElement e, string message, object arg1)
    {
        LogAs(e, LogLevel.Info, message, arg1);
    }

    public static void InfoLog(this IEmulationElement e, string message, object arg1, object arg2)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2);
    }

    public static void InfoLog(this IEmulationElement e, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, LogLevel.Info, message, arg1, arg2, arg3);
    }

    public static void DebugLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Debug, message, args);
    }

    public static void DebugLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Debug, message);
    }

    public static void DebugLog(this IEmulationElement e, string message, object arg1)
    {
        LogAs(e, LogLevel.Debug, message, arg1);
    }

    public static void DebugLog(this IEmulationElement e, string message, object arg1, object arg2)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2);
    }

    public static void DebugLog(this IEmulationElement e, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, LogLevel.Debug, message, arg1, arg2, arg3);
    }

    public static void NoisyLog(this IEmulationElement e, string message, params object[] args)
    {
        LogAs(e, LogLevel.Noisy, message, args);
    }

    public static void NoisyLog(this IEmulationElement e, string message)
    {
        LogAs(e, LogLevel.Noisy, message);
    }

    public static void NoisyLog(this IEmulationElement e, string message, object arg1)
    {
        LogAs(e, LogLevel.Noisy, message, arg1);
    }

    public static void NoisyLog(this IEmulationElement e, string message, object arg1, object arg2)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2);
    }

    public static void NoisyLog(this IEmulationElement e, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, LogLevel.Noisy, message, arg1, arg2, arg3);
    }

    public static void Log(this IEmulationElement e, LogLevel type, string message, params object[] args)
    {
        LogAs(e, type, message, args);
    }

    public static void Log(this IEmulationElement e, LogLevel type, string message)
    {
        LogAs(e, type, message);
    }

    public static void Log(this IEmulationElement e, LogLevel type, string message, object arg1)
    {
        LogAs(e, type, message, arg1);
    }

    public static void Log(this IEmulationElement e, LogLevel type, string message, object arg1, object arg2)
    {
        LogAs(e, type, message, arg1, arg2);
    }

    public static void Log(this IEmulationElement e, LogLevel type, string message, object arg1, object arg2, object arg3)
    {
        LogAs(e, type, message, arg1, arg2, arg3);
    }

    public static void LogAs(object o, LogLevel type, string message, params object[] args)
    {
        // The inner log method is only skipped if the level of this message is lower than the level set
        // for any source on any backend. This means that setting any element's log level to Debug will
        // make all Debug and higher logs get sent to the backends.
        if(type < minLevel)
        {
            return;
        }
        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            var formattedMessage = args?.Length > 0 ? string.Format(CultureInfo.InvariantCulture, message, args) : message;
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, type, formattedMessage);
        }
    }

    public static void LogAs(object o, LogLevel type, string message)
    {
        if(type < minLevel)
        {
            return;
        }
        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, type, message);
        }
    }

    public static void LogAs(object o, LogLevel type, string message, object arg1)
    {
        if(type < minLevel)
        {
            return;
        }
        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, type, formattedMessage);
        }
    }

    public static void LogAs(object o, LogLevel type, string message, object arg1, object arg2)
    {
        if(type < minLevel)
        {
            return;
        }
        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, type, formattedMessage);
        }
    }

    public static void LogAs(object o, LogLevel type, string message, object arg1, object arg2, object arg3)
    {
        if(type < minLevel)
        {
            return;
        }
        var emulationManager = EmulationManager.Instance;
        if(emulationManager != null)
        {
            var formattedMessage = string.Format(CultureInfo.InvariantCulture, message, arg1, arg2, arg3);
            ((ActualLogger)emulationManager.CurrentEmulation.CurrentLogger).ObjectInnerLog(o, type, formattedMessage);
        }
    }
}
