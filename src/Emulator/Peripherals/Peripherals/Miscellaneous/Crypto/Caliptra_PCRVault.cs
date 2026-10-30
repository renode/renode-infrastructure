//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Crypto;

// This is an implementation of: https://chipsalliance.github.io/caliptra-web/docs/2.1/hardware/hardware_spec.html?#pcr-vault
public class Caliptra_PCRVault : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_PCRVault(IMachine machine) : base(machine)
    {
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        for(var i = 0; i < pcrSlots.Length; i++)
        {
            pcrSlots[i] = new PcrEntry(this, i);
        }
    }

    public bool TrySetPcr(uint slot, uint[] pcr)
    {
        if(slot >= NumberOfSlots)
        {
            this.ErrorLog("Trying to write to slot {0}, but there are at most {1} slots implemented", slot, NumberOfSlots);
            return false;
        }

        pcrSlots[slot].WritePcr(pcr);
        return true;
    }

    public bool TryGetPcr(uint slot, out uint[] outPcr)
    {
        outPcr = null;
        if(slot >= NumberOfSlots)
        {
            this.ErrorLog("Trying to read from slot {0}, but there are at most {1} slots implemented", slot, NumberOfSlots);
            return false;
        }

        outPcr = pcrSlots[slot].ReadPcr();
        return true;
    }

    public long Size => 0xC00;

    public int SlotsCount => NumberOfSlots;

    public int PcrSizeDwords => PcrSize;

    public int PcrSizeBytes => PcrSize * sizeof(uint);

    private void DefineRegisters()
    {
        Registers.PcrControl.DefineMany(this, NumberOfSlots, (register, idx) =>
        {
            register
                .WithFlag(0, writeCallback: (_, val) => pcrSlots[idx].Locked |= val, valueProviderCallback: _ => pcrSlots[idx].Locked, name: "lock")
                .WithFlag(1, writeCallback: (_, val) => { if(val) pcrSlots[idx].Clear(); }, name: "clear")
                .WithReservedBits(2, 30);
        });

        Registers.PcrEntry.DefineMany(this, PcrSize * NumberOfSlots, (register, idx) =>
        {
            int slotIdx = idx / PcrSize;
            int dwordIdx = idx % PcrSize;

            register.WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ =>
            {
                return pcrSlots[slotIdx].ReadPcr()[dwordIdx];
            }, name: "data");
        });
    }

    private readonly PcrEntry[] pcrSlots = new PcrEntry[NumberOfSlots];

    private const int NumberOfSlots = 32;
    private const int PcrSize = 12;

    private struct PcrEntry
    {
        public PcrEntry(IPeripheral parent, int i)
        {
            this.parent = parent;
            Idx = i;
            entry = new uint[PcrSize];
        }

        public void WritePcr(uint[] newPcr)
        {
            Array.Clear(entry);

            if(newPcr.Length > entry.Length)
            {
                parent.ErrorLog("Trying to write {0} dwords to PCR entry {1} of max size {2}", newPcr.Length, Idx, entry.Length);
                return;
            }

            Array.Copy(newPcr, entry, newPcr.Length);
        }

        public uint[] ReadPcr()
        {
            return this.entry;
        }

        public void Clear()
        {
            if(Locked)
            {
                parent.WarningLog("PCR vault slot {0} cannot be cleared, since it was locked", Idx);
                return;
            }
            Array.Clear(entry);
        }

        public bool Locked { get; set; }

        public int Idx { get; }

        private readonly uint[] entry;
        private readonly IPeripheral parent;
    }

    private enum Registers
    {
        PcrControl = 0x0,
        PcrEntry = 0x600,
    }
}