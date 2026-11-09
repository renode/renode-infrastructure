//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Security.Cryptography;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Crypto;

// This is an implementation of: https://chipsalliance.github.io/caliptra-web/docs/2.1/hardware/hardware_spec.html#deobfuscation-engine
// Register semantics follow caliptra-rtl (src/doe/rtl/doe_reg.rdl, doe_cbc.sv, doe_fsm.sv);
// data conventions follow the caliptra-sw software emulator (sw-emulator/lib/periph/src/doe.rs).
//
// The DOE AES-256-CBC decrypts the obfuscated fuse secrets (UDS seed, field entropy, HEK seed)
// with the obfuscation key and stores the result directly in a Key Vault slot.
// The fuse secrets are not modeled: as in the reference emulator, a part that is not debug locked
// substitutes all-ones for both the secrets and the obfuscation key. Operations complete immediately.
// Each flow can be run once; running it again only reports completion, as in hardware.
public class Caliptra_DOE : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_DOE(IMachine machine, Caliptra_KeyVault keyVault) : base(machine)
    {
        this.keyVault = keyVault;

        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(iv);
        valid = false;
        error = false;
        udsFlowDone = false;
        feFlowDone = false;
        hekFlowDone = false;
        secretsCleared = false;
    }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.IV.DefineMany(this, (uint)iv.Length, (register, idx) =>
        {
            register.WithValueField(0, 32,
                valueProviderCallback: _ => iv[idx],
                writeCallback: (_, val) => iv[idx] = (uint)val,
                name: $"IV_{idx}");
        });

        Registers.Control.Define(this)
            .WithValueField(0, 2, out command, name: "CMD")
            .WithValueField(2, 5, out destination, name: "DEST")
            .WithValueField(7, 2, out commandExtension, name: "CMD_EXT")
            .WithReservedBits(9, 23)
            .WithWriteCallback((_, __) => ExecuteCommand());

        Registers.Status.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "READY")
            .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => valid, name: "VALID")
            .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => udsFlowDone, name: "UDS_FLOW_DONE")
            .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => feFlowDone, name: "FE_FLOW_DONE")
            .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => secretsCleared, name: "DEOBF_SECRETS_CLEARED")
            .WithFlag(5, FieldMode.Read, valueProviderCallback: _ => hekFlowDone, name: "HEK_FLOW_DONE")
            .WithReservedBits(6, 2)
            .WithFlag(8, FieldMode.Read, valueProviderCallback: _ => error, name: "ERROR")
            .WithReservedBits(9, 23);

        Registers.GlobalIntrEn.Define(this)
            .WithTaggedFlag("error_en", 0)
            .WithTaggedFlag("notif_en", 1)
            .WithReservedBits(2, 30);

        Registers.ErrorIntrEn.Define(this)
            .WithTaggedFlag("error0_en", 0)
            .WithTaggedFlag("error1_en", 1)
            .WithTaggedFlag("error2_en", 2)
            .WithTaggedFlag("error3_en", 3)
            .WithReservedBits(4, 28);

        Registers.NotifIntrEn.Define(this)
            .WithTaggedFlag("notif_cmd_done_en", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorGlobalIntr.Define(this)
            .WithTaggedFlag("agg_sts", 0)
            .WithReservedBits(1, 31);

        Registers.NotifGlobalIntr.Define(this)
            .WithTaggedFlag("agg_sts", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorInternalIntr.Define(this)
            .WithTaggedFlag("error0_sts", 0)
            .WithTaggedFlag("error1_sts", 1)
            .WithTaggedFlag("error2_sts", 2)
            .WithTaggedFlag("error3_sts", 3)
            .WithReservedBits(4, 28);

        Registers.NotifInternalIntr.Define(this)
            .WithTaggedFlag("notif_cmd_done_sts", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorIntrTrig.Define(this)
            .WithTaggedFlag("error0_trig", 0)
            .WithTaggedFlag("error1_trig", 1)
            .WithTaggedFlag("error2_trig", 2)
            .WithTaggedFlag("error3_trig", 3)
            .WithReservedBits(4, 28);

        Registers.NotifIntrTrig.Define(this)
            .WithTaggedFlag("notif_cmd_done_trig", 0)
            .WithReservedBits(1, 31);
    }

    private void ExecuteCommand()
    {
        // Any write to CTRL clears VALID and ERROR
        valid = false;
        error = false;

        var slot = (uint)destination.Value;
        // CMD_EXT extends CMD into a single 4-bit command encoding
        var fullCommand = (Command)((commandExtension.Value << 2) | command.Value);
        switch(fullCommand)
        {
        case Command.Idle:
            return;
        case Command.DeobfuscateUds:
            RunFlow(ref udsFlowDone, UdsSeedLength, slot, KeyDestination);
            break;
        case Command.DeobfuscateFieldEntropy:
            RunFlow(ref feFlowDone, FieldEntropyLength, slot, KeyDestination);
            break;
        case Command.DeobfuscateHekSeed:
            RunFlow(ref hekFlowDone, HekSeedLength, slot, HekSeedDestination);
            break;
        case Command.ClearSecrets:
            // Fuse secrets are not modeled, only report that they were cleared; the IV is zeroized
            Array.Clear(iv);
            secretsCleared = true;
            break;
        default:
            this.Log(LogLevel.Warning, "Invalid command 0x{0:X} (CMD_EXT 0x{1:X}, CMD 0x{2:X}), ignoring", (uint)fullCommand, commandExtension.Value, command.Value);
            return;
        }

        // CMD and CMD_EXT clear once the command completes
        command.Value = 0;
        commandExtension.Value = 0;
        valid = true;
    }

    private void RunFlow(ref bool flowDone, int length, uint slot, Caliptra_KeyVault.DestinationCode keyDestination)
    {
        // Each flow is locked after its first run; a repeated request only reports completion
        if(flowDone)
        {
            return;
        }
        // The flow is locked even when the Key Vault write fails
        flowDone = true;
        error = !Deobfuscate(length, slot, keyDestination);
    }

    private bool Deobfuscate(int length, uint slot, Caliptra_KeyVault.DestinationCode keyDestination)
    {
        // Not debug locked: the secret and the obfuscation key read as all-ones
        var cipherText = new byte[length];
        Array.Fill(cipherText, (byte)0xFF);
        var key = new byte[ObfuscationKeyLength];
        Array.Fill(key, (byte)0xFF);

        // IV registers hold big-endian dwords of the IV
        var ivBytes = BitHelper.ToBigEndianBytes(iv);

        byte[] plainText;
        using(var aes = Aes.Create())
        {
            aes.Key = key;
            plainText = aes.DecryptCbc(cipherText, ivBytes, PaddingMode.None);
        }

        // Key Vault words hold big-endian dwords of the plaintext, which is how its consumers (e.g. HMAC) read them back
        if(!keyVault.TrySetKey(slot, BitHelper.ToUInt32Array(plainText, littleEndian: false), keyDestination))
        {
            this.Log(LogLevel.Warning, "Writing deobfuscated secret to KeyVault slot {0} failed", slot);
            return false;
        }
        return true;
    }

    private IValueRegisterField command;
    private IValueRegisterField destination;
    private IValueRegisterField commandExtension;

    private bool valid;
    private bool error;
    private bool udsFlowDone;
    private bool feFlowDone;
    private bool hekFlowDone;
    private bool secretsCleared;

    private readonly uint[] iv = new uint[4];
    private readonly Caliptra_KeyVault keyVault;

    private const int ObfuscationKeyLength = 32;
    private const int UdsSeedLength = 64;
    private const int FieldEntropyLength = 32;
    private const int HekSeedLength = 32;

    private const Caliptra_KeyVault.DestinationCode KeyDestination = Caliptra_KeyVault.DestinationCode.HmacKey | Caliptra_KeyVault.DestinationCode.HmacBlock;
    private const Caliptra_KeyVault.DestinationCode HekSeedDestination = Caliptra_KeyVault.DestinationCode.HmacBlock;

    private enum Command
    {
        Idle = 0x0,
        DeobfuscateUds = 0x1,
        DeobfuscateFieldEntropy = 0x2,
        ClearSecrets = 0x3,
        DeobfuscateHekSeed = 0x4,
    }

    private enum Registers
    {
        IV = 0x000,
        Control = 0x010,
        Status = 0x014,

        // Interrupt Register Block
        GlobalIntrEn = 0x800,
        ErrorIntrEn = 0x804,
        NotifIntrEn = 0x808,
        ErrorGlobalIntr = 0x80C,
        NotifGlobalIntr = 0x810,
        ErrorInternalIntr = 0x814,
        NotifInternalIntr = 0x818,
        ErrorIntrTrig = 0x81C,
        NotifIntrTrig = 0x820,
    }
}
