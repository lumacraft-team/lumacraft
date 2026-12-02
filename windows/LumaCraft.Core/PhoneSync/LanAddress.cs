using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 局域网 IPv4 探测：优先返回有网关的物理网卡地址（典型 Wi-Fi/以太网），
/// 其次任意非回环 IPv4；都不可用时返回 127.0.0.1。不抛异常。
/// </summary>
public static class LanAddress
{
    public static IPAddress GetLocalIPv4()
    {
        try
        {
            var candidates = new List<(IPAddress Address, int Score)>();

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsCandidateInterface(nic))
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                bool hasGateway = properties.GatewayAddresses.Any(static gateway =>
                    gateway.Address is not null &&
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !gateway.Address.Equals(IPAddress.Any));

                foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork ||
                        !IsUsableIPv4(address))
                    {
                        continue;
                    }

                    int score = hasGateway ? 2 : 1;
                    candidates.Add((address, score));
                }
            }

            if (candidates.Count == 0)
            {
                return IPAddress.Loopback;
            }

            return candidates
                .OrderByDescending(static candidate => candidate.Score)
                .Select(static candidate => candidate.Address)
                .First();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
                                       or SocketException)
        {
            return IPAddress.Loopback;
        }
    }

    /// <summary>
    /// 是否适合作为局域网/P2P 候选网卡：排除回环、隧道（Clash/Meta TUN、WireGuard 等）
    /// 以及常见虚拟机/容器虚拟网卡。VPN 软件可继续运行，只是不把其虚拟地址广播给手机。
    /// </summary>
    public static bool IsCandidateInterface(NetworkInterface nic)
    {
        if (nic.OperationalStatus != OperationalStatus.Up ||
            nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        {
            return false;
        }

        string text = (nic.Name + " " + nic.Description).ToLowerInvariant();
        string[] virtualMarkers =
        [
            "tap", "tun", "vpn", "clash", "meta tunnel", "tailscale", "zerotier",
            "wireguard", "vmware", "virtualbox", "hyper-v", "docker", "wsl"
        ];
        foreach (string marker in virtualMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 可作为局域网候选的 IPv4：
    /// 排除回环、0.0.0.0/8、APIPA 169.254/16、组播/广播，以及 Clash/Meta 等代理
    /// 常用的 fake-IP 段 198.18.0.0/15（该地址手机不可达）。
    /// </summary>
    public static bool IsUsableIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        if (bytes[0] == 0 || bytes[0] >= 224)
        {
            return false;
        }

        if (bytes[0] == 169 && bytes[1] == 254)
        {
            return false;
        }

        // 198.18.0.0/15：RFC 2544 基准测试段，被 Clash/Meta 等 TUN 用作 fake-ip。
        if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
        {
            return false;
        }

        return true;
    }
}
