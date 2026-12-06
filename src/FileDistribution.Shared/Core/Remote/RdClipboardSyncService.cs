namespace FileDistribution.Core.Remote;

/// <summary>
/// 剪贴板双向同步服务。
///
/// 职责：
/// - 轮询本机剪贴板：先用 Win32 序列号判断"是否变化"，变了才读取内容，避免每几百毫秒都复制一遍数据；
/// - 本机内容变化时把内容交给对端（由宿主决定如何发送）；
/// - 收到对端内容时写入本机剪贴板。
///
/// 防回环：
/// 两端都会把对端的内容写进自己的剪贴板，如果不处理就会出现"主站→从站→主站→…"的死循环。
/// 这里在写入远端内容后立刻读回本机实际保存的结果并记下指纹，
/// 下一次轮询遇到相同指纹就不再回传，从而打断回环。
/// 指纹登记在 <see cref="RdClipboardEchoGuard"/>（进程级），
/// 同一台机器上跑着多个同步实例时也不会互相把内容弹回去。
///
/// 本服务不依赖 WPF，可同时用于图形界面主站与控制台从站。
/// </summary>
public sealed class RdClipboardSyncService : IDisposable
{
    /// <summary>轮询间隔（毫秒）。</summary>
    private const int DefaultIntervalMs = 700;

    private readonly Func<byte[], CancellationToken, Task> _sendAsync;
    private readonly Action<string>? _log;
    private readonly int _intervalMs;
    private readonly object _sync = new();

    private Timer? _timer;

    /// <summary>上次轮询时的剪贴板序列号。</summary>
    private uint _sequence;

    /// <summary>刚由远端写入本机的内容指纹：再次遇到相同内容时不再回传（防回环）。</summary>
    private string? _ignoredHash;

    /// <summary>最近一次成功同步到对端的内容指纹：内容没有实质变化时不重复发送。</summary>
    private string? _sentHash;

    private int _disposed;

    /// <param name="sendAsync">把本机剪贴板内容发送给对端。</param>
    /// <param name="log">可选的日志回调。</param>
    /// <param name="intervalMs">轮询间隔（毫秒）。</param>
    public RdClipboardSyncService(Func<byte[], CancellationToken, Task> sendAsync,
        Action<string>? log = null, int intervalMs = DefaultIntervalMs)
    {
        _sendAsync = sendAsync;
        _log = log;
        _intervalMs = intervalMs;
    }

    /// <summary>服务是否正在轮询。</summary>
    public bool IsRunning => _timer is not null;

    /// <summary>开始轮询本机剪贴板。</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_timer is not null)
            {
                return;
            }

            // 以当前序列号为基准：不主动推送启动前就有的内容，避免刚开启就把旧内容盖到对端。
            _sequence = RdClipboard.GetSequenceNumber();
            _ignoredHash = null;
            _sentHash = null;
            _timer = new Timer(OnTimer, null, _intervalMs, _intervalMs);
        }
    }

    /// <summary>停止轮询。</summary>
    public void Stop()
    {
        Timer? timer;
        lock (_sync)
        {
            timer = _timer;
            _timer = null;
            _ignoredHash = null;
            _sentHash = null;
        }

        timer?.Dispose();
    }

    /// <summary>
    /// 把对端传来的内容写入本机剪贴板。
    /// </summary>
    /// <returns>写入成功返回 true。</returns>
    public bool ApplyRemote(ReadOnlyMemory<byte> payload)
    {
        var content = RdClipboardSerializer.Deserialize(payload);
        if (content is null)
        {
            return false;
        }

        // 文件条目要先落地成本机文件，剪贴板里的路径才有意义。
        RdClipboardFiles.MaterializeContent(content, _log);

        if (!RdClipboard.Write(content))
        {
            return false;
        }

        // 读回本机实际保存的结果作为指纹：写入后格式可能被系统规范化（例如位图按 4 字节对齐），
        // 用读回的结果做指纹才能保证轮询时判定为"同一份内容"，从而不会把远端内容再发回去。
        if (RdClipboard.TryRead(out var local) && local is not null)
        {
            var hash = RdClipboardSerializer.ComputeHash(local);

            lock (_sync)
            {
                _ignoredHash = hash;
            }

            // 进程级登记：同一台机器上的其它同步实例也不应把这���内容再发出去。
            RdClipboardEchoGuard.MarkApplied(hash);
        }

        return true;
    }

    /// <summary>释放资源并停止轮询。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }

    private void OnTimer(object? state)
    {
        try
        {
            Poll();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"剪贴板轮询失败：{ex.Message}");
        }
    }

    /// <summary>轮询一次：剪贴板有变化才读取并发送。</summary>
    private void Poll()
    {
        var sequence = RdClipboard.GetSequenceNumber();
        if (sequence == _sequence)
        {
            return;
        }

        // 读不到（被其它进程占用）时不更新基准序列号，下一轮继续尝试。
        if (!RdClipboard.TryRead(out var content))
        {
            return;
        }

        _sequence = sequence;

        // 空剪贴板不广播。
        if (content is null)
        {
            return;
        }

        var hash = RdClipboardSerializer.ComputeHash(content);

        lock (_sync)
        {
            if (_ignoredHash is not null)
            {
                if (string.Equals(_ignoredHash, hash, StringComparison.Ordinal))
                {
                    // 正是刚写进来的远端内容：清掉标记并且不回传。
                    _ignoredHash = null;
                    return;
                }

                // 用户已经换成了别的内容，标记作废。
                _ignoredHash = null;
            }

            // 内容没有实质变化（例如系统把同一条内容重新放回剪贴板）时不重复发送。
            if (_sentHash is not null && string.Equals(_sentHash, hash, StringComparison.Ordinal))
            {
                return;
            }
        }

        // 刚刚由远端写入的内容不回传（同一台机器上的其它实例写入的也算）。
        if (RdClipboardEchoGuard.IsSuppressed(hash))
        {
            return;
        }

        // 发送前把文件内容一并带上：剪贴板里的文件只有路径，跨机没有意义。
        RdClipboardFiles.AttachPayloads(content, _log);

        var payload = RdClipboardSerializer.Serialize(content);

        lock (_sync)
        {
            _sentHash = hash;
        }

        _ = SendAsync(payload);
    }

    private async Task SendAsync(byte[] payload)
    {
        try
        {
            await _sendAsync(payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"发送剪贴板内容失败：{ex.Message}");
        }
    }
}
