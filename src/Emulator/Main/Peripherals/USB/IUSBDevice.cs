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
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Core.USB;

#nullable enable

public interface IUSBPipeSetup : IUSBPipeRead, IUSBPipeWrite
{
    void SetupPacketWriteRaw(SetupPacket packet);

    void SetupPacketWrite(SetupPacket packet, Action cb)
    {
        IUSBConnection.DelayForTransmission(SetupPacketLength, () =>
        {
            SetupPacketWriteRaw(packet);
            cb();
        });
    }

    void SetupRead(SetupPacket packet, Action<byte[]> onRead)
    {
        SetupPacketWrite(packet, () =>
        {
            ReadAtLeast(packet.Count, data =>
            {
                WritePacket(new byte[] { }, () => onRead(data));
            });
        });
    }

    byte[] SetupReadBlocking(SetupPacket packet, CancellationToken token = default) => Misc.WaitForCallback<byte[]>(onDone => SetupRead(packet, onDone), token);

    void SetupWrite(SetupPacket packet, byte[]? data, Action onDone)
    {
        SetupPacketWrite(packet, () =>
        {
            if(data == null)
            {
                ReadPacket(_ => onDone());
                return;
            }
            WritePacket(data, () =>
            {
                ReadPacket(_ => onDone());
            });
        });
    }

    void SetupWriteBlocking(SetupPacket packet, byte[] data, CancellationToken token = default) => Misc.WaitForCallback(onDone => SetupWrite(packet, data, onDone), token);

    void SetAddress(byte address, Action onDone)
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
        SetupWrite(setup, null, onDone);
    }

    void SetConfiguration(byte configuration, Action onDone)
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
        SetupWrite(setup, null, onDone);
    }

    void ReadDeviceDescriptor(Action<DeviceDescriptor?> onRead)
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

        SetupRead(
            setupPacket,
            data =>
            {
                if(data == null || !Packet.TryDecode<DeviceDescriptor>(data, out var desc))
                {
                    onRead(null);
                    return;
                }
                onRead(desc);
            }
        );
    }

    DeviceDescriptor? ReadDeviceDescriptorBlocking(CancellationToken token = default) => Misc.WaitForCallback<DeviceDescriptor?>(onDone => ReadDeviceDescriptor(onDone), token);

    void ReadConfigurationDescriptor(byte configuration, Action<(ConfigurationDescriptor?, IEnumerable<IDescriptor>?)> onRead)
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

        SetupRead(
            setupPacket,
            dataPart =>
            {
                if(dataPart == null || !Packet.TryDecode<ConfigurationDescriptor>(dataPart, out var config))
                {
                    onRead((null, null));
                    return;
                }
                setupPacket.Count = config.TotalLength;
                SetupRead(
                    setupPacket,
                    dataFull =>
                    {
                        if(dataFull == null)
                        {
                            onRead((config, null));
                            return;
                        }
                        // FIXME: Ideally, this would be
                        // `TryEnumerateDescriptors` and we wouldn't need to
                        // `try`/`catch` here
                        try
                        {
                            // Use `ToArray` to force exceptions to happen early
                            onRead((config, IDescriptor.EnumerateDescriptors(dataFull).ToArray()));
                        }
                        catch
                        {
                            onRead((config, null));
                        }
                    }
                );
            }
        );
    }

    (ConfigurationDescriptor?, IEnumerable<IDescriptor>?) ReadConfigurationDescriptorBlocking(byte configuration, CancellationToken token = default) => Misc.WaitForCallback<(ConfigurationDescriptor?, IEnumerable<IDescriptor>?)>(onDone => ReadConfigurationDescriptor(configuration, onDone), token);

    void EnableInterface(byte interfaceNumber, byte alternateSetting, Action onDone)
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
        SetupWrite(setup, null, onDone);
    }

    void CDCControlLineState(byte interfaceNumber, bool rts, bool dtr, Action onDone)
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
        SetupWrite(setup, null, onDone);
    }

    private static readonly int SetupPacketLength = Packet.CalculateLength<SetupPacket>();
}

public interface IUSBPipeWrite
{
    void WritePacketRaw(byte[] data);

    void WritePacket(byte[] data, Action cb)
    {
        IUSBConnection.DelayForTransmission(data.Length, () =>
        {
            WritePacketRaw(data);
            cb();
        });
    }

    void WritePacketBlocking(byte[] data, CancellationToken token = default) => Misc.WaitForCallback(onDone => WritePacket(data, onDone), token);
}

public interface IUSBPipeRead
{
    bool TryReadPacketRaw(out byte[]? data);

    void TryReadPacket(Action<(bool, byte[]?)> cb)
    {
        var result = TryReadPacketRaw(out var data);
        IUSBConnection.DelayForTransmission(data?.Length ?? 0, () => cb((result, data)));
    }

    // NOTE: If multiple reads are requested at once, earlier calls to `Read*` will take precedence over later onces

    void ReadPacket(Action<byte[]> cb)
    {
        var calledBack = false;
        var packetLock = new object();

        Action? collectChunk = null;
        collectChunk = () =>
        {
            byte[]? data;
            lock(packetLock)
            {
                if(calledBack)
                {
                    return;
                }
                if(!TryReadPacketRaw(out data))
                {
                    return;
                }
                calledBack = true;
                NewPacket -= collectChunk;
            }
            IUSBConnection.DelayForTransmission(data!.Length, () => cb(data!));
        };

        lock(this)
        {
            NewPacket += collectChunk;
            // Call collectChunk to collect any data that is already ready
            collectChunk();
        }
    }

    byte[] ReadPacketBlocking(CancellationToken token = default) => Misc.WaitForCallback<byte[]>(ReadPacket, token);

    void ReadAtLeast(int minLength, Action<byte[]> cb)
    {
        var calledBack = false;
        var data = new List<byte>();
        var packetLock = new object();

        Action? collectChunk = null;
        collectChunk = () =>
        {
            lock(packetLock)
            {
                if(calledBack)
                {
                    return;
                }
                while(data.Count < minLength && TryReadPacketRaw(out var chunk))
                {
                    data.AddRange(chunk!);
                }
                if(data.Count < minLength)
                {
                    return;
                }
                calledBack = true;
                NewPacket -= collectChunk;
            }
            IUSBConnection.DelayForTransmission(data.Count, () => cb(data.ToArray()));
        };

        lock(this)
        {
            NewPacket += collectChunk;
            collectChunk();
        }
    }

    event Action NewPacket;
}

public interface IUSBConnection : IDisposable
{
    public static void DelayForTransmission(int transmissionLength, Action cb)
    {
        var timeSource = EmulationManager.Instance.CurrentEmulation.MasterTimeSource;
        var now = timeSource.ElapsedVirtualTime;
        var calculatedDelay = now + TimeInterval.FromSeconds((DataPacketOverheadBytes + transmissionLength) * SecondsPerByte);
        var calculatedTimestamp = new TimeStamp(calculatedDelay, timeSource.Domain);
        timeSource.ExecuteInSyncedState(_ => cb(), calculatedTimestamp);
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
