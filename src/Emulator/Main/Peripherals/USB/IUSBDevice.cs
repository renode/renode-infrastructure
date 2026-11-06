//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Extensions.Utilities.USB;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Chain;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Core.USB;

#nullable enable

public interface IUSBPipeSetup : IUSBPipeRead, IUSBPipeWrite
{
    void SetupPacketWriteRaw(SetupPacket packet);

    Chain SetupPacketWrite(SetupPacket packet)
    {
        return IUSBConnection.DelayForTransmission(SetupPacketLength)
            .Select(() => SetupPacketWriteRaw(packet));
    }

    async Chain<(RequestResult, byte[]?)> SetupRead(SetupPacket packet, byte maxPacketSize)
    {
        await SetupPacketWrite(packet);
        var (readResponse, data) = await Read(packet.Count, maxPacketSize);
        if(readResponse == RequestResult.Stall)
        {
            return (RequestResult.Stall, data);
        }
        var writeResponse = await WritePacket(Array.Empty<byte>());
        return (writeResponse, data);
    }

    async Chain<(RequestResult, int)> SetupWrite(SetupPacket packet, byte[]? data, byte maxPacketSize)
    {
        await SetupPacketWrite(packet);
        var writeResult = RequestResult.Ack;
        var writeCount = 0;
        if(data != null)
        {
            (writeResult, writeCount) = await Write(data, maxPacketSize);
        }
        if(writeResult == RequestResult.Stall)
        {
            return (RequestResult.Stall, writeCount);
        }
        var (readResult, _) = await ReadPacket();
        return (readResult, writeCount);
    }

    Chain<RequestResult> SetupWriteEmpty(SetupPacket packet)
    {
        return SetupWrite(packet, null, 0).Select(response => response switch
        {
            var (result, _) => result
        });
    }

    Chain<RequestResult> SetAddress(byte address)
    {
        var setup = new SetupPacket
        {
            Recipient = PacketRecipient.Device,
            Type = PacketType.Standard,
            Direction = Direction.HostToDevice,
            Request = (byte)StandardRequest.SetAddress,
            Value = address,
            Index = 0,
            Count = 0
        };
        return SetupWriteEmpty(setup);
    }

    Chain<RequestResult> SetConfiguration(byte configuration)
    {
        var setup = new SetupPacket
        {
            Recipient = PacketRecipient.Device,
            Type = PacketType.Standard,
            Direction = Direction.HostToDevice,
            Request = (byte)StandardRequest.SetConfiguration,
            Value = configuration,
            Index = 0,
            Count = 0
        };
        return SetupWriteEmpty(setup);
    }

    Chain<byte> ReadMaxPacketSize()
    {
        var setupPacket = new SetupPacket
        {
            Recipient = PacketRecipient.Device,
            Type = PacketType.Standard,
            Direction = Direction.DeviceToHost,
            Request = (byte)StandardRequest.GetDescriptor,
            Value = ((int)DescriptorType.Device << 8),
            Index = 0,
            Count = 8,
        };

        return SetupRead(setupPacket, 8).Select(response =>
        {
            var (result, data) = response;
            var offset = Packet.CalculateOffset<DeviceDescriptor>(nameof(DeviceDescriptor.MaximumPacketSize));
            if(result is not RequestResult.Ack || data!.Length < offset)
            {
                return (byte)0;
            }
            else
            {
                return data[offset];
            }
        });
    }

    async Chain<DeviceDescriptor?> ReadDeviceDescriptor()
    {
        var setupPacket = new SetupPacket
        {
            Recipient = PacketRecipient.Device,
            Type = PacketType.Standard,
            Direction = Direction.DeviceToHost,
            Request = (byte)StandardRequest.GetDescriptor,
            Value = ((int)DescriptorType.Device << 8),
            Index = 0,
            Count = (ushort)Packet.CalculateLength<DeviceDescriptor>()
        };

        var maxPacketSize = await ReadMaxPacketSize();
        var (result, data) = await SetupRead(setupPacket, maxPacketSize);
        if(result is not RequestResult.Ack || !Packet.TryDecode<DeviceDescriptor>(data, out var desc))
        {
            return null;
        }
        return desc;
    }

    async Chain<(ConfigurationDescriptor?, IEnumerable<IDescriptor>?)> ReadConfigurationDescriptor(byte configuration, byte maxPacketSize)
    {
        var setupPacket = new SetupPacket
        {
            Recipient = PacketRecipient.Device,
            Type = PacketType.Standard,
            Direction = Direction.DeviceToHost,
            Request = (byte)StandardRequest.GetDescriptor,
            Value = (ushort)(((int)DescriptorType.Configuration << 8) | configuration),
            Index = 0,
            Count = (ushort)Packet.CalculateLength<ConfigurationDescriptor>()
        };

        var (resultPart, dataPart) = await SetupRead(setupPacket, maxPacketSize);
        if(resultPart is not RequestResult.Ack || !Packet.TryDecode<ConfigurationDescriptor>(dataPart, out var config))
        {
            return (null, null);
        }
        setupPacket.Count = config.TotalLength;

        var (fullResult, dataFull) = await SetupRead(setupPacket, maxPacketSize);

        if(fullResult is not RequestResult.Ack)
        {
            return (config, null);
        }

        // FIXME: Ideally, this would be `TryEnumerateDescriptors` and we
        // wouldn't need to `try`/`catch` here
        try
        {
            // Use `ToArray` to force exceptions to happen early
            return (config, IDescriptor.EnumerateDescriptors(dataFull).ToArray());
        }
        catch
        {
            return (config, null);
        }
    }

    Chain<RequestResult> EnableInterface(byte interfaceNumber, byte alternateSetting)
    {
        var setup = new SetupPacket
        {
            Recipient = PacketRecipient.Interface,
            Type = PacketType.Standard,
            Direction = Direction.HostToDevice,
            Request = (byte)StandardRequest.SetInterface,
            Value = alternateSetting,
            Index = interfaceNumber,
            Count = 0
        };
        return SetupWriteEmpty(setup);
    }

    Chain<RequestResult> CDCControlLineState(byte interfaceNumber, bool rts, bool dtr)
    {
        var setup = new SetupPacket
        {
            Recipient = PacketRecipient.Interface,
            Type = PacketType.Class,
            Direction = Direction.HostToDevice,
            Request = 0x22, // SET_CONTROL_LINE_STATE
            Value = (ushort)((rts ? 2 : 0) | (dtr ? 1 : 0)),
            Index = interfaceNumber,
            Count = 0
        };
        return SetupWriteEmpty(setup);
    }

    private static readonly int SetupPacketLength = Packet.CalculateLength<SetupPacket>();
}

public interface IUSBPipeWrite
{
    RequestResult TryWritePacketRaw(byte[] data);

    Chain<RequestResult> TryWritePacket(byte[] data)
    {
        return IUSBConnection.DelayForTransmission(data.Length)
            .Select(() => TryWritePacketRaw(data));
    }

    async Chain<RequestResult> WritePacket(byte[] data)
    {
        var spaceAvailableEvent = new ChainManualResetEvent();
        SpaceAvailable += spaceAvailableEvent.Set;
        try
        {
            while(true)
            {
                spaceAvailableEvent.Reset();
                var result = await TryWritePacket(data);
                if(result != RequestResult.Nak)
                {
                    return result;
                }
                await spaceAvailableEvent.Wait();
            }
        }
        finally
        {
            SpaceAvailable -= spaceAvailableEvent.Set;
        }
    }

    async Chain<(RequestResult, int)> Write(byte[] data, byte maxPacketSize)
    {
        var count = 0;
        foreach(var chunk in data.Chunk(maxPacketSize))
        {
            var result = await WritePacket(chunk);
            if(result == RequestResult.Stall)
            {
                return (RequestResult.Stall, count);
            }
            count += chunk.Length;
        }
        return (RequestResult.Ack, count);
    }

    event Action SpaceAvailable;
}

public interface IUSBPipeRead
{
    RequestResult TryReadPacketRaw(out byte[]? data);

    Chain<(RequestResult, byte[]?)> TryReadPacket()
    {
        var result = TryReadPacketRaw(out var data);
        return IUSBConnection.DelayForTransmission(data?.Length ?? 0)
            .Select(() => (result, data));
    }

    // NOTE: If multiple reads are requested at once, earlier calls to `Read*` will take precedence over later onces

    async Chain<(RequestResult, byte[]?)> ReadPacket()
    {
        var newDataEvent = new ChainManualResetEvent();
        NewPacket += newDataEvent.Set;
        try
        {
            while(true)
            {
                newDataEvent.Reset();
                var (result, data) = await TryReadPacket();
                if(result != RequestResult.Nak)
                {
                    return (result, data);
                }
                await newDataEvent.Wait();
            }
        }
        finally
        {
            NewPacket -= newDataEvent.Set;
        }
    }

    async Chain<(RequestResult, byte[])> Read(int count, byte maxPacketSize)
    {
        var data = new List<byte>();
        while(data.Count < count)
        {
            var (result, chunk) = await ReadPacket();
            if(chunk != null)
            {
                data.AddRange(chunk);
            }
            if(result == RequestResult.Stall)
            {
                return (RequestResult.Stall, data.ToArray());
            }
            if(chunk?.Length < maxPacketSize)
            {
                return (RequestResult.Nak, data.ToArray());
            }
        }
        return (RequestResult.Ack, data.ToArray());
    }

    event Action NewPacket;
}

public interface IUSBConnection : IDisposable
{
    public static Chain DelayForTransmission(int transmissionLength)
    {
        return EmulationManager.Instance.CurrentEmulation.MasterTimeSource.WaitFor(
            TimeInterval.FromSeconds((DataPacketOverheadBytes + transmissionLength) * SecondsPerByte)
        ).Select(_ => { });
    }

    public static double SecondsPerByte => 1.0 / 1_500_000; // 1.5MB/s for USB FS

    public static uint DataPacketOverheadBytes = 4; // One for Token, one for Data, two for CRC16

    IUSBPipeSetup? ConnectEndpointSetup(byte endpoint);

    IUSBPipeRead? ConnectEndpointRead(byte endpoint);

    IUSBPipeWrite? ConnectEndpointWrite(byte endpoint);
}

public interface IUSBDevice : IPeripheral
{
    IUSBConnection ConnectUSB();

    // USB addresses are dynamically allocated, so this can't be specified using registration poins
    byte Address { get; }
}

public enum RequestResult
{
    Ack,
    Nak,
    Stall
}
