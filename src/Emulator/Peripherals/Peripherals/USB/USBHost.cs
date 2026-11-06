//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.USB;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Chain;
using Antmicro.Renode.Utilities.Collections;

#nullable enable

namespace Antmicro.Renode.Peripherals.USB
{
    public class USBHost : SimpleContainerBase<IUSBDevice>
    {
        public USBHost(uint defaultDelay = 1000, uint maxSetupRetries = 3)
        {
            this.defaultDelay = defaultDelay;
            this.maxSetupRetries = maxSetupRetries;
            timeSource = EmulationManager.Instance.CurrentEmulation.MasterTimeSource; // We use time as a hack for now
            devices = new TwoWayDictionary<byte, IUSBDevice>();
            addressCounter = 2; // Zero is reserved, 1 is host, so we start from 2
        }

        public virtual void Reset()
        {
            devices.Clear();
            cancelSet.Cancel().Block();
            addressCounter = 2;
        }

        public override void Dispose()
        {
            cancelSet.Cancel().Block();
            base.Dispose();
        }

        public override void Register(IUSBDevice peripheral, NumberRegistrationPoint<int> registrationPoint)
        {
            TryInitializeConnectedDevice(peripheral);
        }

        public override void Unregister(IUSBDevice peripheral)
        {
            bool found = devices.TryGetValue(peripheral, out var address);
            if(found)
            {
                devices.Remove(peripheral);
                ChildCollection.Remove(address);
            }
        }

        protected virtual void DeviceEnumerated(IUSBConnection device)
        {
            // Intentionally left empty
        }

        protected bool TryGetDevice(byte address, out IUSBDevice device)
        {
            devices.TryGetValue(address, out device);
            return device != null;
        }

        protected async Chain EnumerateDevice(IUSBDevice device)
        {
            // Delay the first try so that the device has a chance to enable
            await Delay();
            var conn = device.ConnectUSB();
            addressCounter += 1;
            var ep0 = await WaitForSetupEndpoint(conn, 0, maxSetupRetries);
            if(ep0 == null)
            {
                return;
            }

            await ep0.SetAddress(addressCounter);
            await ep0.SetConfiguration(1);
            maxPacketSize = await ep0.ReadMaxPacketSize();
            DeviceEnumerated(conn);
        }

        protected async Chain<IUSBPipeSetup?> WaitForSetupEndpoint(IUSBConnection connection, byte endpointAddress, uint retries)
        {
            for(var tryNumber = 0; tryNumber < retries; tryNumber += 1)
            {
                var ep = connection.ConnectEndpointSetup(endpointAddress);
                if(ep != null)
                {
                    return ep;
                }
                this.DebugLog("Failed to connect to endpoint {0} as setup. Retrying ({1} attempts left)", endpointAddress, retries - tryNumber - 1);
                await Delay();
            }
            this.WarningLog("Failed to connect to endpoint {0} as setup. Maxmimum number of retries exceeded", endpointAddress);
            return null;
        }

        protected byte maxPacketSize;

        private bool TryInitializeConnectedDevice(IUSBDevice peripheral)
        {
            lock(devices)
            {
                // 0 is special address for newly detected device
                // as soon as device get's detected it should get enumerated and get different address
                if(devices.Exists(0))
                {
                    return false;
                }
                // Add to child collection. It's not yet fully connected (not in devices)
                // When the enumeration fails, or device is needed before enumeration (e.g CDC ACM UART)
                // then we can still access the device and it doesn't get lost.
                ChildCollection.Add(addressCounter, peripheral);
                // Initialize device with it's first configuration
                // Note: Delay here is necessary, as if we start to do anything before
                // the USB device gets to pullup, then we'll stall endpoints
                cancelSet.Add(EnumerateDevice(peripheral)).Invoke(_ => { });
                return true;
            }
        }

        // FIXME: Is this still needed? USB Framework emulates all delays
        private Chain Delay()
        {
            return timeSource.WaitFor(TimeInterval.FromMilliseconds(defaultDelay))
                .Select(_ => { });
        }

        private byte addressCounter;
        private readonly TimeSourceBase timeSource;
        private readonly TwoWayDictionary<byte, IUSBDevice> devices;
        private readonly uint defaultDelay;
        private readonly uint maxSetupRetries;

        private readonly CancelSet cancelSet = new();
    }
}
