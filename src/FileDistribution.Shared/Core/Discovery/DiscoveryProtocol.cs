using System.Text.Json;

namespace FileDistribution.Core.Discovery;

public static class DiscoveryProtocol
{
    public const string Request = "FILEDIST_DISCOVER_V1";
    public const string MasterKind = "filedist-master";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}

/// <summary>主站对 UDP 探测请求的应答。</summary>
public sealed class BeaconMessage
{
    public string Kind { get; set; } = DiscoveryProtocol.MasterKind;

    public string MasterId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int Port { get; set; }

    public string MachineName { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public int SlaveCount { get; set; }

    /// <summary>QUIC（UDP）备用通道端口；0 表示主站未启用 QUIC。旧版本从站会忽略该字段。</summary>
    public int QuicPort { get; set; }

    /// <summary>主站 QUIC 证书指纹（SHA1），从站用于固定校验；空表示未启用 QUIC。</summary>
    public string? QuicThumbprint { get; set; }

    /// <summary>
    /// 主站自身网卡的 IPv4 地址。UDP 应答的源地址可能经过虚拟网卡/NAT 改写，
    /// 从站应优先使用这里下发的真实地址建立 TCP/QUIC 连接。
    /// </summary>
    public List<string> Hosts { get; set; } = new();
}

/// <summary>从站侧发现结果。</summary>
public sealed class MasterBeacon
{
    public string MasterId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    public string MachineName { get; set; } = string.Empty;

    public int SlaveCount { get; set; }

    /// <summary>主站 QUIC（UDP）备用通道端口；0 表示未提供。</summary>
    public int QuicPort { get; set; }

    /// <summary>主站 QUIC 证书指纹；空表示未提供。</summary>
    public string? QuicThumbprint { get; set; }

    /// <summary>主站下发的自身 IPv4 地址，可能比 UDP 应答源地址更准确。</summary>
    public List<string> Hosts { get; set; } = new();

    public DateTime LastSeen { get; set; }

    public string EndpointText => $"{Host}:{Port}";
}
