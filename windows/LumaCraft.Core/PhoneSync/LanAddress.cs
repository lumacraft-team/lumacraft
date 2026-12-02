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
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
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
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                    {
                        continue;
                    }

                    if (address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue; // 自动专用地址，通常不可达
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
}
