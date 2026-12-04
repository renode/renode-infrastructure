//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Threading.Tasks;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU55
{
    private void IssueDmaTransfer()
    {
        // Bit[8] selects the internal shared buffer over the AXI ports
        var sourceInternal = ((commandRegisters.Dma0SrcRegion >> 8) & 0b1) != 0;
        var destinationInternal = ((commandRegisters.Dma0DstRegion >> 8) & 0b1) != 0;
        if(sourceInternal)
        {
            // U55 only permits external DMA sources (TRM 4.4, 0x130).
            ParseError("Internal DMA source is not supported on U55");
            return;
        }
        if(destinationInternal)
        {
            IssueInternalDmaTransfer();
            return;
        }

        var length = commandRegisters.Dma0Len;
        if(length > int.MaxValue)
        {
            ParseError("External DMA length is too large");
            return;
        }
        if(length % (ulong)TransferType.DoubleWord != 0)
        {
            ParseError("External DMA length is not aligned to a double word");
            return;
        }

        // Ignore stride mode, U55 only implements 1D
        if(!TryGetBufferAddress(commandRegisters.Dma0SrcRegion & 0xFF, commandRegisters.Dma0Src, out var sourceAddress, "DMA0 source")
            || !TryGetBufferAddress(commandRegisters.Dma0DstRegion & 0xFF, commandRegisters.Dma0Dst, out var destinationAddress, "DMA0 destination"))
        {
            return;
        }

        var source = new Place(sourceAddress);
        var destination = new Place(destinationAddress);

        var request = new Request(
            source, destination, (int)length, TransferType.DoubleWord, TransferType.DoubleWord
        );

        this.Log(LogLevel.Debug, "Issuing DMA transfer: {0}", request);
        totalStreamExecutionTime += ScheduleDmaTransfer(length, () => dmaEngine.IssueCopy(request));
    }

    private void IssueInternalDmaTransfer()
    {
        // Validate the full length before narrowing it, as truncating a transfer
        // can leave a partially loaded LUT while reporting successful completion.
        var length = commandRegisters.Dma0Len;
        if(length > (ulong)sharedBuffer.Length || commandRegisters.Dma0Dst > (ulong)sharedBuffer.Length - length)
        {
            ParseError($"Internal DMA destination out of shared buffer bounds: 0x{commandRegisters.Dma0Dst:X}, length 0x{length:X}");
            return;
        }
        // U55 requires both addresses and the length to be 16-byte aligned
        // (Vela register_command_stream_util.check_dma_op).
        if(((commandRegisters.Dma0Src | commandRegisters.Dma0Dst | length) & 0xF) != 0)
        {
            ParseError($"Internal DMA transfer is not 16-byte aligned: src 0x{commandRegisters.Dma0Src:X}, dst 0x{commandRegisters.Dma0Dst:X}, length 0x{length:X}");
            return;
        }

        if(!TryGetBufferAddress(commandRegisters.Dma0SrcRegion & 0xFF, commandRegisters.Dma0Src, out var sourceAddress, "Internal DMA source", length))
        {
            return;
        }
        var destination = (int)commandRegisters.Dma0Dst;
        totalStreamExecutionTime += ScheduleDmaTransfer(length, () => BusController.ReadBytes(sourceAddress, (int)length, sharedBuffer, destination));

        this.DebugLog("Issued internal DMA transfer to 0x{0:X}, length 0x{1:X}", destination, length);
    }

    private void ExecuteCommandStream()
    {
        if(isRunning.Value)
        {
            this.Log(LogLevel.Warning, "Ignoring command submission while running");
            return;
        }
        if(commandParseError.Value || busStatus.Value)
        {
            this.Log(LogLevel.Warning, "Ignoring command submission while the NPU is in an error state");
            return;
        }

        commandStreamId++;
        queueReadOffset.Value = 0;
        isRunning.Value = true;

        // QBASE must be four-byte aligned (U55 TRM 4.2.5).
        if((QueueBaseAddress & 0x3) != 0)
        {
            ParseError("QBASE address is not aligned");
            return;
        }

        if(queueSize.Value == 0 || queueSize.Value > MaximumCommandBytes || (queueSize.Value & 0b11) != 0)
        {
            ParseError("Invalid QSIZE");
            return;
        }

        lastCommandLength = 0u;
        commandStreamBytes = BusController.ReadBytes(QueueBaseAddress, (int)queueSize.Value);
        totalStreamExecutionTime = TimeInterval.Empty;
        RunCommandStream();
    }

    private bool TryDecodeNextCommand(out Command command)
    {
        command = default;

        queueReadOffset.Value += lastCommandLength;
        if(queueReadOffset.Value == (ulong)commandStreamBytes!.Length)
        {
            return false;
        }

        var commandBits = BitConverter.ToUInt32(commandStreamBytes!.AsSpan((int)queueReadOffset.Value, 4));
        var commandEncoding = BitHelper.GetValue(commandBits, 10, 6);
        if(commandEncoding != Cmd0Encoding && commandEncoding != Cmd1Encoding)
        {
            ParseError($"Invalid command encoding: 0x{commandEncoding:X}");
            return false;
        }
        var isCmd0 = commandEncoding == Cmd0Encoding;
        var length = isCmd0 ? 4u : 8u;
        if(queueReadOffset.Value + length > (ulong)commandStreamBytes!.Length)
        {
            ParseError("Truncated CMD1 payload");
            return false;
        }
        lastCommandLength = length;

        var opcode = BitHelper.GetValue(commandBits, 0, 10);
        var parameter = (ushort)BitHelper.GetValue(commandBits, 16, 16);

        uint? payload = isCmd0 ? null : BitConverter.ToUInt32(commandStreamBytes!.AsSpan((int)queueReadOffset.Value + 4, 4));
        command = new Command(isCmd0, (CommandOpcode)opcode, parameter, payload);

        return true;
    }

    private void RunCommandStream()
    {
        while(TryDecodeNextCommand(out var command))
        {
            if(command.IsCmd0)
            {
                this.Log(LogLevel.Noisy, "U55 CMD0 at +0x{0:X}: opcode=0x{1:X}, parameter=0x{2:X}", queueReadOffset.Value, command.Opcode, command.Parameter);

                // Opcode space is split into operations, starting from 0x0 and set commands, from 0x100
                if(command.Opcode >= CommandOpcode.SetIfmPadTop)
                {
                    if(!SetRegister(command.Opcode, command.Parameter))
                    {
                        ParseError($"Unknown CMD0 SET opcode +0x{command.Opcode:X}");
                        return;
                    }
                    continue;
                }

                // Handle actual operation commands
                switch(command.Opcode)
                {
                case CommandOpcode.OpStop:
                    this.DebugLog("U55 Finished command stream with total estimated runtime: {0:F3} us", totalStreamExecutionTime.TotalMicroseconds);

                    isRunning.Value = false;
                    commandEndReached.Value = true;

                    irqRaised.Value = true;
                    irqHistoryMask.Value |= command.Parameter;
                    UpdateInterrupts();
                    return;
                case CommandOpcode.OpIrq:
                    irqRaised.Value = true;
                    irqHistoryMask.Value |= command.Parameter;
                    UpdateInterrupts();
                    continue;
                case CommandOpcode.OpDmaStart:
                    IssueDmaTransfer();
                    return;
                case CommandOpcode.OpDmaWait:
                    // The parser resumes only after the previous DMA transfer completes.
                    continue;
                case CommandOpcode.OpKernelWait:
                    // The parser resumes only after the previous kernel completes.
                    continue;
                case CommandOpcode.OpPmuMask:
                    // PMU is not implemented
                    continue;
                case CommandOpcode.OpPool:
                case CommandOpcode.OpElementwise:
                case CommandOpcode.OpConv:
                case CommandOpcode.OpDepthwise:
                    totalStreamExecutionTime += ScheduleOperation(command);
                    return;
                default:
                    ParseError($"Unknown CMD0 opcode +0x{command.Opcode:X}");
                    return;
                }
            }
            else
            {
                // cmd1 only contains set register commands
                this.Log(LogLevel.Noisy, "U55 CMD1 at 0x{0:X}: opcode=0x{1:X}, parameter=0x{2:X}, payload=0x{3:X8}",
                    queueReadOffset.Value, command.Opcode, command.Payload, command.Parameter);
                if(!SetPayloadRegister((PayloadCommandOpcode)command.Opcode, command.Payload!.Value, command.Parameter))
                {
                    ParseError($"Unknown CMD1 opcode +0x{command.Opcode:X}");
                    return;
                }
            }
        }

        if(!commandParseError.Value)
        {
            ParseError("Command stream has no NPU_OP_STOP");
        }
    }

    private TimeInterval ScheduleDmaTransfer(ulong length, Action issueTransfer)
    {
        var executionTime = EstimateDmaDuration(length);

        var scheduledStreamId = commandStreamId;
        Machine.ScheduleAction(executionTime, _ =>
        {
            if(scheduledStreamId != commandStreamId || !isRunning.Value)
            {
                this.DebugLog("DMA operation cancelled");
                return;
            }

            // Run DMA.
            issueTransfer();

            // Resume command stream.
            RunCommandStream();
        });

        return executionTime;
    }

    private TimeInterval ScheduleOperation(Command command)
    {
        var isDepthwise = command.Opcode == CommandOpcode.OpDepthwise;
        var executionTime = command.Opcode switch
        {
            CommandOpcode.OpPool => EstimatePoolDuration((PoolMode)command.Parameter),
            CommandOpcode.OpElementwise => EstimateElementwiseDuration(),
            _ => EstimateConvDuration(isDepthwise),
        };
        var job = Task.Run(() =>
        {
            FeatureMapTiles? output;
            var result = command.Opcode switch
            {
                CommandOpcode.OpPool => ExecutePool(command.Parameter, out output),
                CommandOpcode.OpElementwise => ExecuteElementwise(command.Parameter, out output),
                _ => ExecuteConv(isDepthwise, out output),
            };
            if(result == false)
            {
                return null;
            }
            return output;
        });

        var scheduledStreamId = commandStreamId;
        Machine.ScheduleAction(executionTime, _ =>
        {
            if(scheduledStreamId != commandStreamId || !isRunning.Value)
            {
                this.DebugLog("NPU operation cancelled");
                return;
            }

            bool operationSucceeded;
            try
            {
                var output = job.GetAwaiter().GetResult();
                operationSucceeded = output != null && WriteFeatureMap(output);
            }
            catch(Exception e)
            {
                ParseError($"{command.Opcode} operation failed: {e}");
                return;
            }

            if(!operationSucceeded)
            {
                ParseError($"{command.Opcode} operation failed");
                return;
            }

            // Resume command stream.
            RunCommandStream();
        });

        return executionTime;
    }

    private readonly record struct Command(bool IsCmd0, CommandOpcode Opcode, ushort Parameter, uint? Payload);

    private TimeInterval totalStreamExecutionTime;

    private uint lastCommandLength;
    private byte[]? commandStreamBytes;

    private ulong commandStreamId;
}
