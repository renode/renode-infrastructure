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
using Antmicro.Renode.Utilities;

using Org.BouncyCastle.Crypto.Digests;

namespace Antmicro.Renode.Peripherals.Crypto
{
    // Register layout and model behaviour follow ChromiumOS Zephyr's EM32 SHA driver:
    // https://chromium.googlesource.com/chromiumos/third_party/zephyrproject/+/c9ade416942fd5af66f09487cbd01cc7779ae965/modules/hal/elan_module/drivers/crypto/crypto_em32_sha.c
    public class EM32F967_Encrypt : BasicDoubleWordPeripheral, IKnownSize
    {
        public EM32F967_Encrypt(IMachine machine) : base(machine)
        {
            hash = new Sha256Digest();
            IRQ = new GPIO();
            digest = new byte[hash.GetDigestSize()];
            BuildRegisterCollection();
        }

        public override void Reset()
        {
            base.Reset();
            ResetHashState();
            started = false;
            done = false;
            UpdateIRQ();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        private void BuildRegisterCollection()
        {
            Registers.Control.Define(this)
                .WithFlag(0, out startRequest, FieldMode.Write, name: "SHA_STR (Start)")
                .WithFlag(1, out interruptClear, FieldMode.Write, name: "SHA_INT_CLR")
                .WithFlag(2, out resetRequest, FieldMode.Write, name: "SHA_RST")
                // READY remains asserted until reset because the model does not simulate processing time.
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => started, name: "SHA_READY (Started)")
                .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => done, name: "SHA_STA (Status)")
                .WithFlag(5, out interruptMask, name: "SHA_INT_MASK")
                .WithReservedBits(6, 2)
                .WithFlag(8, out writeReverse, name: "SHA_WR_REV")
                .WithFlag(9, out readReverse, name: "SHA_RD_REV")
                .WithReservedBits(10, 22)
                // Handle all command bits together so SHA_RST takes priority when several are set.
                .WithWriteCallback((_, __) => WriteControl());

            Registers.Input.Define(this)
                .WithValueField(0, 32, out inputWord, FieldMode.Write, name: "SHA_IN")
                .WithWriteCallback((_, __) => WriteInput(GetInputWithEndianness()));

            Registers.Output.DefineMany(this,
                count: (uint)(digest.Length / sizeof(uint)),
                stepInBytes: sizeof(uint),
                setup: (register, index) => register.WithValueField(0, 32, FieldMode.Read,
                    valueProviderCallback: _ => GetDigestWithEndianness(index), name: $"SHA_OUT_{index}"));

            Registers.DataLengthUpper.Define(this)
                .WithValueField(0, 27, out dataLengthUpper, name: "SHA_DATALEN_5832")
                .WithReservedBits(27, 5);
            Registers.DataLength.Define(this)
                .WithValueField(0, 32, out dataLength, name: "SHA_DATALEN");
            // The driver writes PAD_PACKET, but only VALID_BYTE affects the model's input length.
            Registers.PaddingControl.Define(this)
                .WithValueField(0, 5, name: "PAD_PACKET")
                .WithReservedBits(5, 3)
                .WithValueField(8, 2, out validBytes, name: "VALID_BYTE")
                .WithReservedBits(10, 22);
        }

        private void WriteControl()
        {
            if(resetRequest.Value)
            {
                Reset();
                this.NoisyLog("SHA reset");
                return;
            }
            if(interruptClear.Value)
            {
                done = false;
            }
            if(startRequest.Value)
            {
                StartHash();
            }
            UpdateIRQ();
        }

        private void StartHash()
        {
            ResetHashState();
            started = true;
            done = false;
            expectedWords = ConfiguredWordCount;
            this.NoisyLog("SHA start: words={0}, upper={1}", dataLength.Value, dataLengthUpper.Value);
            TryFinishHash();
        }

        private void WriteInput(byte[] inputBytes)
        {
            if(!started || done)
            {
                return;
            }

            receivedWords++;
            var isLastWord = receivedWords == expectedWords;
            var wordLength = isLastWord ? ValidBytesInLastWord : sizeof(uint);
            hash.BlockUpdate(inputBytes, 0, wordLength);
            TryFinishHash();
        }

        private void TryFinishHash()
        {
            if(receivedWords != expectedWords || done)
            {
                return;
            }

            ExposeDigest();
            done = true;
            UpdateIRQ();
        }

        private void ExposeDigest()
        {
            hash.DoFinal(digest, 0);
            this.NoisyLog("SHA complete: digest={0}", BitConverter.ToString(digest));
        }

        private byte[] GetInputWithEndianness()
        {
            var word = (uint)inputWord.Value;
            return BitConverter.GetBytes(writeReverse.Value ? word : Misc.SwapBytesUInt(word));
        }

        private uint GetDigestWithEndianness(int index)
        {
            var word = digest.AsSpan(index * sizeof(uint), sizeof(uint))
                .ToArray().ToUInt32Smart();
            return readReverse.Value ? word : Misc.SwapBytesUInt(word);
        }

        private void ResetHashState()
        {
            hash.Reset();
            Array.Clear(digest, 0, digest.Length);
            receivedWords = 0;
            expectedWords = 0;
        }

        private void UpdateIRQ()
        {
            var active = done && interruptMask.Value;
            if(IRQ.IsSet != active)
            {
                this.NoisyLog("SHA IRQ {0}", active ? "set" : "cleared");
            }
            IRQ.Set(active);
        }

        private int ValidBytesInLastWord => validBytes.Value == 0 ? sizeof(uint) : (int)validBytes.Value;

        private ulong ConfiguredWordCount => (dataLengthUpper.Value << 32) | dataLength.Value;

        private ulong receivedWords;
        private ulong expectedWords;
        private IValueRegisterField dataLengthUpper;
        private IValueRegisterField dataLength;
        private IValueRegisterField inputWord;
        private IValueRegisterField validBytes;
        private IFlagRegisterField startRequest;
        private IFlagRegisterField interruptClear;
        private IFlagRegisterField resetRequest;
        private IFlagRegisterField interruptMask;
        private IFlagRegisterField writeReverse;
        private IFlagRegisterField readReverse;
        private bool started;
        private bool done;
        private readonly byte[] digest;

        private readonly Sha256Digest hash;

        private enum Registers
        {
            Control = 0x00,
            Input = 0x04,
            Output = 0x08,
            DataLengthUpper = 0x28,
            DataLength = 0x2C,
            PaddingControl = 0x30,
        }
    }
}
