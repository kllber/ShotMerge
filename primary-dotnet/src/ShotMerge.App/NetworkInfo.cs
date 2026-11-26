using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ShotMerge.App;

/// <summary>只读当前设备的局域网 IPv4，用于连接页提示，不修改任何网络配置。</summary>
public static class NetworkInfo
{
    public static string? GetLanIPv4()
    {
        try
        {
            var candidates = new List<(int Score, string Address)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any) &&
                    !g.Address.ToString().StartsWith("0.", StringComparison.Ordinal));

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var address = unicast.Address.ToString();
                    if (address.StartsWith("127.", StringComparison.Ordinal) ||
                        address.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 有默认网关的物理网卡优先；虚拟网卡通常没有网关。
                    candidates.Add((hasGateway ? 0 : 1, address));
                }
            }

            return candidates
                .OrderBy(x => x.Score)
                .Select(x => x.Address)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
