//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 generic register block, for peripherals that are not modeled yet.
//
// - every 32-bit register keeps the last written value;
// - SetReset(offset, value): value after reset, 0 otherwise;
// - Force(offset, mask, value): bits forced on read ("ready", "done" bits);
// - Mirror(offset, sourceBit, targetBit): on read, the target bit copies the source bit
//   (e.g. a DONE bit following its ENA bit);
// - the first access to each offset is logged once (Warning), which lists the registers the firmware
//   really uses without flooding the log.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_StubBlock : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_StubBlock(long size = 0x1000, bool logFirstAccess = true)
        {
            Size = size;
            LogFirstAccess = logFirstAccess;
            Reset();
        }

        public void SetReset(long offset, uint value)
        {
            resetValues[offset] = value;
            values[offset] = value;
        }

        public void Force(long offset, uint mask, uint value)
        {
            forceMask[offset] = mask;
            forceValue[offset] = value & mask;
        }

        public void Mirror(long offset, int sourceBit, int targetBit)
        {
            if(!mirrors.TryGetValue(offset, out var list))
            {
                list = new List<Tuple<int, int>>();
                mirrors[offset] = list;
            }
            list.Add(Tuple.Create(sourceBit, targetBit));
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!values.TryGetValue(offset, out var v))
            {
                v = 0;
            }
            if(forceMask.TryGetValue(offset, out var mask))
            {
                v = (v & ~mask) | forceValue[offset];
            }
            if(mirrors.TryGetValue(offset, out var pairs))
            {
                foreach(var p in pairs)
                {
                    var bit = (v >> p.Item1) & 1u;
                    v = (v & ~(1u << p.Item2)) | (bit << p.Item2);
                }
            }
            Trace("read", offset, v);
            return v;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            values[offset] = value;
            Trace("write", offset, value);
        }

        public void Reset()
        {
            values.Clear();
            seen.Clear();
            foreach(var kv in resetValues)
            {
                values[kv.Key] = kv.Value;
            }
        }

        /// <summary>Offsets accessed since the start (register inventory).</summary>
        public string AccessedOffsets()
        {
            var list = new List<string>();
            foreach(var o in seen)
            {
                list.Add($"0x{o:X3}");
            }
            list.Sort();
            return string.Join(" ", list);
        }

        public long Size { get; }

        public bool LogFirstAccess { get; set; }

        private void Trace(string kind, long offset, uint value)
        {
            if(seen.Add(offset) && LogFirstAccess)
            {
                this.Log(LogLevel.Warning, "first {0} at offset 0x{1:X3} = 0x{2:X8}", kind, offset, value);
            }
        }

        private readonly Dictionary<long, uint> values = new Dictionary<long, uint>();

        private readonly Dictionary<long, uint> resetValues = new Dictionary<long, uint>();

        private readonly Dictionary<long, uint> forceMask = new Dictionary<long, uint>();

        private readonly Dictionary<long, uint> forceValue = new Dictionary<long, uint>();

        private readonly Dictionary<long, List<Tuple<int, int>>> mirrors = new Dictionary<long, List<Tuple<int, int>>>();

        private readonly HashSet<long> seen = new HashSet<long>();
    }
}
