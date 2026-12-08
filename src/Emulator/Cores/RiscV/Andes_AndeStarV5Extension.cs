//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

using Endianess = ELFSharp.ELF.Endianess;

namespace Antmicro.Renode.Peripherals.CPU
{
    public partial class Andes_AndeStarV5Extension
    {
        public Andes_AndeStarV5Extension(IMachine machine, BaseRiscV cpu)
        {
            this.cpu = cpu;
            this.machine = machine;

            cpu.RegisterCSR((ushort)CustomCSR.MachineMiscellaneousControl, () => machineMiscellaneousControlValue, value =>
            {
                cpu.AllowUnalignedAccesses = BitHelper.IsBitSet(value, AllowUnalignedAccessesBit);
                machineMiscellaneousControlValue = value;
            }, "mmisc_ctl");

            // stub CSRs to make software happy
            cpu.RegisterCSR((ushort)CustomCSR.MachineExtendedStatus, () => 0x0, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Extended Status CSR (0x7c4) is currently not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.MachineCacheControl, () => machineCacheControlValue, value =>
            {
                // Caches are not modelled, so report coherence enable/disable as completing immediately.
                machineCacheControlValue = MaskAddress(value);
                BitHelper.ReplaceBits(ref machineCacheControlValue, value, 1,
                    destinationPosition: CacheControlCoherenceStatusBit, sourcePosition: CacheControlCoherenceEnableBit);
            }, "mcache_ctl");
            cpu.RegisterCSRStub((ushort)CustomCSR.MachineCacheControlBeginAddress, "MCCTLBEGINADDR");
            cpu.RegisterCSRStub((ushort)CustomCSR.MachineCacheControlCommand, "MCCTLCOMMAND");
            cpu.RegisterCSRStub((ushort)CustomCSR.MachineCacheControlData, "MCCTLDATA");
            cpu.RegisterCSR((ushort)CustomCSR.InstructionCacheAndMemoryConfiguration, () => InstructionMemoryConfiguration, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc0) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.DataCacheAndMemoryConfiguration, () => DataMemoryConfiguration, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc1) is not supported"); });
            // Bit 16 is checked by Zephyr driver to see if CCTL is supported
            cpu.RegisterCSR((ushort)CustomCSR.MachineMiscellaneousConfiguration, () => ReadMiscellaneousConfiguration(), value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc2) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.MachineMiscellaneousConfigurationRV32, () => ReadMiscellaneousConfiguration(upperWord: true), value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc3) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.VectorProcessorConfiguration, ReadVectorConfiguration,
                value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc7) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.ClusterCacheControlBaseAddress, () => 0x0, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfcf) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.Architecture, () => ReadArchitectureConfiguration(), value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfca) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.ArchitectureRV32, () => ReadArchitectureConfiguration(upperWord: true), value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfcb) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.CurrentStateSaveForCrashDebugging, () => 0x0, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc8) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.MstatusStateSaveForCrashDebugging, () => 0x0, value => { cpu.Log(LogLevel.Warning, "Writing to the Machine Custom read-only CSR (0xfc9) is not supported"); });
            cpu.RegisterCSR((ushort)CustomCSR.MachineHardwareStackProtectionControl, () => stackProtectionControl, value =>
            {
                stackProtectionControl = value & 0x3f; // OVF_EN, UDF_EN, SCHM, U, S, M
                if(stackProtectionControl != 0 && !stackSafeWarningLogged)
                {
                    cpu.WarningLog("StackSafe is a stub, stack protection is not implemented");
                    stackSafeWarningLogged = true;
                }
            }, "mhsp_ctl");
            cpu.RegisterCSR((ushort)CustomCSR.MachineStackPointerBound, () => stackPointerBound, value => stackPointerBound = MaskAddress(value), "msp_bound");
            cpu.RegisterCSR((ushort)CustomCSR.MachineStackPointerBase, () => stackPointerBase, value => stackPointerBase = MaskAddress(value), "msp_base");

            cpu.RegisterCSRStub((ushort)CustomCSR.UserITB, "UITB");
            cpu.RegisterCSRStub((ushort)CustomCSR.UserCODE, "UCODE");
            cpu.RegisterCSRStub((ushort)CustomCSR.UserCCTLBeginAddress, "UCCTLBEGINADDR");
            cpu.RegisterCSRStub((ushort)CustomCSR.UserCCTLCommand, "UCCTLCOMMAND");

            cpu.RegisterCSRStub((ushort)CustomCSR.PMAConfiguration0, "PMACFG0");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAConfiguration1, "PMACFG1");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAConfiguration2, "PMACFG2");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAConfiguration3, "PMACFG3");

            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress0, "PMAADDR0");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress1, "PMAADDR1");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress2, "PMAADDR2");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress3, "PMAADDR3");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress4, "PMAADDR4");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress5, "PMAADDR5");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress6, "PMAADDR6");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress7, "PMAADDR7");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress8, "PMAADDR8");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress9, "PMAADDR9");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress10, "PMAADDR10");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress11, "PMAADDR11");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress12, "PMAADDR12");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress13, "PMAADDR13");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress14, "PMAADDR14");
            cpu.RegisterCSRStub((ushort)CustomCSR.PMAAddress15, "PMAADDR15");

            Reset();
        }

        public void RegisterPerformanceInstructions()
        {
            if(performanceRegistered)
            {
                return;
            }
            performanceRegistered = true;

            // Custom0
            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiiii00ddddd0001011", opc => ReadFromMemoryToRegister(opc, AccessWidth.Byte, LoadExtractorByte), "LBGP");
            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiiii10ddddd0001011", opc => ReadFromMemoryToRegister(opc, AccessWidth.Byte, LoadExtractorByte, extendSign: false), "LBUGP");
            cpu.InstallCustomInstruction("iiiiiiisssssiiiiii11iiiii0001011", opc => WriteRegisterToMemory(opc, AccessWidth.Byte, StoreExtractorByte), "SBGP");

            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiiii01ddddd0001011", HandleADDIGP, "ADDIGP");

            // Custom1
            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiii001ddddd0101011", opc => ReadFromMemoryToRegister(opc, AccessWidth.Word, LoadExtractorWord), "LHGP");
            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiii101ddddd0101011", opc => ReadFromMemoryToRegister(opc, AccessWidth.Word, LoadExtractorWord, extendSign: false), "LHUGP");
            cpu.InstallCustomInstruction("iiiiiiisssssiiiii000iiiii0101011", opc => WriteRegisterToMemory(opc, AccessWidth.Word, StoreExtractorWord), "SHGP");
            cpu.InstallCustomInstruction("iiiiiiiiiiiiiiiii010ddddd0101011", opc => ReadFromMemoryToRegister(opc, AccessWidth.DoubleWord, LoadExtractorDoubleWord, 19), "LWGP");
            cpu.InstallCustomInstruction("iiiiiiisssssiiiii100iiiii0101011", opc => WriteRegisterToMemory(opc, AccessWidth.DoubleWord, StoreExtractorDoubleWord, 19), "SWGP");

            // Custom2
            cpu.InstallCustomInstruction(IsRV64 ? "i0iiiiicccccsssss111iiiic1011011" : "i0iiiiicccccsssss111iiii01011011", opc => BranchOnBitTest(opc, expectSet: false), "BBC");
            cpu.InstallCustomInstruction(IsRV64 ? "i1iiiiicccccsssss111iiiic1011011" : "i1iiiiicccccsssss111iiii01011011", opc => BranchOnBitTest(opc, expectSet: true), "BBS");
            cpu.InstallCustomInstruction("iciiiiicccccsssss101iiiic1011011", opc => BranchOnConstantComparison(opc, expectEqual: true), "BEQC");
            cpu.InstallCustomInstruction("iciiiiicccccsssss110iiiic1011011", opc => BranchOnConstantComparison(opc, expectEqual: false), "BNEC");
            cpu.InstallCustomInstruction(IsRV64 ? "mmmmmmllllllsssss011ddddd1011011" : "0mmmmm0lllllsssss011ddddd1011011", opc => HandleBitFieldOperation(opc, signExtend: true), "BFOS");
            cpu.InstallCustomInstruction(IsRV64 ? "mmmmmmllllllsssss010ddddd1011011" : "0mmmmm0lllllsssss010ddddd1011011", opc => HandleBitFieldOperation(opc, signExtend: false), "BFOZ");
            cpu.InstallCustomInstruction("0000101ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 1), "LEA.H");
            cpu.InstallCustomInstruction("0000110ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 2), "LEA.W");
            cpu.InstallCustomInstruction("0000111ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 3), "LEA.D");
            if(IsRV64)
            {
                cpu.InstallCustomInstruction("0001000ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 0, zeroExtend: true), "LEA.B.ZE");
                cpu.InstallCustomInstruction("0001001ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 1, zeroExtend: true), "LEA.H.ZE");
                cpu.InstallCustomInstruction("0001010ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 2, zeroExtend: true), "LEA.W.ZE");
                cpu.InstallCustomInstruction("0001011ssssssssss000ddddd1011011", opc => HandleLoadEffectiveAddress(opc, 3, zeroExtend: true), "LEA.D.ZE");
            }
            cpu.InstallCustomInstruction("0010000ssssssssss000ddddd1011011", HandleFFB, "FFB");
            cpu.InstallCustomInstruction("0010001ssssssssss000ddddd1011011", HandleFFZMISM, "FFZMISM");
            cpu.InstallCustomInstruction("0010010ssssssssss000ddddd1011011", opc => HandleMismatch(opc, findLast: false), "FFMISM");
            cpu.InstallCustomInstruction("0010011ssssssssss000ddddd1011011", opc => HandleMismatch(opc, findLast: true), "FLMISM");

            // TODO: CoDense extension (NDS.EXEC.IT/NDS.NEXEC.IT), and set mmsc_cfg (0xfc2) ECD (bit[3]).
        }

        public void Reset()
        {
            machineCacheControlValue = 0;
            stackProtectionControl = 0;
            stackPointerBound = MaskAddress(ulong.MaxValue);
            stackPointerBase = MaskAddress(ulong.MaxValue);
            stackSafeWarningLogged = false;
        }

        public ulong InstructionMemoryConfiguration { get; set; }

        public ulong DataMemoryConfiguration { get; set; }

        private static ulong LoadExtractorByte(ulong opcode)
        {
            return LoadExtractorWord(opcode) | BitHelper.GetValue(opcode, 14, 1);
        }

        private static ulong StoreExtractorByte(ulong opcode)
        {
            return StoreExtractorWord(opcode) | BitHelper.GetValue(opcode, 14, 1);
        }

        private static ulong LoadExtractorWord(ulong opcode)
        {
            return BitHelper.GetValue(opcode, 21, 10) << 1 |
                BitHelper.GetValue(opcode, 20, 1) << 11 |
                BitHelper.GetValue(opcode, 17, 3) << 12 |
                BitHelper.GetValue(opcode, 15, 2) << 15 |
                BitHelper.GetValue(opcode, 31, 1) << 17;
        }

        private static ulong StoreExtractorWord(ulong opcode)
        {
            // 18-bit imm[17:0], used by NDS.SBGP and NDS.SHGP
            return BitHelper.GetValue(opcode, 8, 4) << 1 |
                BitHelper.GetValue(opcode, 25, 6) << 5 |
                BitHelper.GetValue(opcode, 7, 1) << 11 |
                BitHelper.GetValue(opcode, 17, 3) << 12 |
                BitHelper.GetValue(opcode, 15, 2) << 15 |
                BitHelper.GetValue(opcode, 31, 1) << 17;
        }

        private static ulong StoreExtractorDoubleWord(ulong opcode)
        {
            // 19-bit imm[18:2], used by NDS.SWGP; note that imm[17] and imm[18] are encoded
            // at bit 8 and bit 31 respectively
            return BitHelper.GetValue(opcode, 9, 3) << 2 |
                BitHelper.GetValue(opcode, 25, 6) << 5 |
                BitHelper.GetValue(opcode, 7, 1) << 11 |
                BitHelper.GetValue(opcode, 17, 3) << 12 |
                BitHelper.GetValue(opcode, 15, 2) << 15 |
                BitHelper.GetValue(opcode, 8, 1) << 17 |
                BitHelper.GetValue(opcode, 31, 1) << 18;
        }

        private static ulong LoadExtractorDoubleWord(ulong opcode)
        {
            return BitHelper.GetValue(opcode, 22, 9) << 2 |
                BitHelper.GetValue(opcode, 20, 1) << 11 |
                BitHelper.GetValue(opcode, 17, 3) << 12 |
                BitHelper.GetValue(opcode, 15, 2) << 15 |
                BitHelper.GetValue(opcode, 21, 1) << 17 |
                BitHelper.GetValue(opcode, 31, 1) << 18;
        }

        private ulong ReadMiscellaneousConfiguration(bool upperWord = false)
        {
            var value = 1ul << 16 | 1ul << 5; // CCTL | HSP
            if(cpu.SupportsInstructionSet(BaseRiscV.InstructionSet.V))
            {
                value |= 1ul << 36; // VECCFG
            }
            if(BitHelper.GetValue(InstructionMemoryConfiguration | DataMemoryConfiguration, 21, 2) != 0)
            {
                value |= 1ul; // ECC (ILM_ECC or DLM_ECC)
            }
            if(bfloat16Registered)
            {
                value |= 1ul << 32; // BF16CVT
            }
            if(packedInt4Registered)
            {
                value |= 1ul << 34; // VL4
            }
            if(packedFloat16Registered)
            {
                value |= 1ul << 44; // VPFH
            }
            if(dotProductRegistered)
            {
                value |= 1ul << 43; // VDOT
            }
            if(smallIntegerRegistered)
            {
                value |= 1ul << 40; // VSIH
            }
            if(quadMacRegistered)
            {
                value |= 1ul << 52; // RVARCH
                if(!IsRV64)
                {
                    value |= 1ul << 60; // RVARCH2
                }
            }
            if(!IsRV64 && (value >> 32) != 0)
            {
                value |= 1ul << 31; // MSC_EXT
            }
            return ReadConfiguration(value, upperWord);
        }

        private ulong ReadVectorConfiguration()
        {
            if(!cpu.SupportsInstructionSet(BaseRiscV.InstructionSet.V) || !cpu.SupportsInstructionSet(BaseRiscV.InstructionSet.F))
            {
                return 0;
            }
            var width = cpu.VectorElementMaxWidth;
            var maximumFloatWidth = width >= 64 && cpu.SupportsInstructionSet(BaseRiscV.InstructionSet.D) ? 3ul
                : width >= 32 ? 2ul : width >= 16 && (cpu.SupportsExtensionSet(BaseRiscV.StandardInstructionSetExtensions.ZVFH)
                    || packedFloat16Registered
                    || smallIntegerRegistered) ? 1ul : 0;
            return maximumFloatWidth << 16;
        }

        private ulong ReadArchitectureConfiguration(bool upperWord = false)
        {
            var value = quadMacRegistered ? 1ul << 35 : 0;
            return ReadConfiguration(value, upperWord);
        }

        private ulong ReadConfiguration(ulong value, bool upperWord)
        {
            if(IsRV64)
            {
                return upperWord ? 0 : value;
            }
            return upperWord ? value >> 32 : (uint)value;
        }

        private void WriteRegister(int register, ulong value)
        {
            // Writes to x0 are discarded.
            if(register != 0)
            {
                cpu.SetRegister(register, MaskAddress(value));
            }
        }

        // TODO: GP MMU/PMP/alignment handling, RV64-specific GP instructions.
        private void ReadFromMemoryToRegister(ulong opcode, AccessWidth width, Func<ulong, ulong> extractor, int immediateBits = 18, bool extendSign = true)
        {
            var rd = BaseRiscV.GetRd(opcode);
            var imm = BitHelper.SignExtend(extractor(opcode), immediateBits);
            var memoryOffset = MaskAddress(imm + cpu.GetRegister(MemoryOperationsImpliedRegister).RawValue);

            int valueBits;
            ulong data;
            switch(width)
            {
            case AccessWidth.Byte:
                data = cpu.Bus.ReadByte(memoryOffset, cpu);
                valueBits = 8;
                break;
            case AccessWidth.Word:
                data = cpu.Bus.ReadWord(memoryOffset, cpu);
                valueBits = 16;
                break;
            case AccessWidth.DoubleWord:
                data = cpu.Bus.ReadDoubleWord(memoryOffset, cpu);
                valueBits = 32;
                break;
            default:
                cpu.Log(LogLevel.Error, "Invalid memory access type: {0}", width);
                return;
            }

            if(extendSign)
            {
                WriteRegister(rd, BitHelper.SignExtend(data, valueBits));
            }
            else
            {
                WriteRegister(rd, data);
            }
        }

        private void WriteRegisterToMemory(ulong opcode, AccessWidth width, Func<ulong, ulong> extractor, int immediateBits = 18)
        {
            var rs2 = BaseRiscV.GetRs2(opcode);
            var imm = BitHelper.SignExtend(extractor(opcode), immediateBits);
            var memoryOffset = MaskAddress(imm + cpu.GetRegister(MemoryOperationsImpliedRegister).RawValue);

            var regValue = (uint)cpu.GetRegister(rs2).RawValue;

            switch(width)
            {
            case AccessWidth.Byte:
                cpu.Bus.WriteByte(memoryOffset, (byte)regValue, cpu);
                break;
            case AccessWidth.Word:
                cpu.Bus.WriteWord(memoryOffset, (ushort)regValue, cpu);
                break;
            case AccessWidth.DoubleWord:
                cpu.Bus.WriteDoubleWord(memoryOffset, regValue, cpu);
                break;
            default:
                cpu.Log(LogLevel.Error, "Invalid memory access type: {0}", width);
                break;
            }
        }

        private void HandleADDIGP(ulong opcode)
        {
            var rd = BaseRiscV.GetRd(opcode);
            var imm = BitHelper.SignExtend(LoadExtractorByte(opcode), 18);
            var value = imm + cpu.GetRegister(MemoryOperationsImpliedRegister).RawValue;

            WriteRegister(rd, value);
        }

        private void BranchOnBitTest(ulong opcode, bool expectSet)
        {
            var rs1Value = cpu.GetRegister(BaseRiscV.GetRs1(opcode)).RawValue;
            var bitIndex = (byte)(BitHelper.GetValue(opcode, 20, 5) | (IsRV64 ? BitHelper.GetValue(opcode, 7, 1) << 5 : 0));
            if(BitHelper.IsBitSet(rs1Value, bitIndex) == expectSet)
            {
                BranchRelative(opcode);
            }
        }

        private void BranchOnConstantComparison(ulong opcode, bool expectEqual)
        {
            var constant = BitHelper.GetValue(opcode, 30, 1) << 6 |
                BitHelper.GetValue(opcode, 7, 1) << 5 |
                BitHelper.GetValue(opcode, 20, 5);
            var rs1Value = cpu.GetRegister(BaseRiscV.GetRs1(opcode)).RawValue;
            if((rs1Value == constant) == expectEqual)
            {
                BranchRelative(opcode);
            }
        }

        private void BranchRelative(ulong opcode)
        {
            // 10-bit half-word offset: imm[10] at bit 31, imm[9:5] at bits 29-25, imm[4:1] at bits 11-8
            var offset = BitHelper.GetValue(opcode, 31, 1) << 10 |
                BitHelper.GetValue(opcode, 25, 5) << 5 |
                BitHelper.GetValue(opcode, 8, 4) << 1;

            var pc = cpu.PC.RawValue;
            var target = pc + BitHelper.SignExtend(offset, 11);
            cpu.PC = MaskAddress(target);
        }

        private void HandleBitFieldOperation(ulong opcode, bool signExtend)
        {
            var rd = BaseRiscV.GetRd(opcode);
            var source = cpu.GetRegister(BaseRiscV.GetRs1(opcode)).RawValue;
            var msb = (int)BitHelper.GetValue(opcode, 26, IsRV64 ? 6 : 5);
            var lsb = (int)BitHelper.GetValue(opcode, 20, IsRV64 ? 6 : 5);

            ulong result;
            if(msb == 0)
            {
                // Zero-tailed bit-field insert.
                result = (source & 1) == 0 ? 0 : signExtend ? ulong.MaxValue << lsb : 1ul << lsb;
            }
            else if(msb < lsb)
            {
                // Bit-field insert.
                var length = lsb - msb + 1;
                var field = BitHelper.GetValue(source, 0, length);
                result = (signExtend ? BitHelper.SignExtend(field, length) : field) << msb;
            }
            else
            {
                // Bit-field extract. A full-width field needs no sign extension.
                var length = msb - lsb + 1;
                var field = BitHelper.GetValue(source, lsb, length);
                result = signExtend && length < 64 ? BitHelper.SignExtend(field, length) : field;
            }

            WriteRegister(rd, result);
        }

        private void HandleLoadEffectiveAddress(ulong opcode, int shift, bool zeroExtend = false)
        {
            var rd = BaseRiscV.GetRd(opcode);
            var rs1 = cpu.GetRegister(BaseRiscV.GetRs1(opcode)).RawValue;
            var rs2 = cpu.GetRegister(BaseRiscV.GetRs2(opcode)).RawValue;
            if(zeroExtend)
            {
                rs2 = (uint)rs2;
            }

            WriteRegister(rd, rs1 + (rs2 << shift));
        }

        private void HandleFFB(ulong opcode)
        {
            // Every byte of Rs1 is compared against the least significant byte of Rs2
            var compareByte = (byte)cpu.GetRegister(BaseRiscV.GetRs2(opcode)).RawValue;
            FindByte(opcode, (rs1Byte, _) => rs1Byte == compareByte);
        }

        private void HandleFFZMISM(ulong opcode)
        {
            FindByte(opcode, (rs1Byte, rs2Byte) => rs1Byte == 0 || rs1Byte != rs2Byte);
        }

        private void HandleMismatch(ulong opcode, bool findLast)
        {
            FindByte(opcode, (rs1Byte, rs2Byte) => rs1Byte != rs2Byte, findLast);
        }

        private void FindByte(ulong opcode, Func<byte, byte, bool> predicate, bool findLast = false)
        {
            var rd = BaseRiscV.GetRd(opcode);
            var rs1 = cpu.GetRegister(BaseRiscV.GetRs1(opcode)).RawValue;
            var rs2 = cpu.GetRegister(BaseRiscV.GetRs2(opcode)).RawValue;

            var result = 0;
            for(var i = 0; i < RegisterBytes; i++)
            {
                var position = findLast ? (RegisterBytes - 1 - i) : i;
                if(predicate(GetByte(rs1, position), GetByte(rs2, position)))
                {
                    // The position of the found byte is returned as a negative offset from the register size
                    result = position - RegisterBytes;
                    break;
                }
            }

            WriteRegister(rd, (ulong)(long)result);
        }

        private byte GetByte(ulong value, int position)
        {
            // Position counts bytes in the data order, which depends on the CPU endianness
            var bitOffset = 8 * (IsBigEndian ? (RegisterBytes - 1 - position) : position);
            return (byte)((value >> bitOffset) & 0xFF);
        }

        private ulong MaskAddress(ulong address) => IsRV64 ? address : (uint)address;

        private bool IsRV64 => cpu.Bitness == CpuBitness.Bits64;

        private int RegisterBytes => IsRV64 ? 8 : 4;

        private bool IsBigEndian => cpu.Endianness == Endianess.BigEndian;

        private ulong machineMiscellaneousControlValue;
        private ulong machineCacheControlValue;

        private ulong stackProtectionControl;
        private ulong stackPointerBound;
        private ulong stackPointerBase;
        private bool stackSafeWarningLogged;

        private bool bfloat16Registered;
        private bool packedInt4Registered;
        private bool packedFloat16Registered;
        private bool dotProductRegistered;
        private bool smallIntegerRegistered;
        private bool quadMacRegistered;

        private bool performanceRegistered;

        private readonly BaseRiscV cpu;
        private readonly IMachine machine;

        private const int AllowUnalignedAccessesBit = 6;
        private const int MemoryOperationsImpliedRegister = 3;
        private const int CacheControlCoherenceEnableBit = 19;
        private const int CacheControlCoherenceStatusBit = 20;

        private enum AccessWidth
        {
            Byte,
            Word,
            DoubleWord,
        }

        private enum CustomCSR : ulong
        {
            MachineExtendedStatus = 0x7c4,
            MachineHardwareStackProtectionControl = 0x7c6,
            MachineStackPointerBound = 0x7c7,
            MachineStackPointerBase = 0x7c8,
            MachineCacheControl = 0x7ca,
            MachineCacheControlBeginAddress = 0x7cb,
            MachineCacheControlCommand = 0x7cc,
            MachineCacheControlData = 0x7cd,
            MachineMiscellaneousControl = 0x7d0,
            InstructionCacheAndMemoryConfiguration = 0xfc0,
            DataCacheAndMemoryConfiguration = 0xfc1,
            MachineMiscellaneousConfiguration = 0xfc2,
            MachineMiscellaneousConfigurationRV32 = 0xfc3,
            VectorProcessorConfiguration = 0xfc7,
            ClusterCacheControlBaseAddress = 0xfcf,
            Architecture = 0xfca,
            ArchitectureRV32 = 0xfcb,
            CurrentStateSaveForCrashDebugging = 0xfc8,
            MstatusStateSaveForCrashDebugging = 0xfc9,
            UserITB = 0x800,
            UserCODE = 0x801,
            UserCCTLBeginAddress = 0x80b,
            UserCCTLCommand = 0x80c,

            // Andes V5 Physical Memory Attributes (PMA) CSRs
            PMAConfiguration0 = 0xbc0,
            PMAConfiguration1 = 0xbc1,
            PMAConfiguration2 = 0xbc2,
            PMAConfiguration3 = 0xbc3,
            PMAAddress0 = 0xbd0,
            PMAAddress1 = 0xbd1,
            PMAAddress2 = 0xbd2,
            PMAAddress3 = 0xbd3,
            PMAAddress4 = 0xbd4,
            PMAAddress5 = 0xbd5,
            PMAAddress6 = 0xbd6,
            PMAAddress7 = 0xbd7,
            PMAAddress8 = 0xbd8,
            PMAAddress9 = 0xbd9,
            PMAAddress10 = 0xbda,
            PMAAddress11 = 0xbdb,
            PMAAddress12 = 0xbdc,
            PMAAddress13 = 0xbdd,
            PMAAddress14 = 0xbde,
            PMAAddress15 = 0xbdf,
        }
    }
}
