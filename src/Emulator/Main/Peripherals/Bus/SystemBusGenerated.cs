/********************************************************
*
* Warning!
* This file was generated automatically.
* Please do not edit. Changes should be made in the
* appropriate *.tt file.
*
*/

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus.Wrappers;
using Antmicro.Renode.Peripherals.CPU;

using Range = Antmicro.Renode.Core.Range;

namespace Antmicro.Renode.Peripherals.Bus
{
    public partial class SystemBus
    {
        public byte ReadByte(ulong address, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.Byte;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to read {0} bytes at 0x{1:X}, with incorrect permissions, returning 0.",
                    (uint)accessWidth,
                    address
                );
                return 0;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} which is inside a locked address range, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenRead;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning.TrimEnd('.') + ", returning 0x{2}.", address, accessWidth, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2));
                    }
                    return (byte)foundTag.DefaultValue;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    return (byte)ReportNonExistingRead(address, tag, accessWidth);
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to read from locked peripheral {0} at 0x{1:X}, returning 0", accessMethods.Peripheral.GetName(), address);
                    return 0;
                }
                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    if(accessMethods.SetAbsoluteAddress == null)
                    {
                        return accessMethods.ReadByte(peripheralOffset);
                    }
                    accessMethods.SetAbsoluteAddress(address);
                    var previousAccess = currentAccess;
                    currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                    try
                    {
                        return accessMethods.ReadByte(peripheralOffset);
                    }
                    finally
                    {
                        currentAccess = previousAccess;
                    }
                }
            }
        }

        public byte ReadByteWithState(ulong address, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.Byte;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} but failed on context state conversion, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }
            return ReadByte(address, context, state);
        }

        public void WriteByte(ulong address, byte value, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.Byte;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to write {0} bytes at 0x{1:X}, with incorrect permissions, write ignored.",
                    (uint)accessWidth,
                    address
                );
                return;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} which is inside a locked address range, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenWrite;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning, address, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2), accessWidth);
                    }
                    return;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    ReportNonExistingWrite(address, value, tag, accessWidth);
                    return;
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) to locked peripheral at 0x{2:X}, write ignored",
                        (uint)accessWidth, value, address);
                    return;
                }

                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    var invalidationCtx = delayedInvalidation ? context as IHasDelayedInvalidationContext : null;
                    using(var ctx = invalidationCtx?.EnterDelayedInvalidationContext())
                    {
                        if(accessMethods.SetAbsoluteAddress == null)
                        {
                            accessMethods.WriteByte(peripheralOffset, value);
                            return;
                        }
                        accessMethods.SetAbsoluteAddress(address);
                        var previousAccess = currentAccess;
                        currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                        try
                        {
                            accessMethods.WriteByte(peripheralOffset, value);
                        }
                        finally
                        {
                            currentAccess = previousAccess;
                        }
                    }
                }
            }
        }

        public void WriteByteWithState(ulong address, byte value, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.Byte;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} but failed on context state conversion, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }
            WriteByte(address, value, context, state);
        }

        public ushort ReadWord(ulong address, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.Word;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to read {0} bytes at 0x{1:X}, with incorrect permissions, returning 0.",
                    (uint)accessWidth,
                    address
                );
                return 0;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} which is inside a locked address range, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenRead;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning.TrimEnd('.') + ", returning 0x{2}.", address, accessWidth, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2));
                    }
                    return (ushort)foundTag.DefaultValue;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    return (ushort)ReportNonExistingRead(address, tag, accessWidth);
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to read from locked peripheral {0} at 0x{1:X}, returning 0", accessMethods.Peripheral.GetName(), address);
                    return 0;
                }
                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    if(accessMethods.SetAbsoluteAddress == null)
                    {
                        return accessMethods.ReadWord(peripheralOffset);
                    }
                    accessMethods.SetAbsoluteAddress(address);
                    var previousAccess = currentAccess;
                    currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                    try
                    {
                        return accessMethods.ReadWord(peripheralOffset);
                    }
                    finally
                    {
                        currentAccess = previousAccess;
                    }
                }
            }
        }

        public ushort ReadWordWithState(ulong address, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.Word;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} but failed on context state conversion, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }
            return ReadWord(address, context, state);
        }

        public void WriteWord(ulong address, ushort value, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.Word;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to write {0} bytes at 0x{1:X}, with incorrect permissions, write ignored.",
                    (uint)accessWidth,
                    address
                );
                return;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} which is inside a locked address range, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenWrite;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning, address, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2), accessWidth);
                    }
                    return;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    ReportNonExistingWrite(address, value, tag, accessWidth);
                    return;
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) to locked peripheral at 0x{2:X}, write ignored",
                        (uint)accessWidth, value, address);
                    return;
                }

                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    var invalidationCtx = delayedInvalidation ? context as IHasDelayedInvalidationContext : null;
                    using(var ctx = invalidationCtx?.EnterDelayedInvalidationContext())
                    {
                        if(accessMethods.SetAbsoluteAddress == null)
                        {
                            accessMethods.WriteWord(peripheralOffset, value);
                            return;
                        }
                        accessMethods.SetAbsoluteAddress(address);
                        var previousAccess = currentAccess;
                        currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                        try
                        {
                            accessMethods.WriteWord(peripheralOffset, value);
                        }
                        finally
                        {
                            currentAccess = previousAccess;
                        }
                    }
                }
            }
        }

        public void WriteWordWithState(ulong address, ushort value, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.Word;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} but failed on context state conversion, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }
            WriteWord(address, value, context, state);
        }

        public uint ReadDoubleWord(ulong address, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.DoubleWord;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to read {0} bytes at 0x{1:X}, with incorrect permissions, returning 0.",
                    (uint)accessWidth,
                    address
                );
                return 0;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} which is inside a locked address range, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenRead;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning.TrimEnd('.') + ", returning 0x{2}.", address, accessWidth, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2));
                    }
                    return (uint)foundTag.DefaultValue;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    return (uint)ReportNonExistingRead(address, tag, accessWidth);
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to read from locked peripheral {0} at 0x{1:X}, returning 0", accessMethods.Peripheral.GetName(), address);
                    return 0;
                }
                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    if(accessMethods.SetAbsoluteAddress == null)
                    {
                        return accessMethods.ReadDoubleWord(peripheralOffset);
                    }
                    accessMethods.SetAbsoluteAddress(address);
                    var previousAccess = currentAccess;
                    currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                    try
                    {
                        return accessMethods.ReadDoubleWord(peripheralOffset);
                    }
                    finally
                    {
                        currentAccess = previousAccess;
                    }
                }
            }
        }

        public uint ReadDoubleWordWithState(ulong address, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.DoubleWord;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} but failed on context state conversion, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }
            return ReadDoubleWord(address, context, state);
        }

        public void WriteDoubleWord(ulong address, uint value, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.DoubleWord;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to write {0} bytes at 0x{1:X}, with incorrect permissions, write ignored.",
                    (uint)accessWidth,
                    address
                );
                return;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} which is inside a locked address range, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenWrite;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning, address, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2), accessWidth);
                    }
                    return;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    ReportNonExistingWrite(address, value, tag, accessWidth);
                    return;
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) to locked peripheral at 0x{2:X}, write ignored",
                        (uint)accessWidth, value, address);
                    return;
                }

                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    var invalidationCtx = delayedInvalidation ? context as IHasDelayedInvalidationContext : null;
                    using(var ctx = invalidationCtx?.EnterDelayedInvalidationContext())
                    {
                        if(accessMethods.SetAbsoluteAddress == null)
                        {
                            accessMethods.WriteDoubleWord(peripheralOffset, value);
                            return;
                        }
                        accessMethods.SetAbsoluteAddress(address);
                        var previousAccess = currentAccess;
                        currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                        try
                        {
                            accessMethods.WriteDoubleWord(peripheralOffset, value);
                        }
                        finally
                        {
                            currentAccess = previousAccess;
                        }
                    }
                }
            }
        }

        public void WriteDoubleWordWithState(ulong address, uint value, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.DoubleWord;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} but failed on context state conversion, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }
            WriteDoubleWord(address, value, context, state);
        }

        public ulong ReadQuadWord(ulong address, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.QuadWord;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to read {0} bytes at 0x{1:X}, with incorrect permissions, returning 0.",
                    (uint)accessWidth,
                    address
                );
                return 0;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} which is inside a locked address range, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenRead;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning.TrimEnd('.') + ", returning 0x{2}.", address, accessWidth, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2));
                    }
                    return (ulong)foundTag.DefaultValue;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    return (ulong)ReportNonExistingRead(address, tag, accessWidth);
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to read from locked peripheral {0} at 0x{1:X}, returning 0", accessMethods.Peripheral.GetName(), address);
                    return 0;
                }
                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    if(accessMethods.SetAbsoluteAddress == null)
                    {
                        return accessMethods.ReadQuadWord(peripheralOffset);
                    }
                    accessMethods.SetAbsoluteAddress(address);
                    var previousAccess = currentAccess;
                    currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                    try
                    {
                        return accessMethods.ReadQuadWord(peripheralOffset);
                    }
                    finally
                    {
                        currentAccess = previousAccess;
                    }
                }
            }
        }

        public ulong ReadQuadWordWithState(ulong address, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.QuadWord;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to read {0} bytes at 0x{1:X} but failed on context state conversion, returning 0",
                    (uint)accessWidth, address);
                return 0;
            }
            return ReadQuadWord(address, context, state);
        }

        public void WriteQuadWord(ulong address, ulong value, IPeripheral context = null, ulong? cpuState = null)
        {
            var accessWidth = SysbusAccessWidth.QuadWord;
            if(context is BaseCPU cpu && cpu.CheckExternalPermissions(address) == 0)
            {
                this.WarningLog(
                    "Tried to write {0} bytes at 0x{1:X}, with incorrect permissions, write ignored.",
                    (uint)accessWidth,
                    address
                );
                return;
            }

            if(IsAddressRangeLocked(address.By((ulong)accessWidth), context))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} which is inside a locked address range, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }

            using(SetLocalContext(context, cpuState))
            {
                TryGetTag(address, out var tag);
                var warning = TagOverriddenWrite;
                if(tag is TagEntry foundTag && foundTag.OverridePeripheralAccesses)
                {
                    warning = EnterTag(warning, foundTag);
                    if(!foundTag.Silent)
                    {
                        warning = DecorateWithCPUNameAndPC(warning);
                        this.Log(LogLevel.Warning, warning, address, foundTag.DefaultValue.ToString("X16").Substring(16 - (int)accessWidth * 2), accessWidth);
                    }
                    return;
                }

                if(!TryFindPeripheralAccessMethods(address, context, out var accessMethods, out var startAddress, out var offset, cpuState))
                {
                    ReportNonExistingWrite(address, value, tag, accessWidth);
                    return;
                }
                if(!IsPeripheralEnabled(accessMethods.Peripheral))
                {
                    this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) to locked peripheral at 0x{2:X}, write ignored",
                        (uint)accessWidth, value, address);
                    return;
                }

                lock(accessMethods.Lock)
                {
                    var peripheralOffset = checked((long)((address - startAddress) + offset));
                    var invalidationCtx = delayedInvalidation ? context as IHasDelayedInvalidationContext : null;
                    using(var ctx = invalidationCtx?.EnterDelayedInvalidationContext())
                    {
                        if(accessMethods.SetAbsoluteAddress == null)
                        {
                            accessMethods.WriteQuadWord(peripheralOffset, value);
                            return;
                        }
                        accessMethods.SetAbsoluteAddress(address);
                        var previousAccess = currentAccess;
                        currentAccess = new CurrentAccess(accessMethods.Peripheral, address);
                        try
                        {
                            accessMethods.WriteQuadWord(peripheralOffset, value);
                        }
                        finally
                        {
                            currentAccess = previousAccess;
                        }
                    }
                }
            }
        }

        public void WriteQuadWordWithState(ulong address, ulong value, IPeripheral context, IContextState stateObj)
        {
            var accessWidth = SysbusAccessWidth.QuadWord;
            if(!TryConvertStateToUlongForContext(context, stateObj, out ulong? state))
            {
                this.Log(LogLevel.Warning, "Tried to write {0} bytes (0x{1:X}) at 0x{2:X} but failed on context state conversion, write ignored",
                    (uint)accessWidth, value, address);
                return;
            }
            WriteQuadWord(address, value, context, state);
        }

        public void ClearHookAfterPeripheralRead<T>(IBusPeripheral peripheral)
        {
            SetHookAfterPeripheralRead<T>(peripheral, null);
        }

        public void SetHookAfterPeripheralRead<T>(IBusPeripheral peripheral, Func<T, long, T> hook, Range? subrange = null)
        {
            if(!Machine.IsRegistered(peripheral))
            {
                throw new RecoverableException(string.Format("Cannot set hook on peripheral {0}, it is not registered.", peripheral));
            }
            var type = typeof(T);
            if(type == typeof(byte))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.ReadByte.Target is ReadHookWrapper<byte>)
                        {
                            pam.ReadByte = new BusAccess.ByteReadMethod(((ReadHookWrapper<byte>)pam.ReadByte.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.ReadByte = new BusAccess.ByteReadMethod(new ReadHookWrapper<byte>(pam, new Func<long, byte>(pam.ReadByte), (Func<byte, long, byte>)(object)hook, subrange).Read);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(ushort))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.ReadWord.Target is ReadHookWrapper<ushort>)
                        {
                            pam.ReadWord = new BusAccess.WordReadMethod(((ReadHookWrapper<ushort>)pam.ReadWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.ReadWord = new BusAccess.WordReadMethod(new ReadHookWrapper<ushort>(pam, new Func<long, ushort>(pam.ReadWord), (Func<ushort, long, ushort>)(object)hook, subrange).Read);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(uint))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.ReadDoubleWord.Target is ReadHookWrapper<uint>)
                        {
                            pam.ReadDoubleWord = new BusAccess.DoubleWordReadMethod(((ReadHookWrapper<uint>)pam.ReadDoubleWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.ReadDoubleWord = new BusAccess.DoubleWordReadMethod(new ReadHookWrapper<uint>(pam, new Func<long, uint>(pam.ReadDoubleWord), (Func<uint, long, uint>)(object)hook, subrange).Read);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(ulong))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.ReadQuadWord.Target is ReadHookWrapper<ulong>)
                        {
                            pam.ReadQuadWord = new BusAccess.QuadWordReadMethod(((ReadHookWrapper<ulong>)pam.ReadQuadWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.ReadQuadWord = new BusAccess.QuadWordReadMethod(new ReadHookWrapper<ulong>(pam, new Func<long, ulong>(pam.ReadQuadWord), (Func<ulong, long, ulong>)(object)hook, subrange).Read);
                        }
                        return pam;
                    });
                }
                return;
            }
        }

        public void ClearHookBeforePeripheralWrite<T>(IBusPeripheral peripheral)
        {
            SetHookBeforePeripheralWrite<T>(peripheral, null);
        }

        public void SetHookBeforePeripheralWrite<T>(IBusPeripheral peripheral, Func<T, long, T> hook, Range? subrange = null)
        {
            if(!Machine.IsRegistered(peripheral))
            {
                throw new RecoverableException(string.Format("Cannot set hook on peripheral {0}, it is not registered.", peripheral));
            }
            var type = typeof(T);
            if(type == typeof(byte))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.WriteByte.Target is WriteHookWrapper<byte>)
                        {
                            pam.WriteByte = new BusAccess.ByteWriteMethod(((WriteHookWrapper<byte>)pam.WriteByte.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.WriteByte = new BusAccess.ByteWriteMethod(new WriteHookWrapper<byte>(pam, new Action<long, byte>(pam.WriteByte), (Func<byte, long, byte>)(object)hook, subrange).Write);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(ushort))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.WriteWord.Target is WriteHookWrapper<ushort>)
                        {
                            pam.WriteWord = new BusAccess.WordWriteMethod(((WriteHookWrapper<ushort>)pam.WriteWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.WriteWord = new BusAccess.WordWriteMethod(new WriteHookWrapper<ushort>(pam, new Action<long, ushort>(pam.WriteWord), (Func<ushort, long, ushort>)(object)hook, subrange).Write);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(uint))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.WriteDoubleWord.Target is WriteHookWrapper<uint>)
                        {
                            pam.WriteDoubleWord = new BusAccess.DoubleWordWriteMethod(((WriteHookWrapper<uint>)pam.WriteDoubleWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.WriteDoubleWord = new BusAccess.DoubleWordWriteMethod(new WriteHookWrapper<uint>(pam, new Action<long, uint>(pam.WriteDoubleWord), (Func<uint, long, uint>)(object)hook, subrange).Write);
                        }
                        return pam;
                    });
                }
                return;
            }
            if(type == typeof(ulong))
            {
                foreach(var peripherals in AllPeripherals)
                {
                    peripherals.VisitAccessMethods(peripheral, pam =>
                    {
                        if(pam.WriteQuadWord.Target is WriteHookWrapper<ulong>)
                        {
                            pam.WriteQuadWord = new BusAccess.QuadWordWriteMethod(((WriteHookWrapper<ulong>)pam.WriteQuadWord.Target).OriginalMethod);
                        }
                        if(hook != null)
                        {
                            pam.WriteQuadWord = new BusAccess.QuadWordWriteMethod(new WriteHookWrapper<ulong>(pam, new Action<long, ulong>(pam.WriteQuadWord), (Func<ulong, long, ulong>)(object)hook, subrange).Write);
                        }
                        return pam;
                    });
                }
                return;
            }
        }

        private bool TryFindPeripheralAccessMethods(ulong address, IPeripheral context, out PeripheralAccessMethods accessMethods, out ulong startAddress, out ulong offset, ulong? cpuState = null)
        {
            if(context == null)
            {
                TryGetCurrentCPU(out var cpu);
                context = cpu;
            }
            if(context != null)
            {
                if(peripheralsCollectionByContext.TryGetValue(context, cpuState, out var collection))
                {
                    accessMethods = collection.FindAccessMethods(address, out startAddress, out var _, out offset);
                    if(accessMethods != null)
                    {
                        return true;
                    }
                }
            }
            accessMethods = peripheralsCollectionByContext[null].FindAccessMethods(address, out startAddress, out _, out offset);
            return accessMethods != null;
        }
    }
}