//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core.USB;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Peripherals.USB;

public partial class DesignWare_USB_OTG
{
    private class EndpointOut : Endpoint, IUSBPipeWrite
    {
        public EndpointOut(DesignWare_USB_OTG parent, uint idx) : base(parent, (ulong)Registers.DeviceEpOutRegisters + 0x20 * idx, false, (byte)idx)
        {
            // Intentionally left empty
        }

        public bool MaskMatches(EndpointInterruptMask mask)
        {
            return (mask.TransferComplete && transferCompleteInterruptFlag.Value)
                || (mask.EndpointDisabled && endpointDisabledInterruptFlag.Value)
                || (mask.SetupPhaseDone && setupPhaseDoneInterruptFlag.Value);
        }

        public void SetInterruptsForPacket(RxPacket packet)
        {
            var oldSize = transferSizeField.Value;

            if((ulong)packet.Data.Length < MaxPacketSize)
            {
                transferSizeField.Value = 0;
            }
            else
            {
                transferSizeField.Value -= Math.Min(transferSizeField.Value, (ulong)packet.Data.Length);
            }

            parent.DebugLog("Out endpoint #{0} - reduced transfer size from {1} to {2} with {3} bytes, count {4} (setup: {5})", endpointNumber, oldSize, transferSizeField.Value, packet.Data.Length, packetCountField.Value, packet.IsSetup);

            if(transferSizeField.Value == 0)
            {
                transferCompleteInterruptFlag.Value = true;
            }
            if(packet.IsSetup)
            {
                setupPhaseDoneInterruptFlag.Value = true;
                setupPacketReceivedInterruptFlag.Value = true;
            }
        }

        public RequestResult TryWritePacketRaw(byte[] data)
        {
            var res = CheckAccess();
            if(res != RequestResult.Ack)
            {
                return res;
            }
            if(data.Length > (int)MaxPacketSize)
            {
                parent.WarningLog("Out endpoint #{0} - host didn't respect max packet size of {1}, ignoring packet of size {2}", endpointNumber, MaxPacketSize, data.Length);
                return RequestResult.Stall;
            }
            parent.DebugLog("Out endpoint #{0} - writing out packet from host - {1}", endpointNumber, data.ToLazyHexString());
            DecrementPacketCount();
            if((ulong)data.Length < MaxPacketSize)
            {
                nakStatusFlag.Value = true;
            }
            parent.rxFifoPackets.Enqueue(new RxPacket
            {
                IsSetup = false,
                Endpoint = endpointNumber,
                Data = data
            });
            parent.UpdateInterrupts();
            return RequestResult.Ack;
        }

        public void SetupPacketWrite(SetupPacket packet)
        {
            if(CheckAccess(checkNak: false) != RequestResult.Ack)
            {
                return;
            }
            parent.DebugLog("Out endpoint #{0} - writing setup packet from host - {1}", endpointNumber, packet);
            parent.rxFifoPackets.Enqueue(new RxPacket
            {
                IsSetup = true,
                Endpoint = endpointNumber,
                Data = Packet.Encode(packet)
            });
            parent.UpdateInterrupts();
        }

        public event Action SpaceAvailable;

        protected override void OnEndpointEnable() => SpaceAvailable?.Invoke();

        protected override void OnNakOff() => SpaceAvailable?.Invoke();

        protected override void OnEndpointStalled() => SpaceAvailable?.Invoke();

        private void DecrementPacketCount()
        {
            if(packetCountField.Value > 0)
            {
                packetCountField.Value -= 1;
                if(packetCountField.Value == 0)
                {
                    parent.DebugLog("Out endpoint #{0} - Packet count limit reached, NAKing", endpointNumber);
                    nakStatusFlag.Value = true;
                }
            }
        }
    }
}
