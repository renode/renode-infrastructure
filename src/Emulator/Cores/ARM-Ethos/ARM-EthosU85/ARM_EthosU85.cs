//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

// The M55 executes firmware; this device consumes the NPU queue submitted through MMIO.
public partial class ARM_EthosU85 : ARM_EthosBase
{
    public ARM_EthosU85(IMachine machine, uint macsPerCycle = 256) : base(machine, macsPerCycle)
    {
    }

    public override long Size => 0x2000;

    private record U85Config(ulong MacsLog2, ulong AxiSramLog2, ulong AxiExtLog2, uint NumWd, ulong NumWdLog2, uint Depthwise8BitPadding, uint Depthwise16BitPadding);

    private static readonly Dictionary<uint, U85Config> Configs = new()
    {
        [128]  = new(7,  1, 0, 1, 0, 0, 2),
        [256]  = new(8,  1, 0, 1, 0, 0, 2),
        [512]  = new(9,  1, 0, 2, 1, 2, 2),
        [1024] = new(10, 1, 1, 4, 2, 6, 6),
        [2048] = new(11, 2, 1, 4, 2, 6, 6),
    };

    protected override void SetConfig()
    {
        if(!Configs.TryGetValue(macsPerCycle, out var configs))
        {
            throw new ConstructionException("Ethos-U85 supports 128, 256, 512, 1024, or 2048 MACs per cycle");
        }
        this.configs = configs;
    }

    protected override void QueueUpdated()
    {
        base.QueueUpdated();
        if(!isRunning.Value)
        {
            resumeAfterStop = false;
        }
    }

    protected override void ResetNPU()
    {
        base.ResetNPU();
        // All registers and internal RAMs are cleared on reset (U85 TRM 2.2, 2.3.5)
        Array.Clear(lookupTable);
        ResetChaining();
        commandRegisters = new U85CommandRegisterState();
        resumeAfterStop = false;
    }

    protected override bool RaisesIrqOnParseError => true; // U85 TRM 3.3.1.2

    protected override bool Supports64BitActivations => true;

    // U85 TRM rescale()
    protected override int AveragePoolReciprocalBits => 30;

    private bool stopRequested; // U85 TRM 3.3.1.3 stop_request
    private bool resumeAfterStop;
    private U85Config configs = null!;
    private readonly byte[] lookupTable = new byte[2048]; // U85 TRM 2.6.2
}
