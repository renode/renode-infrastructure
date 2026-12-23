//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 general purpose SPI controller (GP-SPI2), master mode, with the CPU buffer or GDMA.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/spi_reg.h, spi_struct.h
//     CMD 0x00 (CONF_BITLEN 17:0, UPDATE 23, USR 24), ADDR 0x04, CTRL 0x08, CLOCK 0x0C,
//     USER 0x10 (DOUTDIN 0, CS_HOLD 6, CS_SETUP 7, USR_MISO_HIGHPART 24, USR_MOSI_HIGHPART 25, USR_DUMMY_IDLE 26,
//     USR_MOSI 27, USR_MISO 28, USR_DUMMY 29, USR_ADDR 30, USR_COMMAND 31),
//     USER1 0x14 (USR_DUMMY_CYCLELEN 7:0, USR_ADDR_BITLEN 31:27), USER2 0x18 (USR_COMMAND_VALUE 15:0,
//     USR_COMMAND_BITLEN 31:28), MS_DLEN 0x1C (MS_DATA_BITLEN 17:0), MISC 0x20 (CS0_DIS..CS5_DIS 5:0,
//     CS_KEEP_ACTIVE 30), DMA_CONF 0x30 (DMA_RX_ENA 27, DMA_TX_ENA 28), DMA_INT_ENA 0x34, DMA_INT_CLR 0x38,
//     DMA_INT_RAW 0x3C, DMA_INT_ST 0x40, DMA_INT_SET 0x44 (TRANS_DONE 12), W0..W15 0x98..0xD4, SLAVE 0xE0, DATE 0xF0
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/spi_ll.h: the command goes out low byte first, each byte
//     MSB first (spi_ll_set_command); the address is left-aligned in ADDR, MSB first (spi_ll_set_address);
//     W0..W15 hold the data little-endian, byte 0 first (spi_ll_write_buffer)
//
// USR runs one transaction at once: command, address, dummy (dummy cycles / 8 bytes of 0xFF), then data.
// DOUTDIN (full duplex): MOSI and MISO bytes move together. Half duplex: MOSI phase, then MISO phase (0x00 sent).
// Data comes from / goes to W0..W15 (W8.. with the HIGHPART bits) or GDMA (peripheral 0) when DMA_TX/RX_ENA is set.
// The selected slave is the first CS with CSn_DIS = 0; "dev: SPI.X @ spi2 0" registers a slave on CS0.
// Slave mode, dual/quad/octal lines and clock timing are not modeled. IRQ source 72 (ETS_GSPI2_INTR_SOURCE).
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.SPI;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Spi : IDoubleWordPeripheral, IKnownSize, IRegisterablePeripheral<ISPIPeripheral, NumberRegistrationPoint<int>>
    {
        public ESP32C6_Spi(IMachine machine, ESP32C6_Gdma dma = null, int dmaPeripheral = 0)
        {
            this.machine = machine;
            this.dma = dma;
            this.dmaPeripheral = dmaPeripheral;
            IRQ = new GPIO();
            Reset();
        }

        public void Register(ISPIPeripheral slave, NumberRegistrationPoint<int> registrationPoint)
        {
            if(slaves.ContainsKey(registrationPoint.Address))
            {
                throw new ArgumentException($"CS{registrationPoint.Address} already in use");
            }
            slaves[registrationPoint.Address] = slave;
            machine.RegisterAsAChildOf(this, slave, registrationPoint);
        }

        public void Unregister(ISPIPeripheral slave)
        {
            foreach(var cs in slaves.Where(x => x.Value == slave).Select(x => x.Key).ToList())
            {
                slaves.Remove(cs);
            }
            machine.UnregisterAsAChildOf(this, slave);
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= W0 && offset < W0 + 4 * BufferWords)
            {
                return buffer[(offset - W0) / 4];
            }
            switch(offset)
            {
            case DmaIntRaw: return intRaw;
            case DmaIntSt: return intRaw & intEna;
            case DmaIntEna: return intEna;
            case Cmd: return Get(Cmd) & ~(Usr | Update);     // both complete at once
            case Date: return 0x2207202;
            default: return Get(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset >= W0 && offset < W0 + 4 * BufferWords)
            {
                buffer[(offset - W0) / 4] = value;
                return;
            }
            switch(offset)
            {
            case DmaIntEna:
                intEna = value;
                break;
            case DmaIntClr:
                intRaw &= ~value;
                break;
            case DmaIntSet:
                intRaw |= value;
                break;
            case DmaIntRaw:
                break;
            default:
                registers[offset] = value;
                if(offset == Cmd && (value & Usr) != 0)
                {
                    RunTransaction();
                }
                break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            registers.Clear();
            Array.Clear(buffer, 0, buffer.Length);
            intRaw = 0;
            intEna = 0;
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        /// <summary>Transactions run since the start.</summary>
        public int Transactions { get; private set; }

        private static byte Exchange(ISPIPeripheral slave, byte b)
        {
            return slave != null ? slave.Transmit(b) : (byte)0xFF;
        }

        private void RunTransaction()
        {
            var user = Get(User);
            var user1 = Get(User1);
            var user2 = Get(User2);
            var misc = Get(Misc);
            var dmaConf = Get(DmaConf);
            var slave = SelectedSlave(misc);
            Transactions++;

            var dataBytes = (int)(((Get(MsDlen) & 0x3FFFF) + 1 + 7) / 8);
            var fullDuplex = (user & DoutDin) != 0;
            var mosi = (user & UsrMosi) != 0;
            var miso = (user & UsrMiso) != 0;

            if((user & UsrCommand) != 0)
            {
                var bits = (int)((user2 >> 28) + 1);
                var value = user2 & 0xFFFF;
                for(var i = 0; i < (bits + 7) / 8; i++)
                {
                    Exchange(slave, (byte)(value >> (8 * i)));
                }
            }
            if((user & UsrAddress) != 0)
            {
                var bits = (int)((user1 >> 27) + 1);
                var address = Get(Addr);
                for(var i = 0; i < (bits + 7) / 8; i++)
                {
                    Exchange(slave, (byte)(address >> (24 - 8 * i)));
                }
            }
            if((user & UsrDummy) != 0)
            {
                var cycles = (int)((user1 & 0xFF) + 1);
                for(var i = 0; i < cycles / 8; i++)
                {
                    Exchange(slave, 0xFF);
                }
            }

            byte[] tx = null;
            if(mosi)
            {
                if((dmaConf & DmaTxEnable) != 0 && dma != null)
                {
                    tx = dma.ReadFromMemory(dmaPeripheral, dataBytes, out var _);
                    if(tx.Length < dataBytes)
                    {
                        Array.Resize(ref tx, dataBytes);
                    }
                }
                else
                {
                    tx = ReadBuffer((user & MosiHighPart) != 0 ? HighPart : 0, dataBytes);
                }
            }
            var rx = new byte[dataBytes];
            if(fullDuplex && (mosi || miso))
            {
                for(var i = 0; i < dataBytes; i++)
                {
                    rx[i] = Exchange(slave, tx != null ? tx[i] : (byte)0);
                }
            }
            else
            {
                if(mosi)
                {
                    foreach(var b in tx)
                    {
                        Exchange(slave, b);
                    }
                }
                if(miso)
                {
                    for(var i = 0; i < dataBytes; i++)
                    {
                        rx[i] = Exchange(slave, 0);
                    }
                }
            }
            if(miso)
            {
                if((dmaConf & DmaRxEnable) != 0 && dma != null)
                {
                    dma.WriteToMemory(dmaPeripheral, rx, true);
                }
                else
                {
                    WriteBuffer((user & MisoHighPart) != 0 ? HighPart : 0, rx);
                }
            }
            if(slave != null && (misc & CsKeepActive) == 0)
            {
                slave.FinishTransmission();
            }
            intRaw |= TransDone;
            this.Log(LogLevel.Debug, "transaction: {0} data bytes, {1}", dataBytes, fullDuplex ? "full duplex" : "half duplex");
        }

        private ISPIPeripheral SelectedSlave(uint misc)
        {
            for(var cs = 0; cs < 6; cs++)
            {
                if((misc & (1u << cs)) == 0)
                {
                    if(slaves.TryGetValue(cs, out var slave))
                    {
                        return slave;
                    }
                    this.Log(LogLevel.Debug, "no slave on CS{0}", cs);
                    return null;
                }
            }
            return null;
        }

        private byte[] ReadBuffer(int startWord, int count)
        {
            var data = new byte[count];
            for(var i = 0; i < count; i++)
            {
                var word = startWord + i / 4;
                data[i] = word < BufferWords ? (byte)(buffer[word] >> (8 * (i % 4))) : (byte)0;
            }
            return data;
        }

        private void WriteBuffer(int startWord, byte[] data)
        {
            for(var i = 0; i < data.Length; i++)
            {
                var word = startWord + i / 4;
                if(word >= BufferWords)
                {
                    break;
                }
                var shift = 8 * (i % 4);
                buffer[word] = (buffer[word] & ~(0xFFu << shift)) | ((uint)data[i] << shift);
            }
        }

        private uint Get(long offset) => registers.TryGetValue(offset, out var v) ? v : 0;

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private uint intRaw;

        private uint intEna;

        private readonly IMachine machine;

        private readonly ESP32C6_Gdma dma;

        private readonly int dmaPeripheral;

        private readonly Dictionary<int, ISPIPeripheral> slaves = new Dictionary<int, ISPIPeripheral>();

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private readonly uint[] buffer = new uint[BufferWords];

        private const int BufferWords = 16, HighPart = 8;

        private const long Cmd = 0x00, Addr = 0x04, User = 0x10, User1 = 0x14, User2 = 0x18, MsDlen = 0x1C, Misc = 0x20,
            DmaConf = 0x30, DmaIntEna = 0x34, DmaIntClr = 0x38, DmaIntRaw = 0x3C, DmaIntSt = 0x40, DmaIntSet = 0x44,
            W0 = 0x98, Date = 0xF0;

        private const uint Update = 1u << 23, Usr = 1u << 24;

        private const uint DoutDin = 1u << 0, MisoHighPart = 1u << 24, MosiHighPart = 1u << 25, UsrMosi = 1u << 27,
            UsrMiso = 1u << 28, UsrDummy = 1u << 29, UsrAddress = 1u << 30, UsrCommand = 1u << 31;

        private const uint CsKeepActive = 1u << 30;

        private const uint DmaRxEnable = 1u << 27, DmaTxEnable = 1u << 28;

        private const uint TransDone = 1u << 12;
    }
}
