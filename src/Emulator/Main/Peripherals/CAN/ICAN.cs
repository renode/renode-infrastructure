//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Peripherals.Network;

namespace Antmicro.Renode.Peripherals.CAN
{
    public interface ICAN : INetworkInterface
    {
        /// <summary>
        /// The hub checks this at attachment to decide whether to use the peripheral's
        /// machine for delivery. Otherwise it uses the master time source while running
        /// and delivers immediately while paused.
        /// </summary>
        bool UsesMachineTime => this is IPeripheral;

        event Action<CANMessageFrame> FrameSent;

        void OnFrameReceived(CANMessageFrame message);
    }
}
