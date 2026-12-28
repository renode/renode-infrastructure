//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.USB;
using Antmicro.Renode.Extensions.Utilities.USB;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Chain;

namespace Antmicro.Renode.Peripherals.USB;

public class USB_UART : USBHost, IUART, IExternal
{
    public USB_UART(IMachine machine)
    {
        this.machine = machine;
    }

    public void WriteChar(byte value)
    {
        // Chars have to be buffered so that eg. `Write Line To Uart` doesn't make multiple single-character packets at the exact same moment, which is something that can overwhelm Zephyr and lead to dropped inputs
        bufferedChars.Add(value);
        if(bufferedChars.Count == 1)
        {
            machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => WriteBuffered());
        }
    }

    public override void Reset()
    {
        Cancel().Block();
        base.Reset();
    }

    public override void Dispose()
    {
        Cancel().Block();
        base.Dispose();
    }

    public uint BaudRate { get; set; }

    public Bits StopBits { get; set; }

    public Parity ParityBit { get; set; }

    public byte DataBits { get; set; }

    [field: Transient]
    public event Action<byte> CharReceived;

    protected override void DeviceEnumerated(IUSBConnection conn)
    {
        cancelSetEnumeration.Add(DeviceEnumeratedInner(conn)).Invoke(_ => { });
    }

    private static byte? FindEndpoint(IDescriptor[] descriptors, EndpointDirection direction)
    {
        var epDesc = descriptors
            .Where(desc =>
            {
                if(desc is not EndpointDescriptor ep)
                {
                    return false;
                }
                return ep.Direction == direction;
            })
            .FirstOrDefault() as EndpointDescriptor?;

        return epDesc?.EndpointNumber;
    }

    private async Chain DeviceEnumeratedInner(IUSBConnection conn)
    {
        var ep0 = conn.ConnectEndpointSetup(0);
        if(ep0 == null)
        {
            this.WarningLog("Failed to access device EP0");
            return;
        }
        var (_, descs) = await ep0.ReadConfigurationDescriptor(0, maxPacketSize);
        if(descs == null)
        {
            this.WarningLog("Failed to read device descriptors");
            return;
        }

        var (controlIface, cdcDescriptors) = IDescriptor.EnumerateInterfaceDescriptors(descs)
            .Where(item => item.Item1.Class == (byte)USBClassCode.CommunicationsCDCControl)
            .FirstOrDefault();

        var (dataIface, dataDescriptors) = IDescriptor.EnumerateInterfaceDescriptors(descs)
            .Where(item => item.Item1.Class == (byte)USBClassCode.CDCData)
            .FirstOrDefault();

        if(cdcDescriptors == null || dataDescriptors == null)
        {
            this.WarningLog("Device doesn't have CDC or CDC-Data interface");
            return;
        }
        await ep0.CDCControlLineState(controlIface.Number, rts: false, dtr: true);

        await ListenOnInterface(conn, cdcDescriptors, dataDescriptors);
    }

    private void WriteBuffered()
    {
        if(writePipe == null)
        {
            return;
        }
        cancelSetEndpoints.Add(writePipe.Write(bufferedChars.ToArray(), maxPacketSize)).Invoke((_, __) => { });
        bufferedChars.Clear();
    }

    private async Chain ListenOnInterface(IUSBConnection conn, IDescriptor[] cdcIfaceDescs, IDescriptor[] dataIfaceDescs)
    {
        await cancelSetEndpoints.Cancel();
        var interruptEp = FindEndpoint(cdcIfaceDescs, EndpointDirection.In);

        interruptPipe = interruptEp != null ? conn.ConnectEndpointRead(interruptEp.Value) : null;

        if(interruptPipe == null)
        {
            this.WarningLog("CDC interface lacks interrupt endpoint");
        }
        else
        {
            cancelSetEndpoints.Add(USBInterruptLoop()).Invoke(_ => { });
        }

        var readEp = FindEndpoint(dataIfaceDescs, EndpointDirection.In);

        readPipe = readEp != null ? conn.ConnectEndpointRead(readEp.Value) : null;

        if(readPipe == null)
        {
            this.WarningLog("CDC Data interface lacks read endpoint");
        }
        else
        {
            cancelSetEndpoints.Add(USBReadLoop()).Invoke(_ => { });
        }

        var writeEp = FindEndpoint(dataIfaceDescs, EndpointDirection.Out);

        writePipe = writeEp != null ? conn.ConnectEndpointWrite(writeEp.Value) : null;

        if(writePipe == null)
        {
            this.WarningLog("CDC Data interface lacks write endpoint");
        }
        WriteBuffered();
    }

    private async Chain USBReadLoop()
    {
        while(true)
        {
            var data = await ReadPacketRetry(readPipe);
            foreach(var ch in data)
            {
                CharReceived?.Invoke(ch);
            }
        }
    }

    private async Chain USBInterruptLoop()
    {
        // We don't care about interrupts, but devices will wait indefinitely for us to read them
        while(true)
        {
            await ReadPacketRetry(interruptPipe);
        }
    }

    private async Chain<byte[]> ReadPacketRetry(IUSBPipeRead pipe)
    {
        while(true)
        {
            var (res, data) = await pipe.ReadPacket();
            if(res == RequestResult.Stall)
            {
                this.WarningLog("Pipe stalled, and stall recovery is not supported");
                await machine.LocalTimeSource.WaitFor(stallDelayInterval);
                continue;
            }
            return data;
        }
    }

    private async Chain Cancel()
    {
        // Cancel enumeration before endpoint loops because partially-cancelled enumeration might've started some endpoints
        await cancelSetEnumeration.Cancel();
        await cancelSetEndpoints.Cancel();
    }

    private IUSBPipeRead interruptPipe;
    private IUSBPipeRead readPipe;
    private IUSBPipeWrite writePipe;

    private readonly List<byte> bufferedChars = new();
    private readonly IMachine machine;

    private readonly CancelSet cancelSetEnumeration = new();
    private readonly CancelSet cancelSetEndpoints = new();

    private static readonly TimeInterval stallDelayInterval = TimeInterval.FromMilliseconds(1000);
}
