//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Core.USB;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Peripherals.USB
{
    // The USB device controller of the bao1x, which works like an xHCI: the software puts
    // transfer request blocks (TRBs) on a ring per endpoint and rings a doorbell, and the
    // controller reports in an event ring. The rings and the endpoint contexts are in the
    // memory of the machine.
    //
    // The model has endpoint 0 and the four bulk or interrupt endpoints of each direction,
    // the commands that set them up, the event ring of the first interrupter, and a port
    // that a host finds connected and reset at high or full speed as soon as the controller
    // runs. A transfer to the host finishes when its doorbell rings, and one from the host
    // as soon as the host has written and a TRB waits for it. Not modelled: the PHY, whose
    // registers hold what is written to them, the link states and their power management,
    // the stall of an endpoint towards the host, the interrupt moderation, isochronous
    // endpoints, and the events of a stopped or a halted endpoint.
    public class Bao1x_UDC : BasicDoubleWordPeripheral, IKnownSize, IUSBDevice, IUSBConnection
    {
        public Bao1x_UDC(IMachine machine) : base(machine)
        {
            machineOfBus = machine;
            IRQ = new GPIO();
            control = new SetupPipe(this);
            for(var i = 0; i < PhysicalEndpoints; i++)
            {
                rings[i] = new Ring();
                toHost[i] = new ReadPipe();
                fromHost[i] = new WritePipe(this, i);
            }
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            ResetController();
            IRQ.Unset();
        }

        public IUSBConnection ConnectUSB()
        {
            return this;
        }

        public IUSBPipeSetup ConnectEndpointSetup(byte endpoint)
        {
            // A host finds no device until the software lets the controller report SETUP packets
            return endpoint == 0 && running.Value && setupEvents.Value ? control : null;
        }

        public IUSBPipeRead ConnectEndpointRead(byte endpoint)
        {
            return endpoint == 0 ? (IUSBPipeRead)control
                : endpoint < Endpoints ? toHost[2 * endpoint] : null;
        }

        public IUSBPipeWrite ConnectEndpointWrite(byte endpoint)
        {
            return endpoint == 0 ? (IUSBPipeWrite)control
                : endpoint < Endpoints ? fromHost[2 * endpoint + 1] : null;
        }

        public void Dispose()
        {
            // Intentionally left empty
        }

        public GPIO IRQ { get; }

        public byte Address { get; private set; }

        public long Size => 0x1000;

        private void DefineRegisters()
        {
            // The registers below those of the device, among them the settings of the PHY
            for(var offset = (long)Registers.PhyFirst; offset <= (long)Registers.PhyLast; offset += 4)
            {
                ((Registers)offset).Define(this)
                    .WithValueField(0, 32, name: "phy");
            }

            Registers.DeviceCapability.Define(this, 0x3F01FF01)
                .WithValueField(0, 32, FieldMode.Read, name: "devcap");

            Registers.DeviceConfiguration.Define(this, 0x85)
                .WithValueField(0, 4, out maximumSpeed, name: "max_speed")
                .WithValueField(4, 28, name: "devconfig");

            Registers.EventConfiguration.Define(this, 0x10507B)
                .WithValueField(0, 16, name: "port_events")
                .WithFlag(16, out setupEvents, name: "setup_event_enable")
                .WithValueField(17, 15, name: "endpoint_events");

            Registers.Command.Define(this)
                .WithFlag(0, out running, name: "run_stop")
                .WithFlag(1, valueProviderCallback: _ => false, writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        softReset = true;
                    }
                }, name: "soft_reset")
                .WithFlag(2, out interruptEnable, name: "interrupt_enable")
                .WithFlag(3, name: "system_error_enable")
                .WithReservedBits(4, 6)
                .WithFlag(10, name: "ewe")
                .WithFlag(11, name: "force_termination")
                .WithReservedBits(12, 20)
                .WithWriteCallback((previous, _) =>
                {
                    if(softReset)
                    {
                        RegistersCollection.Reset();
                        ResetController();
                        return;
                    }
                    if(running.Value && (previous & 1) == 0)
                    {
                        Connect();
                    }
                    UpdateInterrupt();
                });

            Registers.Status.Define(this)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => !running.Value, name: "controller_halted")
                .WithReservedBits(1, 1)
                .WithFlag(2, FieldMode.Read | FieldMode.WriteOneToClear, name: "system_error")
                .WithFlag(3, out eventInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "eint")
                .WithReservedBits(4, 8)
                .WithFlag(12, FieldMode.Read, valueProviderCallback: _ => true, name: "controller_idle")
                .WithReservedBits(13, 19);

            Registers.ContextBaseLow.Define(this)
                .WithValueField(0, 32, out contextBase, name: "dcbaplo");
            Registers.ContextBaseHigh.Define(this)
                .WithValueField(0, 32, name: "dcbaphi");

            Registers.PortStatus.Define(this)
                .WithFlag(0, out connected, FieldMode.Read, name: "ccs")
                .WithReservedBits(1, 2)
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => true, name: "pp")
                .WithFlag(4, FieldMode.Read, name: "pr")
                .WithValueField(5, 4, name: "pls")
                .WithReservedBits(9, 1)
                .WithValueField(10, 4, out speed, FieldMode.Read, name: "speed")
                .WithReservedBits(14, 2)
                .WithFlag(16, FieldMode.Write, name: "lws")
                .WithFlag(17, out connectChange, FieldMode.Read | FieldMode.WriteOneToClear, name: "csc")
                .WithReservedBits(18, 2)
                .WithFlag(20, out powerChange, FieldMode.Read | FieldMode.WriteOneToClear, name: "ppc")
                .WithFlag(21, out resetChange, FieldMode.Read | FieldMode.WriteOneToClear, name: "prc")
                .WithFlag(22, FieldMode.Read | FieldMode.WriteOneToClear, name: "plc")
                .WithFlag(23, FieldMode.Read | FieldMode.WriteOneToClear, name: "cec")
                .WithReservedBits(24, 8);

            Registers.Usb3PowerManagement.Define(this)
                .WithValueField(0, 32, name: "u3portpmsc");
            Registers.Usb2PowerManagement.Define(this)
                .WithValueField(0, 32, name: "u2portpmsc");

            Registers.Doorbell.Define(this)
                .WithValueField(0, 5, writeCallback: (_, value) => Doorbell((int)value), name: "db_target")
                .WithReservedBits(5, 27);

            Registers.EndpointEnabled.Define(this)
                .WithValueField(0, 32, valueProviderCallback: _ => enabled, writeCallback: (_, value) =>
                {
                    // A one disables its endpoint
                    enabled &= ~(uint)value;
                    runningEndpoints &= ~(uint)value;
                }, name: "ep_enabled");

            Registers.EndpointRunning.Define(this)
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => runningEndpoints, name: "ep_running");

            Registers.CommandParameter0.Define(this)
                .WithValueField(0, 32, out commandParameter, name: "cmdpara0");
            Registers.CommandParameter1.Define(this)
                .WithValueField(0, 32, name: "cmdpara1");

            Registers.CommandControl.Define(this)
                .WithFlag(0, valueProviderCallback: _ => false, name: "command_active")
                .WithFlag(1, name: "command_ioc")
                .WithReservedBits(2, 2)
                .WithValueField(4, 4, out commandType, name: "command_type")
                .WithReservedBits(8, 8)
                .WithValueField(16, 4, FieldMode.Read, valueProviderCallback: _ => 0, name: "command_status")
                .WithReservedBits(20, 12)
                .WithWriteCallback((_, value) =>
                {
                    if((value & 1) != 0)
                    {
                        RunCommand();
                    }
                });

            Registers.InterrupterManagement.Define(this)
                .WithFlag(0, out interruptPending, FieldMode.Read | FieldMode.WriteOneToClear, name: "ip")
                .WithFlag(1, out interrupterEnable, name: "ie")
                .WithReservedBits(2, 30)
                .WithWriteCallback((_, __) => UpdateInterrupt());

            Registers.InterrupterModeration.Define(this, 4000)
                .WithValueField(0, 32, name: "imod");

            Registers.EventRingSegmentTableSize.Define(this)
                .WithValueField(0, 16, name: "erstsz")
                .WithReservedBits(16, 16);

            Registers.EventRingSegmentTableBaseLow.Define(this)
                .WithValueField(0, 32, writeCallback: (_, value) =>
                {
                    // The table has one segment: its address and its size in TRBs
                    eventSegment = SystemBus.ReadDoubleWord(value & ~0x3FUL);
                    eventSegmentSize = SystemBus.ReadDoubleWord((value & ~0x3FUL) + 8);
                    eventEnqueue = 0;
                    eventCycle = true;
                }, name: "erstbalo");
            Registers.EventRingSegmentTableBaseHigh.Define(this)
                .WithValueField(0, 32, name: "erstbahi");

            Registers.EventRingDequeueLow.Define(this)
                .WithValueField(0, 3, name: "desi")
                .WithFlag(3, FieldMode.Read | FieldMode.WriteOneToClear, name: "ehb")
                .WithValueField(4, 28, name: "erdplo");
            Registers.EventRingDequeueHigh.Define(this)
                .WithValueField(0, 32, name: "erdphi");
        }

        private void ResetController()
        {
            softReset = false;
            Address = 0;
            pendingAddress = 0;
            enabled = 0;
            runningEndpoints = 0;
            eventSegment = 0;
            eventSegmentSize = 0;
            eventEnqueue = 0;
            eventCycle = true;
            setupTag = 0;
            control.Clear();
            for(var i = 0; i < PhysicalEndpoints; i++)
            {
                rings[i].Dequeue = 0;
                toHost[i].Clear();
                fromHost[i].Clear();
            }
            UpdateInterrupt();
        }

        // The host is there, has reset the port and has settled on a speed
        private void Connect()
        {
            connected.Value = true;
            speed.Value = maximumSpeed.Value == FullSpeed ? FullSpeed : HighSpeed;
            connectChange.Value = true;
            powerChange.Value = true;
            resetChange.Value = true;
            PutEvent(0, 0, 0, (uint)TrbType.PortStatusChangeEvent << 10);
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(interruptEnable.Value && interrupterEnable.Value && interruptPending.Value);
        }

        private void PutEvent(uint word0, uint word1, uint word2, uint word3)
        {
            if(eventSegment == 0 || eventSegmentSize == 0)
            {
                this.Log(LogLevel.Warning, "An event is lost, as the software has set up no event ring");
                return;
            }
            var address = (ulong)eventSegment + 16 * eventEnqueue;
            SystemBus.WriteDoubleWord(address, word0);
            SystemBus.WriteDoubleWord(address + 4, word1);
            SystemBus.WriteDoubleWord(address + 8, word2);
            SystemBus.WriteDoubleWord(address + 12, word3 | (eventCycle ? 1u : 0u));
            eventEnqueue++;
            if(eventEnqueue == eventSegmentSize)
            {
                eventEnqueue = 0;
                eventCycle = !eventCycle;
            }
            eventInterrupt.Value = true;
            interruptPending.Value = true;
            UpdateInterrupt();
        }

        private void TransferEvent(int physicalEndpoint, uint trb, uint residue, CompletionCode code)
        {
            PutEvent(trb, 0, (residue & 0x1FFFF) | ((uint)code << 24),
                ((uint)TrbType.TransferEvent << 10) | ((uint)physicalEndpoint << 16));
        }

        private void SetupEvent(SetupPacket packet)
        {
            setupTag = (setupTag + 1) & 0x3;
            var bytes = Packet.Encode(packet);
            this.Log(LogLevel.Debug, "SETUP from the host: {0}", BitConverter.ToString(bytes));
            var word0 = BitConverter.ToUInt32(bytes, 0);
            var word1 = BitConverter.ToUInt32(bytes, 4);
            PutEvent(word0, word1, 0, ((uint)TrbType.SetupEvent << 10) | (setupTag << 21));
        }

        private void RunCommand()
        {
            var parameter = (uint)commandParameter.Value;
            switch((Command)commandType.Value)
            {
            case Command.InitializeEndpoint0:
                rings[0].Dequeue = parameter & ~0xFu;
                rings[0].Cycle = (parameter & 1) != 0;
                break;
            case Command.UpdateEndpoint0:
            case Command.ResetSequenceNumber:
                break;
            case Command.SetAddress:
                pendingAddress = (byte)parameter;
                break;
            case Command.ConfigureEndpoint:
                ForEachEndpoint(parameter, endpoint =>
                {
                    LoadDequeue(endpoint);
                    enabled |= 1u << endpoint;
                    runningEndpoints |= 1u << endpoint;
                });
                break;
            case Command.SetHalt:
            case Command.StopEndpoint:
                runningEndpoints &= ~parameter;
                break;
            case Command.ClearHalt:
                runningEndpoints |= parameter & enabled;
                break;
            case Command.SetDequeuePointer:
                ForEachEndpoint(parameter, endpoint =>
                {
                    LoadDequeue(endpoint);
                    runningEndpoints |= (1u << endpoint) & enabled;
                });
                break;
            default:
                this.Log(LogLevel.Warning, "Command {0} is not modelled", commandType.Value);
                break;
            }
        }

        private void ForEachEndpoint(uint mask, Action<int> action)
        {
            for(var endpoint = 2; endpoint < PhysicalEndpoints; endpoint++)
            {
                if((mask & (1u << endpoint)) != 0)
                {
                    action(endpoint);
                }
            }
        }

        // The contexts start with the one of the first endpoint after endpoint 0
        private void LoadDequeue(int physicalEndpoint)
        {
            var context = ((ulong)contextBase.Value & ~0x3FUL) + (ulong)(16 * (physicalEndpoint - 2));
            var word2 = SystemBus.ReadDoubleWord(context + 8);
            rings[physicalEndpoint].Dequeue = word2 & ~0xFu;
            rings[physicalEndpoint].Cycle = (word2 & 1) != 0;
        }

        // The TRB that the software has put at the head of a ring, following the links
        private bool TryPeek(Ring ring, out Trb trb)
        {
            trb = default(Trb);
            for(var links = 0; ring.Dequeue != 0 && links < 2; links++)
            {
                trb.Address = ring.Dequeue;
                trb.Buffer = SystemBus.ReadDoubleWord(ring.Dequeue);
                trb.Word2 = SystemBus.ReadDoubleWord((ulong)ring.Dequeue + 8);
                trb.Word3 = SystemBus.ReadDoubleWord((ulong)ring.Dequeue + 12);
                if(((trb.Word3 & 1) != 0) != ring.Cycle)
                {
                    return false;
                }
                if(trb.Type != TrbType.Link)
                {
                    return true;
                }
                ring.Dequeue = trb.Buffer & ~0xFu;
                if((trb.Word3 & 2) != 0)
                {
                    ring.Cycle = !ring.Cycle;
                }
            }
            return false;
        }

        private void Doorbell(int physicalEndpoint)
        {
            this.Log(LogLevel.Noisy, "Doorbell {0}, running 0x{1:X}", physicalEndpoint, runningEndpoints);
            if(!running.Value)
            {
                return;
            }
            if(physicalEndpoint <= 1)
            {
                RunControl();
            }
            else if(physicalEndpoint < PhysicalEndpoints && (runningEndpoints & (1u << physicalEndpoint)) != 0)
            {
                if((physicalEndpoint & 1) == 0)
                {
                    RunToHost(physicalEndpoint);
                }
                else
                {
                    RunFromHost(physicalEndpoint);
                }
            }
        }

        // The stages of a control transfer, as far as the host has come
        private void RunControl()
        {
            var ring = rings[0];
            while(TryPeek(ring, out var trb))
            {
                var residue = 0u;
                if(trb.SetupTag != setupTag)
                {
                    // What is left of a control transfer that a new SETUP packet has ended
                    ring.Dequeue = trb.Address + 16;
                    TransferEvent(0, trb.Address, trb.Length, CompletionCode.SetupTagMismatch);
                    continue;
                }
                switch(trb.Type)
                {
                case TrbType.DataStage:
                    if(trb.Out)
                    {
                        if(!control.TryTakeFromHost(out var data))
                        {
                            return;
                        }
                        var count = Math.Min(data.Length, (int)trb.Length);
                        SystemBus.WriteBytes(data, trb.Buffer, 0, count);
                        residue = trb.Length - (uint)count;
                    }
                    else
                    {
                        control.PutToHost(SystemBus.ReadBytes(trb.Buffer, (int)trb.Length));
                    }
                    break;
                case TrbType.StatusStage:
                    if(trb.Stall)
                    {
                        this.Log(LogLevel.Debug, "The software stalls a control transfer, which the host is not told");
                    }
                    else if(trb.Out)
                    {
                        if(!control.TryTakeStatusFromHost())
                        {
                            return;
                        }
                    }
                    else
                    {
                        control.PutToHost(new byte[0]);
                    }
                    if(trb.SetAddress)
                    {
                        Address = pendingAddress;
                    }
                    break;
                default:
                    this.Log(LogLevel.Warning, "TRB of type {0} on the ring of endpoint 0", trb.Type);
                    break;
                }
                this.Log(LogLevel.Debug, "Endpoint 0: {0} {1} of {2} bytes done", trb.Type, trb.Out ? "OUT" : "IN", trb.Length);
                ring.Dequeue = trb.Address + 16;
                TransferEvent(0, trb.Address, residue,
                    trb.Stall ? CompletionCode.ProtocolStall : CompletionCode.Success);
            }
        }

        private void RunToHost(int physicalEndpoint)
        {
            var ring = rings[physicalEndpoint];
            while(TryPeek(ring, out var trb))
            {
                this.Log(LogLevel.Debug, "Endpoint {0} IN: {1} bytes to the host", physicalEndpoint / 2, trb.Length);
                toHost[physicalEndpoint].Put(SystemBus.ReadBytes(trb.Buffer, (int)trb.Length));
                ring.Dequeue = trb.Address + 16;
                TransferEvent(physicalEndpoint, trb.Address, 0, CompletionCode.Success);
            }
        }

        private void RunFromHost(int physicalEndpoint)
        {
            var ring = rings[physicalEndpoint];
            var pipe = fromHost[physicalEndpoint];
            while(pipe.HasData && TryPeek(ring, out var trb))
            {
                var data = pipe.Take((int)trb.Length, out var last);
                this.Log(LogLevel.Debug, "Endpoint {0} OUT: {1} bytes from the host", physicalEndpoint / 2, data.Length);
                SystemBus.WriteBytes(data, trb.Buffer);
                ring.Dequeue = trb.Address + 16;
                // A transfer of the host ends with the packet that does not fill its TRB
                var residue = trb.Length - (uint)data.Length;
                TransferEvent(physicalEndpoint, trb.Address, residue,
                    last && residue != 0 ? CompletionCode.ShortPacket : CompletionCode.Success);
            }
        }

        private void HostWrote(int physicalEndpoint)
        {
            if(running.Value && (runningEndpoints & (1u << physicalEndpoint)) != 0)
            {
                RunFromHost(physicalEndpoint);
            }
        }

        private IBusController SystemBus => machineOfBus.GetSystemBus(this);

        private IValueRegisterField maximumSpeed;
        private IValueRegisterField contextBase;
        private IValueRegisterField speed;
        private IValueRegisterField commandParameter;
        private IValueRegisterField commandType;
        private IFlagRegisterField setupEvents;
        private IFlagRegisterField running;
        private IFlagRegisterField interruptEnable;
        private IFlagRegisterField eventInterrupt;
        private IFlagRegisterField connected;
        private IFlagRegisterField connectChange;
        private IFlagRegisterField powerChange;
        private IFlagRegisterField resetChange;
        private IFlagRegisterField interruptPending;
        private IFlagRegisterField interrupterEnable;

        private bool softReset;
        private byte pendingAddress;
        private uint enabled;
        private uint runningEndpoints;
        private uint eventSegment;
        private uint eventSegmentSize;
        private uint eventEnqueue;
        private bool eventCycle;
        private uint setupTag;

        private readonly IMachine machineOfBus;
        private readonly SetupPipe control;
        private readonly Ring[] rings = new Ring[PhysicalEndpoints];
        private readonly ReadPipe[] toHost = new ReadPipe[PhysicalEndpoints];
        private readonly WritePipe[] fromHost = new WritePipe[PhysicalEndpoints];

        private const int Endpoints = 5;
        private const int PhysicalEndpoints = 2 * Endpoints;
        private const ulong FullSpeed = 1;
        private const ulong HighSpeed = 3;

        private class Ring
        {
            public uint Dequeue;
            public bool Cycle;
        }

        // What an endpoint has sent to the host and the host has not read yet
        private class ReadPipe : IUSBPipeRead
        {
            public void Put(byte[] data)
            {
                lock(packets)
                {
                    packets.Enqueue(data);
                }
                NewPacket?.Invoke();
            }

            public bool TryRead(out byte[] data)
            {
                lock(packets)
                {
                    return packets.TryDequeue(out data);
                }
            }

            public void Clear()
            {
                lock(packets)
                {
                    packets.Clear();
                }
            }

            public event Action NewPacket;

            private readonly Queue<byte[]> packets = new Queue<byte[]>();
        }

        // What the host has written to an endpoint and no TRB has taken yet
        private class WritePipe : IUSBPipeWrite
        {
            public WritePipe(Bao1x_UDC parent, int physicalEndpoint)
            {
                this.parent = parent;
                this.physicalEndpoint = physicalEndpoint;
            }

            public void Write(byte[] data)
            {
                lock(writes)
                {
                    writes.Enqueue(data);
                }
                parent.HostWrote(physicalEndpoint);
            }

            // The next bytes of the oldest write, and whether they are its last
            public byte[] Take(int count, out bool last)
            {
                lock(writes)
                {
                    var write = writes.Peek();
                    var length = Math.Min(count, write.Length - offset);
                    var data = new byte[length];
                    Array.Copy(write, offset, data, 0, length);
                    offset += length;
                    last = offset == write.Length;
                    if(last)
                    {
                        writes.Dequeue();
                        offset = 0;
                    }
                    return data;
                }
            }

            public void Clear()
            {
                lock(writes)
                {
                    writes.Clear();
                    offset = 0;
                }
            }

            public bool HasData
            {
                get
                {
                    lock(writes)
                    {
                        return writes.Count > 0;
                    }
                }
            }

            private int offset;

            private readonly Bao1x_UDC parent;
            private readonly int physicalEndpoint;
            private readonly Queue<byte[]> writes = new Queue<byte[]>();
        }

        // Endpoint 0 as the host sees it: SETUP packets, and the data and the status of both
        // directions
        private class SetupPipe : IUSBPipeSetup
        {
            public SetupPipe(Bao1x_UDC parent)
            {
                this.parent = parent;
            }

            public void SetupPacketWrite(SetupPacket packet)
            {
                Clear();
                parent.SetupEvent(packet);
            }

            public void Write(byte[] data)
            {
                lock(fromHost)
                {
                    if(data.Length == 0)
                    {
                        status = true;
                    }
                    else
                    {
                        fromHost.Enqueue(data);
                    }
                }
                parent.RunControl();
            }

            public bool TryRead(out byte[] data)
            {
                return toHost.TryRead(out data);
            }

            public void PutToHost(byte[] data)
            {
                toHost.Put(data);
            }

            public bool TryTakeFromHost(out byte[] data)
            {
                lock(fromHost)
                {
                    return fromHost.TryDequeue(out data);
                }
            }

            public bool TryTakeStatusFromHost()
            {
                lock(fromHost)
                {
                    var had = status;
                    status = false;
                    return had;
                }
            }

            public void Clear()
            {
                lock(fromHost)
                {
                    fromHost.Clear();
                    status = false;
                }
                toHost.Clear();
            }

            public event Action NewPacket
            {
                add => toHost.NewPacket += value;
                remove => toHost.NewPacket -= value;
            }

            private bool status;

            private readonly Bao1x_UDC parent;
            private readonly ReadPipe toHost = new ReadPipe();
            private readonly Queue<byte[]> fromHost = new Queue<byte[]>();
        }

        private struct Trb
        {
            public TrbType Type => (TrbType)((Word3 >> 10) & 0x3F);

            public uint Length => Word2 & 0x3FFFF;

            public bool Out => (Word3 & (1u << 16)) != 0;

            public bool Stall => (Word3 & (1u << 19)) != 0;

            public bool SetAddress => (Word3 & (1u << 20)) != 0;

            public uint SetupTag => (Word3 >> 17) & 0x3;

            public uint Address;
            public uint Buffer;
            public uint Word2;
            public uint Word3;
        }

        private enum TrbType
        {
            Normal = 1,
            DataStage = 3,
            StatusStage = 4,
            Link = 6,
            TransferEvent = 32,
            PortStatusChangeEvent = 34,
            SetupEvent = 40,
        }

        private enum CompletionCode
        {
            Success = 1,
            ShortPacket = 13,
            ProtocolStall = 192,
            SetupTagMismatch = 193,
        }

        private enum Command
        {
            InitializeEndpoint0 = 0,
            UpdateEndpoint0 = 1,
            SetAddress = 2,
            ConfigureEndpoint = 4,
            SetHalt = 5,
            ClearHalt = 6,
            ResetSequenceNumber = 7,
            StopEndpoint = 8,
            SetDequeuePointer = 9,
        }

        private enum Registers
        {
            PhyFirst = 0x000,
            PhyLast = 0x11C,
            DeviceCapability = 0x400,
            DeviceConfiguration = 0x410,
            EventConfiguration = 0x414,
            Command = 0x420,
            Status = 0x424,
            ContextBaseLow = 0x428,
            ContextBaseHigh = 0x42C,
            PortStatus = 0x430,
            Usb3PowerManagement = 0x434,
            Usb2PowerManagement = 0x438,
            Doorbell = 0x440,
            EndpointEnabled = 0x460,
            EndpointRunning = 0x464,
            CommandParameter0 = 0x470,
            CommandParameter1 = 0x474,
            CommandControl = 0x478,
            InterrupterManagement = 0x500,
            InterrupterModeration = 0x504,
            EventRingSegmentTableSize = 0x508,
            EventRingSegmentTableBaseLow = 0x510,
            EventRingSegmentTableBaseHigh = 0x514,
            EventRingDequeueLow = 0x518,
            EventRingDequeueHigh = 0x51C,
        }
    }
}
