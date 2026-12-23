//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 AES accelerator: AES-128 / AES-256, typical mode (one block in registers) and DMA mode (GDMA).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/hwcrypto_reg.h
//     KEY_0..7 0x00..0x1C, TEXT_IN 0x20..0x2C, TEXT_OUT 0x30..0x3C, MODE 0x40 (0 enc-128, 2 enc-256, 4 dec-128,
//     6 dec-256), TRIGGER 0x48, STATE 0x4C (0 idle, 1 busy, 2 done), IV_MEM 0x50..0x5C, DMA_ENABLE 0x90,
//     BLOCK_MODE 0x94 (0 ECB, 1 CBC, 2 OFB, 3 CTR, 4 CFB8, 5 CFB128), BLOCK_NUM 0x98, INC_SEL 0x9C (0: 32-bit
//     counter), INT_CLEAR 0xAC, INT_ENA 0xB0, DATE 0xB4, DMA_EXIT 0xB8
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/aes_ll.h: key, text and IV are used in memory order;
//     components/mbedtls/port/aes/dma/esp_aes.c reads IV_MEM back after CBC, CFB, OFB and CTR operations
//
// Typical mode: TRIGGER transforms TEXT_IN into TEXT_OUT with ECB. DMA mode: TRIGGER reads BLOCK_NUM blocks from
// GDMA (peripheral 6), applies BLOCK_MODE with IV_MEM, writes the result back by GDMA and updates IV_MEM;
// STATE stays "done" until DMA_EXIT. Everything completes at once. GCM is not supported by the C6 hardware.
// IRQ source 73.
//
using System;
using System.Security.Cryptography;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Aes : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Aes(ESP32C6_Gdma dma = null, int dmaPeripheral = 6)
        {
            this.dma = dma;
            this.dmaPeripheral = dmaPeripheral;
            IRQ = new GPIO();
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < 0x20)
            {
                return BitConverter.ToUInt32(key, (int)offset);
            }
            if(offset < 0x30)
            {
                return BitConverter.ToUInt32(textIn, (int)(offset - 0x20));
            }
            if(offset < 0x40)
            {
                return BitConverter.ToUInt32(textOut, (int)(offset - 0x30));
            }
            if(offset >= IvMem && offset < IvMem + 16)
            {
                return BitConverter.ToUInt32(iv, (int)(offset - IvMem));
            }
            switch(offset)
            {
            case Mode: return mode;
            case State: return state;
            case DmaEnable: return dmaEnable;
            case BlockMode: return blockMode;
            case BlockNum: return blockNum;
            case IncSel: return incSel;
            case IntEna: return intEna;
            case Date: return 0x20191210;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var bytes = BitConverter.GetBytes(value);
            if(offset < 0x20)
            {
                Array.Copy(bytes, 0, key, offset, 4);
                return;
            }
            if(offset < 0x30)
            {
                Array.Copy(bytes, 0, textIn, offset - 0x20, 4);
                return;
            }
            if(offset >= IvMem && offset < IvMem + 16)
            {
                Array.Copy(bytes, 0, iv, offset - IvMem, 4);
                return;
            }
            switch(offset)
            {
            case Mode: mode = value & 0x7; break;
            case DmaEnable: dmaEnable = value & 1; break;
            case BlockMode: blockMode = value & 0x7; break;
            case BlockNum: blockNum = value; break;
            case IncSel: incSel = value & 1; break;
            case IntEna: intEna = value & 1; break;
            case IntClear: irq = false; break;
            case DmaExit: state = StateIdle; break;
            case Trigger:
                if(dmaEnable != 0)
                {
                    RunDma();
                    state = StateDone;
                }
                else
                {
                    textOut = Ecb(textIn);
                    Blocks++;
                    state = StateIdle;
                }
                irq = true;
                break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            Array.Clear(key, 0, key.Length);
            Array.Clear(textIn, 0, textIn.Length);
            textOut = new byte[16];
            Array.Clear(iv, 0, iv.Length);
            mode = dmaEnable = blockMode = blockNum = incSel = intEna = 0;
            state = StateIdle;
            irq = false;
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        /// <summary>Blocks processed since the start.</summary>
        public ulong Blocks { get; private set; }

        private static byte[] Xor(byte[] a, byte[] b)
        {
            var r = new byte[16];
            for(var i = 0; i < 16; i++)
            {
                r[i] = (byte)(a[i] ^ b[i]);
            }
            return r;
        }

        private byte[] Ecb(byte[] block, bool? forceEncrypt = null)
        {
            using(var aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = KeyBytes();
                var encrypt = forceEncrypt ?? !Decrypt;
                using(var t = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor())
                {
                    return t.TransformFinalBlock(block, 0, 16);
                }
            }
        }

        private byte[] KeyBytes()
        {
            var length = (mode & 3) == 2 ? 32 : 16;
            var k = new byte[length];
            Array.Copy(key, k, length);
            return k;
        }

        private void RunDma()
        {
            if(dma == null)
            {
                this.Log(LogLevel.Error, "DMA mode used without a GDMA");
                return;
            }
            var input = dma.ReadFromMemory(dmaPeripheral, (int)blockNum * 16, out var _);
            Array.Resize(ref input, (int)blockNum * 16);
            var output = new byte[input.Length];
            for(var b = 0; b < blockNum; b++)
            {
                var block = new byte[16];
                Array.Copy(input, 16 * b, block, 0, 16);
                var result = Process(block);
                Array.Copy(result, 0, output, 16 * b, 16);
                Blocks++;
            }
            dma.WriteToMemory(dmaPeripheral, output, true);
        }

        // One block of the selected block mode; updates the IV as the hardware does
        private byte[] Process(byte[] block)
        {
            switch(blockMode)
            {
            case ModeEcb:
                return Ecb(block);
            case ModeCbc:
                if(Decrypt)
                {
                    var plain = Xor(Ecb(block), iv);
                    Array.Copy(block, iv, 16);
                    return plain;
                }
                var cipher = Ecb(Xor(block, iv));
                Array.Copy(cipher, iv, 16);
                return cipher;
            case ModeOfb:
                var stream = Ecb(iv, true);
                Array.Copy(stream, iv, 16);
                return Xor(block, stream);
            case ModeCtr:
                var counterStream = Ecb(iv, true);
                IncrementCounter();
                return Xor(block, counterStream);
            case ModeCfb128:
                var keyStream = Ecb(iv, true);
                var outBlock = Xor(block, keyStream);
                Array.Copy(Decrypt ? block : outBlock, iv, 16);
                return outBlock;
            case ModeCfb8:
                var result = new byte[16];
                for(var i = 0; i < 16; i++)
                {
                    var ks = Ecb(iv, true)[0];
                    result[i] = (byte)(block[i] ^ ks);
                    var feedback = Decrypt ? block[i] : result[i];
                    Array.Copy(iv, 1, iv, 0, 15);
                    iv[15] = feedback;
                }
                return result;
            default:
                this.Log(LogLevel.Warning, "block mode {0} not supported", blockMode);
                return new byte[16];
            }
        }

        private void IncrementCounter()
        {
            var bytes = incSel == 0 ? 4 : 16;
            for(var i = 15; i >= 16 - bytes; i--)
            {
                if(++iv[i] != 0)
                {
                    break;
                }
            }
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(irq && intEna != 0);
        }

        private bool Decrypt => (mode & 4) != 0;

        private byte[] textOut = new byte[16];

        private uint mode, dmaEnable, blockMode, blockNum, incSel, intEna, state;

        private bool irq;

        private readonly ESP32C6_Gdma dma;

        private readonly int dmaPeripheral;

        private readonly byte[] key = new byte[32];

        private readonly byte[] textIn = new byte[16];

        private readonly byte[] iv = new byte[16];

        private const long Mode = 0x40, Trigger = 0x48, State = 0x4C, IvMem = 0x50, DmaEnable = 0x90, BlockMode = 0x94,
            BlockNum = 0x98, IncSel = 0x9C, IntClear = 0xAC, IntEna = 0xB0, Date = 0xB4, DmaExit = 0xB8;

        private const uint StateIdle = 0, StateDone = 2;

        private const uint ModeEcb = 0, ModeCbc = 1, ModeOfb = 2, ModeCtr = 3, ModeCfb8 = 4, ModeCfb128 = 5;
    }
}
