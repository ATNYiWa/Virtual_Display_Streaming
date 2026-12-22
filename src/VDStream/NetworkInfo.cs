using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace VDStream;

public static class NetworkInfo
{
    private static readonly string[] VirtualKeywords =
    {
        "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "vbox", "wsl", "tailscale", "zerotier",
        "tap", "tun", "wireguard", "bluetooth", "vpn", "loopback", "npcap", "clash", "mihomo", "sing-box",
    };

    public static List<UrlInfoDto> GetViewerUrls(int port, string token)
    {
        var candidates = new List<(int Score, UrlInfoDto Info)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); } catch { continue; }

                var hasGateway = false;
                try
                {
                    hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !g.Address.Equals(IPAddress.Any));
                }
                catch
                {
                    // ignore
                }

                var nameLower = (nic.Name + " " + nic.Description).ToLowerInvariant();
                // Windows Mobile Hotspot shows up as "Microsoft Wi-Fi Direct Virtual Adapter" with
                // 192.168.137.x. Phones connected to it can only reach this PC through that address,
                // so it is ranked ahead of the PC's own WiFi/LAN address.
                var isHotspotAdapter = nameLower.Contains("wi-fi direct") || nameLower.Contains("wifi direct");
                var isVirtual = !isHotspotAdapter && VirtualKeywords.Any(k => nameLower.Contains(k, StringComparison.Ordinal));

                var score = 0;
                if (hasGateway) score += 30;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 20;
                else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet || nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) score += 12;
                if (isVirtual) score -= 40;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address;
                    if (IPAddress.IsLoopback(ip)) continue;
                    var ipText = ip.ToString();
                    if (ipText.StartsWith("169.254.", StringComparison.Ordinal)) continue; // link-local / no DHCP
                    if (ipText.StartsWith("0.", StringComparison.Ordinal)) continue;

                    var isHotspot = isHotspotAdapter || ipText.StartsWith("192.168.137.", StringComparison.Ordinal);
                    string kind;
                    string label;
                    int totalScore;
                    if (isHotspot)
                    {
                        kind = "hotspot";
                        label = "电脑热点";
                        totalScore = score + 100;
                    }
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    {
                        kind = "wifi";
                        label = "WiFi";
                        totalScore = score;
                    }
                    else
                    {
                        kind = "lan";
                        label = "局域网";
                        totalScore = score;
                    }

                    candidates.Add((totalScore, new UrlInfoDto
                    {
                        Interface = nic.Name,
                        Ip = ipText,
                        Url = $"http://{ipText}:{port}/view.html?t={token}",
                        Kind = kind,
                        Label = label,
                    }));
                }
            }
        }
        catch
        {
            // Network enumeration must never take the app down.
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var result = new List<UrlInfoDto>();
        var seenIps = new HashSet<string>();
        foreach (var (_, info) in candidates)
        {
            if (!seenIps.Add(info.Ip)) continue;
            info.Primary = result.Count == 0;
            result.Add(info);
        }
        return result;
    }
}
