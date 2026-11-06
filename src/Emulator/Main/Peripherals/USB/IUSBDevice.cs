//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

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

    async Chain<byte[]> SetupRead(SetupPacket packet)
    {
        await SetupPacketWrite(packet);
        var data = await ReadAtLeast(packet.Count);
        await WritePacket(Array.Empty<byte>());
        return data;
    }

    byte[] SetupReadBlocking(SetupPacket packet, CancellationToken token = default) => SetupRead(packet).Block(token);

    async Chain SetupWrite(SetupPacket packet, byte[]? data)
    {
        await SetupPacketWrite(packet);
        if(data != null)
        {
            await WritePacket(data);
        }
        await ReadPacket();
    }

    void SetupWriteBlocking(SetupPacket packet, byte[] data, CancellationToken token = default) => SetupWrite(packet, data).Block(token);

    Chain SetupWriteEmpty(SetupPacket packet) => SetupWrite(packet, null);

    Chain SetAddress(byte address)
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

    Chain SetConfiguration(byte configuration)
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

        return SetupRead(setupPacket).Select(data =>
        {
            var offset = Packet.CalculateOffset<DeviceDescriptor>(nameof(DeviceDescriptor.MaximumPacketSize));
            if(data == null || data.Length < offset)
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

        var data = await SetupRead(setupPacket);
        if(data == null || !Packet.TryDecode<DeviceDescriptor>(data, out var desc))
        {
            return null;
        }
        return desc;
    }

    DeviceDescriptor? ReadDeviceDescriptorBlocking(CancellationToken token = default) => ReadDeviceDescriptor().Block(token);

    async Chain<(ConfigurationDescriptor?, IEnumerable<IDescriptor>?)> ReadConfigurationDescriptor(byte configuration)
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

        var dataPart = await SetupRead(setupPacket);
        if(dataPart == null || !Packet.TryDecode<ConfigurationDescriptor>(dataPart, out var config))
        {
            return (null, null);
        }
        setupPacket.Count = config.TotalLength;

        var dataFull = await SetupRead(setupPacket);

        if(dataFull == null)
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

    (ConfigurationDescriptor?, IEnumerable<IDescriptor>?) ReadConfigurationDescriptorBlocking(byte configuration, CancellationToken token = default) => ReadConfigurationDescriptor(configuration).Block(token);

    Chain EnableInterface(byte interfaceNumber, byte alternateSetting)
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

    Chain CDCControlLineState(byte interfaceNumber, bool rts, bool dtr)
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
    void WritePacketRaw(byte[] data);

    Chain WritePacket(byte[] data)
    {
        return IUSBConnection.DelayForTransmission(data.Length)
            .Select(() => WritePacketRaw(data));
    }

    void WritePacketBlocking(byte[] data, CancellationToken token = default) => WritePacket(data).Block(token);
}

public interface IUSBPipeRead
{
    bool TryReadPacketRaw(out byte[]? data);

    Chain<(bool, byte[]?)> TryReadPacket()
    {
        var result = TryReadPacketRaw(out var data);
        return IUSBConnection.DelayForTransmission(data?.Length ?? 0)
            .Select(() => (result, data));
    }

    // NOTE: If multiple reads are requested at once, earlier calls to `Read*` will take precedence over later onces

    async Chain<byte[]> ReadPacket()
    {
        var newDataEvent = new ChainManualResetEvent();
        NewPacket += newDataEvent.Set;
        try
        {
            while(true)
            {
                newDataEvent.Reset();
                var (result, data) = await TryReadPacket();
                if(result)
                {
                    return data!;
                }
                await newDataEvent.Wait();
            }
        }
        finally
        {
            NewPacket -= newDataEvent.Set;
        }
    }

    byte[] ReadPacketBlocking(CancellationToken token = default) => ReadPacket().Block(token);

    async Chain<byte[]> ReadAtLeast(int count)
    {
        var data = new List<byte>();
        while(data.Count < count)
        {
            var chunk = await ReadPacket();
            data.AddRange(chunk);
        }
        return data.ToArray();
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
