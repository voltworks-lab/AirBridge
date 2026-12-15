using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AirBridge.Windows.Services;

public enum PeerTransport
{
    Unknown,
    Wifi,
    UsbTether,
    Ethernet
}

/// <summary>
/// Works out which local adapter reaches a peer. A phone's Wi-Fi PHY rate says nothing
/// about throughput when the bytes travel over a USB tether instead, and USB tethering
/// caps out far lower (measured 24 MB/s here vs 44 MB/s on the same phone's hotspot).
/// </summary>
public static class PeerTransportResolver
{
    public static PeerTransport Resolve(string? peerIp)
    {
        if (!IPAddress.TryParse(peerIp, out var peer) || peer.AddressFamily != AddressFamily.InterNetwork)
        {
            return PeerTransport.Unknown;
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask is null || !SameSubnet(peer, ua.Address, ua.IPv4Mask)) continue;
                    return Classify(nic.Description + " " + nic.Name, nic.NetworkInterfaceType);
                }
            }
        }
        catch
        {
            // Enumeration is best-effort: an unknown transport only costs a label.
        }
        return PeerTransport.Unknown;
    }

    /// <summary>Adapter name/description decides USB tethering; everything else uses its type.</summary>
    public static PeerTransport Classify(string adapterText, NetworkInterfaceType type)
    {
        string text = (adapterText ?? string.Empty).ToLowerInvariant();
        if (text.Contains("rndis") || text.Contains("remote ndis") || text.Contains("usb"))
        {
            return PeerTransport.UsbTether;
        }
        return type switch
        {
            NetworkInterfaceType.Wireless80211 => PeerTransport.Wifi,
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => PeerTransport.Ethernet,
            _ => PeerTransport.Unknown
        };
    }

    public static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        byte[] ba = a.GetAddressBytes();
        byte[] bb = b.GetAddressBytes();
        byte[] bm = mask.GetAddressBytes();
        if (ba.Length != bb.Length || ba.Length != bm.Length) return false;
        for (int i = 0; i < ba.Length; i++)
        {
            if ((ba[i] & bm[i]) != (bb[i] & bm[i])) return false;
        }
        return true;
    }
}
