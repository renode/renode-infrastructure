//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Network;
using Antmicro.Renode.Peripherals.Network;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

using PacketDotNet;

namespace Antmicro.Renode.Tools.Network;

public static class ArpResponderExtensions
{
    public static void CreateArpResponder(this Emulation emulation, string name)
    {
        emulation.ExternalsManager.AddExternal(new ArpResponder(), name);
    }
}

public class ArpResponder : IExternal, IMACInterface
{
    public ArpResponder()
    {
        MAC = EmulationManager.Instance.CurrentEmulation.MACRepository.GenerateUniqueMAC();
    }

    public void ReceiveFrame(EthernetFrame frame)
    {
        var ethernetPacket = frame.UnderlyingPacket;
        if(frame.UnderlyingPacket.Type != EthernetPacketType.Arp)
        {
            return;
        }

        var arpPacket = (ARPPacket)ethernetPacket.PayloadPacket;
        if(arpPacket.Operation != ARPOperation.Request)
        {
            return;
        }

        var requestedIp = arpPacket.TargetProtocolAddress;
        if(!arpCache.TryGetValue(arpPacket.TargetProtocolAddress, out var cacheEntry))
        {
            return;
        }

        if(cacheEntry.IsExpired)
        {
            RemoveArpEntry(requestedIp);
            return;
        }

        var arpResponse = new ARPPacket(
            ARPOperation.Response,
            arpPacket.SenderHardwareAddress,
            arpPacket.SenderProtocolAddress,
            (PhysicalAddress)cacheEntry.MAC,
            arpPacket.TargetProtocolAddress
        );
        var ethernetResponse = new EthernetPacket((PhysicalAddress)MAC, arpResponse.TargetHardwareAddress, EthernetPacketType.Arp)
        {
            PayloadPacket = arpResponse
        };
        if(!Misc.TryCreateFrameOrLogWarning(this, ethernetResponse.Bytes, out var responseFrame, true))
        {
            return;
        }
        FrameReady.Invoke(responseFrame);
    }

    public void RemoveArpEntry(string ipAsString) => RemoveArpEntry(StrictParseIPv4(ipAsString));

    public void RemoveArpEntry(IPAddress ip)
    {
        lock(cacheLock)
        {
            arpCache.Remove(ip);
        }
    }

    public void AddArpEntry(string ipAsString, string macAsString, string ttlAsString)
    {
        var ip = StrictParseIPv4(ipAsString);
        var mac = StrictParseMAC(macAsString);
        if(!TimeInterval.TryParse(ttlAsString, out var ttl))
        {
            throw new RecoverableException("Parsing of TTL failed");
        }
        AddArpEntry(ip, mac, ttl);
    }

    public void AddArpEntry(IPAddress ip, MACAddress mac, TimeInterval ttl) => AddArpEntry(ip, new ArpResponderEntry(mac, ttl));

    public void AddStaticArpEntry(string ipAsString, string macAsString) => AddStaticArpEntry(StrictParseIPv4(ipAsString), StrictParseMAC(macAsString));

    public void AddStaticArpEntry(IPAddress ip, MACAddress mac) => AddArpEntry(ip, new ArpResponderEntry(mac, TimeInterval.FromSeconds(0)) { IsStatic = true });

    public MACAddress MAC { get; set; }

    public event Action<EthernetFrame> FrameReady;

    private static TimeStamp GetVirtualTime()
    {
        return TimeDomainsManager.Instance.GetEffectiveVirtualTimeStamp();
    }

    private static IPAddress StrictParseIPv4(string ipAsString)
    {
        IPAddress ip;
        try
        {
            ip = IPAddress.Parse(ipAsString);
        }
        catch(FormatException fe)
        {
            throw new RecoverableException(fe);
        }
        if(ip.ToString() != ipAsString)
        {
            throw new RecoverableException("Provided IP address is not in dotted-quad notation");
        }
        return ip;
    }

    private static MACAddress StrictParseMAC(string macAsString)
    {
        // Our implementation of MACAddress.(Try)Parse is already strict - requiring 6 two-digit hex numbers separated by colons
        if(!MACAddress.TryParse(macAsString, out var mac))
        {
            throw new RecoverableException("Parsing of MAC address failed");
        }
        return mac;
    }

    private void AddArpEntry(IPAddress ip, ArpResponderEntry entry)
    {
        if(ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new RecoverableException("Provided IP address is not IPv4");
        }
        if(!entry.MAC.IsUnicast)
        {
            throw new RecoverableException("Provided MAC address is not a unicast address");
        }

        this.InfoLog("Adding ARP entry: {0} -> {1}", ip, entry.MAC);
        lock(cacheLock)
        {
            arpCache[ip] = entry;
        }
    }

    private readonly Lock cacheLock = new();

    private readonly Dictionary<IPAddress, ArpResponderEntry> arpCache = [];

    private class ArpResponderEntry(MACAddress mac, TimeInterval ttl)
    {
        public bool IsExpired
        {
            get
            {
                var cur = GetVirtualTime();
                if(cur.Domain != this.ExpiresAt.Domain)
                {
                    return false;
                }
                if(cur.TimeElapsed < this.ExpiresAt.TimeElapsed)
                {
                    return false;
                }
                return true;
            }
        }

        public bool IsStatic { get; init; } = false;

        public MACAddress MAC { get; } = mac;

        private TimeStamp ExpiresAt { get; set; } = GetVirtualTime() + ttl;
    }
}
