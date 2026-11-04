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

    public DateTime LastSeen { get; set; }

    public string EndpointText => $"{Host}:{Port}";
}
