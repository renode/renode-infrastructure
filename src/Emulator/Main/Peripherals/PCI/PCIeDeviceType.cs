//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Linq;

namespace Antmicro.Renode.Peripherals.PCI;

public enum PCIeDeviceType
{
    PCIExpressEndpoint = 0x0,
    LegacyPCIExpressEndpoint = 0x1,
    RootPortOfPCIExpressRootComplex = 0x4,
    UpstreamPortOfPCIExpressSwitch = 0x5,
    DownstreamPortOfPCIExpressSwitch = 0x6,
    PCIExpressToPCIBridge = 0x7,
    PCIToPCIExpressBridge = 0x8,
    RootComplexIntegratedEndpoint = 0x9,
    RootComplexEventCollector = 0xA,
}

public static class PCIeDeviceTypeExtensions
{
    extension(PCIeDeviceType type)
    {
        public bool IsValidEndpointType => EndpointTypes.Contains(type);
        public bool IsValidBridgeType => BridgeTypes.Contains(type);
        public bool HasDownstreamLink => DownstreamLinkTypes.Contains(type);

        public HeaderType HeaderType
        {
            get
            {
                if(BridgeTypes.Contains(type))
                {
                    return HeaderType.Bridge;
                }
                else if(EndpointTypes.Contains(type))
                {
                    return HeaderType.Endpoint;
                }
                else
                {
                    throw new ArgumentException($"The type {type} is not an Endpoint or a Bridge");
                }
            }
        }
    }

    private static readonly PCIeDeviceType[] EndpointTypes = [
        PCIeDeviceType.PCIExpressEndpoint,
        PCIeDeviceType.LegacyPCIExpressEndpoint,
        PCIeDeviceType.RootComplexIntegratedEndpoint,
        PCIeDeviceType.RootComplexEventCollector
    ];

    private static readonly PCIeDeviceType[] BridgeTypes = [
        PCIeDeviceType.RootPortOfPCIExpressRootComplex,
        PCIeDeviceType.UpstreamPortOfPCIExpressSwitch,
        PCIeDeviceType.DownstreamPortOfPCIExpressSwitch,
        PCIeDeviceType.PCIExpressToPCIBridge,
        PCIeDeviceType.PCIToPCIExpressBridge
    ];

    private static readonly PCIeDeviceType[] DownstreamLinkTypes = [
        PCIeDeviceType.RootPortOfPCIExpressRootComplex,
        PCIeDeviceType.DownstreamPortOfPCIExpressSwitch,
        PCIeDeviceType.PCIToPCIExpressBridge
    ];
}
