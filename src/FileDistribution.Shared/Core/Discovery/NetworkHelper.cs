using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FileDistribution.Core.Discovery;

public static class NetworkHelper
{
    /// <summary>
    /// 枚举本机各网卡所在子网的全部 IPv4 主机地址（排除本机自身），用于广播被禁时的网段单播探测。
    /// 大于 /24 的子网只扫本机所在的 /24，避免超大子网（如 10.0.0.0/8）产生海量探测包。
    /// </summary>
    public static IReadOnlyList<IPAddress> GetSubnetProbeAddresses()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    var address = unicast.Address.GetAddressBytes();
                    var prefix = unicast.PrefixLength is >= 16 and <= 32 ? unicast.PrefixLength : 24;

                    var hostBits = 32 - Math.Max(prefix, 24);
                    var count = 1 << hostBits;
                    var hostMask = (byte)(hostBits == 0 ? 0 : 0xFF >> (8 - hostBits));

                    var baseAddress = (byte[])address.Clone();
                    baseAddress[3] &= (byte)~hostMask;

                    for (var offset = 0; offset < count; offset++)
                    {
                        var candidate = (byte[])baseAddress.Clone();
                        candidate[3] |= (byte)offset;

                        var ip = new IPAddress(candidate);
                        if (ip.Equals(unicast.Address))
                        {
                            continue;
                        }

                        results.Add(ip.ToString());
                    }
                }
            }
        }
        catch
        {
            // 网卡信息不可用时跳过网段扫描。
        }

        return results.Select(s => IPAddress.Parse(s)).ToList();
    }

    /// <summary>枚举本机各网卡对应的 IPv4 广播地址，并附带全局广播与回环地址（便于本机联调）。</summary>
    public static IReadOnlyList<IPAddress> GetBroadcastAddresses()
    {
        var result = new List<IPAddress>();

        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    if (IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    var address = unicast.Address.GetAddressBytes();
                    var prefix = unicast.PrefixLength is > 0 and <= 32 ? unicast.PrefixLength : 24;
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        var bits = Math.Clamp(prefix - i * 8, 0, 8);
                        var mask = bits == 0 ? 0 : (byte)(0xFF << (8 - bits));
                        broadcast[i] = (byte)(address[i] | ~mask);
                    }

                    result.Add(new IPAddress(broadcast));
                }
            }
        }
        catch
        {
            // 网卡信息不可用时退回全局广播。
        }

        result.Add(IPAddress.Broadcast);
        result.Add(IPAddress.Loopback);

        return result
            .GroupBy(a => a.ToString())
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// 解析用户添加的"扫描主站地址"，支持每行/分号/逗号分隔的 IP 或 IP:端口。
    /// 未写端口的条目使用 <paramref name="defaultPort"/>。
    /// </summary>
    /// <summary>可直连的主站地址：主机可以是 IPv4，也可以是域名或主机名。</summary>
    public sealed record MasterAddress(string Host, int Port)
    {
        public string Text => $"{Host}:{Port}";
    }

    /// <summary>
    /// 解析主站地址列表：支持“主机”或“主机:端口”，主机可以是 IPv4 或域名。
    /// 未写端口时使用 <paramref name="defaultPort"/>。
    /// </summary>
    public static IReadOnlyList<MasterAddress> ParseMasterAddresses(string? text, int defaultPort,
        out int invalidCount)
    {
        var result = new List<MasterAddress>();
        invalidCount = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(new[] { '\r', '\n', ';', ',', ' ' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = raw;
            var port = defaultPort;
            var separator = raw.LastIndexOf(':');
            if (separator > 0 && int.TryParse(raw[(separator + 1)..], out var parsedPort))
            {
                host = raw[..separator];
                port = parsedPort;
            }

            host = host.Trim().Trim('[', ']');
            if (host.Length == 0 || port is <= 0 or > 65535)
            {
                invalidCount++;
                continue;
            }

            if (IPAddress.TryParse(host, out var address))
            {
                if (address.AddressFamily != AddressFamily.InterNetwork)
                {
                    invalidCount++;
                    continue;
                }
            }
            else if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            {
                invalidCount++;
                continue;
            }

            var item = new MasterAddress(host, port);
            if (!result.Any(existing => string.Equals(existing.Text, item.Text, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>把主站地址解析成 UDP 单播探测目标；域名按首个 IPv4 地址解析，解析失败则跳过。</summary>
    public static async Task<IReadOnlyList<IPEndPoint>> ResolveUdpEndpointsAsync(
        IEnumerable<MasterAddress> addresses, int discoveryPort)
    {
        var result = new List<IPEndPoint>();
        foreach (var address in addresses)
        {
            IPAddress? ip = null;
            if (IPAddress.TryParse(address.Host, out var parsed))
            {
                ip = parsed;
            }
            else
            {
                try
                {
                    var resolved = await Dns.GetHostAddressesAsync(address.Host).ConfigureAwait(false);
                    ip = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                }
                catch
                {
                    ip = null;
                }
            }

            if (ip is not null && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var endpoint = new IPEndPoint(ip, address.Port > 0 ? address.Port : discoveryPort);
                if (!result.Any(existing => existing.Equals(endpoint)))
                {
                    result.Add(endpoint);
                }
            }
        }

        return result;
    }

    public static IReadOnlyList<IPEndPoint> ParseEndpoints(string? text, int defaultPort, out int invalidCount)
    {
        var result = new List<IPEndPoint>();
        invalidCount = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(new[] { '\r', '\n', ';', ',', ' ' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var item = raw;
            var host = item;
            var port = defaultPort;

            var separator = item.LastIndexOf(':');
            if (separator > 0 && int.TryParse(item[(separator + 1)..], out var parsedPort))
            {
                host = item[..separator];
                port = parsedPort;
            }

            if (!IPAddress.TryParse(host.Trim('[', ']'), out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork ||
                port is <= 0 or > 65535)
            {
                invalidCount++;
                continue;
            }

            var endpoint = new IPEndPoint(address, port);
            if (!result.Any(e => e.Equals(endpoint)))
            {
                result.Add(endpoint);
            }
        }

        return result;
    }

    /// <summary>枚举本机可用 IPv4 地址，供发现应答下发真实连接地址。</summary>
    public static IReadOnlyList<string> GetLocalIPv4Addresses()
    {
        try
        {
            var ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(a => a.OperationalStatus == OperationalStatus.Up &&
                            a.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(a => a.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Where(ip => ip != "127.0.0.1")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return ips.Count == 0 ? new[] { "127.0.0.1" } : ips;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static string GetLocalIpv4List()
    {
        var ips = GetLocalIPv4Addresses();
        return ips.Count == 0 ? "未知" : string.Join(", ", ips);
    }
}
