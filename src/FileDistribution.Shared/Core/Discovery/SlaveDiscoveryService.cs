using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace FileDistribution.Core.Discovery;

/// <summary>从站侧的局域网主站扫描器（UDP 广播探测 + 定时重复）。</summary>
public sealed class SlaveDiscoveryService : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MasterBeacon> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IPEndPoint> _extraEndpoints = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _discoveryPort = 5178;
    private TimeSpan _interval = TimeSpan.FromSeconds(8);

    public event Action<IReadOnlyList<MasterBeacon>>? MastersChanged;

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start(int discoveryPort, int intervalSeconds, IEnumerable<IPEndPoint>? extraEndpoints = null)
    {
        Stop();
        _discoveryPort = discoveryPort;
        _interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 2, 120));

        lock (_gate)
        {
            _extraEndpoints.Clear();
            if (extraEndpoints is not null)
            {
                _extraEndpoints.AddRange(extraEndpoints);
            }
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>在不重启扫描的情况下更新手动添加的主站地址。</summary>
    public void UpdateExtraEndpoints(IEnumerable<IPEndPoint> endpoints)
    {
        lock (_gate)
        {
            _extraEndpoints.Clear();
            _extraEndpoints.AddRange(endpoints);
        }
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        _cts?.Dispose();
        _cts = null;
        _loop = null;

        lock (_gate)
        {
            _known.Clear();
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ScanOnceAsync(_discoveryPort, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 单次扫描失败不影响后续扫描。
            }

            try
            {
                await Task.Delay(_interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task ScanOnceAsync(int discoveryPort, CancellationToken cancellationToken)
    {
        List<IPEndPoint> extras;
        lock (_gate)
        {
            extras = _extraEndpoints.ToList();
        }

        var found = await ProbeAsync(discoveryPort, extras, cancellationToken).ConfigureAwait(false);

        List<MasterBeacon> snapshot;
        lock (_gate)
        {
            var now = DateTime.Now;
            foreach (var beacon in found)
            {
                beacon.LastSeen = now;
                _known[beacon.EndpointText] = beacon;
            }

            var expiry = now - TimeSpan.FromSeconds(Math.Max(30, _interval.TotalSeconds * 3));
            foreach (var key in _known.Where(kv => kv.Value.LastSeen < expiry).Select(kv => kv.Key).ToList())
            {
                _known.Remove(key);
            }

            snapshot = _known.Values
                .OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(b => b.Host)
                .ToList();
        }

        MastersChanged?.Invoke(snapshot);
    }

    private static async Task<List<MasterBeacon>> ProbeAsync(int discoveryPort, IReadOnlyList<IPEndPoint> extras,
        CancellationToken cancellationToken)
    {
        var result = new List<MasterBeacon>();
        var payload = Encoding.UTF8.GetBytes(DiscoveryProtocol.Request);

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        // 本机所有可用网卡的广播地址 + 全局广播 + 回环。
        foreach (var address in NetworkHelper.GetBroadcastAddresses())
        {
            try
            {
                await udp.SendAsync(payload, new IPEndPoint(address, discoveryPort), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 某些网卡/地址不可用，忽略即可。
            }
        }

        // 用户手动添加的主站地址（单播探测）。
        foreach (var extra in extras)
        {
            var targets = new List<IPEndPoint> { extra };
            if (extra.Port != discoveryPort)
            {
                // 也向该地址的默认发现端口探测一次，兼容把 TCP 端口填进来的情况。
                targets.Add(new IPEndPoint(extra.Address, discoveryPort));
            }

            foreach (var target in targets)
            {
                try
                {
                    await udp.SendAsync(payload, target, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // 地址不可达时忽略。
                }
            }
        }

        await CollectRepliesAsync(udp, result, TimeSpan.FromMilliseconds(900), cancellationToken)
            .ConfigureAwait(false);

        // 广播无应答时的兜底：路由器 AP 隔离、交换机禁广播等会丢弃广播但放行单播，
        // 此时对本机各网卡所在子网做全段单播探测，不依赖广播也能发现主站。
        if (result.Count == 0 && !cancellationToken.IsCancellationRequested)
        {
            var sweepTargets = NetworkHelper.GetSubnetProbeAddresses();
            foreach (var address in sweepTargets)
            {
                try
                {
                    await udp.SendAsync(payload, new IPEndPoint(address, discoveryPort), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 个别地址不可达时忽略。
                }
            }

            if (sweepTargets.Count > 0)
            {
                await CollectRepliesAsync(udp, result, TimeSpan.FromSeconds(1.2), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return result
            .GroupBy(b => b.EndpointText, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>在指定时间窗口内收集主站的发现应答并追加到结果列表。</summary>
    private static async Task CollectRepliesAsync(UdpClient udp, List<MasterBeacon> result, TimeSpan window,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(window);

        try
        {
            while (!timeout.IsCancellationRequested)
            {
                var received = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    var text = Encoding.UTF8.GetString(received.Buffer);
                    var beacon = JsonSerializer.Deserialize<BeaconMessage>(text, DiscoveryProtocol.JsonOptions);
                    if (beacon is null || beacon.Kind != DiscoveryProtocol.MasterKind || beacon.Port <= 0)
                    {
                        continue;
                    }

                    var host = received.RemoteEndPoint.Address.ToString();
                    result.Add(new MasterBeacon
                    {
                        MasterId = beacon.MasterId,
                        Name = string.IsNullOrWhiteSpace(beacon.Name) ? beacon.MachineName : beacon.Name,
                        Host = host,
                        Port = beacon.Port,
                        MachineName = beacon.MachineName,
                        SlaveCount = beacon.SlaveCount,
                        QuicPort = beacon.QuicPort,
                        QuicThumbprint = beacon.QuicThumbprint,
                        Hosts = beacon.Hosts?.ToList() ?? new List<string>(),
                        LastSeen = DateTime.Now
                    });
                }
                catch
                {
                    // 忽略非法应答。
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 收集窗口结束。
        }
        catch (SocketException)
        {
            // 取消时 socket 可能被中断。
        }
    }

    /// <summary>直接探测一个主站地址，返回主站应答信息；超时或无应答返回 null。</summary>
    public async Task<MasterBeacon?> ProbeDirectAsync(IPEndPoint endpoint, int discoveryPort, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var payload = Encoding.UTF8.GetBytes(DiscoveryProtocol.Request);
        var targets = new List<IPEndPoint> { endpoint };
        if (endpoint.Port != discoveryPort)
        {
            // 兼容把 TCP 端口填进来的情况，同时向默认发现端口探测一次。
            targets.Add(new IPEndPoint(endpoint.Address, discoveryPort));
        }

        foreach (var target in targets)
        {
            try
            {
                await udp.SendAsync(payload, target, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 地址不可达，等待接收超时后返回 null。
            }
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(timeout);

        try
        {
            while (true)
            {
                var received = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(received.Buffer);
                var beacon = JsonSerializer.Deserialize<BeaconMessage>(text, DiscoveryProtocol.JsonOptions);
                if (beacon is null || beacon.Kind != DiscoveryProtocol.MasterKind || beacon.Port <= 0)
                {
                    continue;
                }

                return new MasterBeacon
                {
                    MasterId = beacon.MasterId,
                    Name = string.IsNullOrWhiteSpace(beacon.Name) ? beacon.MachineName : beacon.Name,
                    Host = received.RemoteEndPoint.Address.ToString(),
                    Port = beacon.Port,
                    MachineName = beacon.MachineName,
                    SlaveCount = beacon.SlaveCount,
                    QuicPort = beacon.QuicPort,
                    QuicThumbprint = beacon.QuicThumbprint,
                    Hosts = beacon.Hosts?.ToList() ?? new List<string>(),
                    LastSeen = DateTime.Now
                };
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
