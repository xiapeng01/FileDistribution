using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Protocol;
using FileDistribution.Core.Remote;
using FileDistribution.Core.Transport;
using FileDistribution.Services;

namespace FileDistribution.Core.Master;

/// <summary>主站：监听 TCP 连接、应答 UDP 发现、维护会话并发送心跳。TCP 不可达时从站可经 QUIC（UDP）连接。</summary>
public sealed class MasterServer : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly List<SlaveConnection> _sessions = new();
    private readonly LogService _log;
    private TcpListener? _listener;
    private QuicListener? _quicListener;
    private CancellationTokenSource? _cts;
    private MasterBeaconResponder? _beacon;
    private Task? _acceptTask;
    private Task? _heartbeatTask;

    /// <summary>远程桌面画面通道的接收端（独立的 UDP 端口）。</summary>
    private RdUdpReceiver? _rdReceiver;

    /// <summary>远程桌面会话：会话标识 → 对应的从站连接。</summary>
    private readonly Dictionary<ushort, SlaveConnection> _rdSessions = new();

    /// <summary>远程桌面会话：从站标识 → 当前会话标识（同一从站同时只允许一个远程桌面会话）。</summary>
    private readonly Dictionary<string, ushort> _rdBySlave = new();

    /// <summary>远程桌面会话标识分配器。</summary>
    private ushort _nextRdSessionId = 1;

    /// <summary>访问密钥：为空表示不校验（从站连接时必须出示匹配的密钥）。</summary>
    private string _accessKey = string.Empty;

    public MasterServer(LogService log)
    {
        _log = log;
    }

    /// <summary>访问密钥：从站连接时必须出示匹配的密钥；为空表示不校验。</summary>
    public string AccessKey
    {
        get => _accessKey;
        set => _accessKey = value ?? string.Empty;
    }

    public string MasterId { get; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = Environment.MachineName;

    public int Port { get; private set; }

    public bool IsRunning => _listener is not null;

    public string? DiscoveryError { get; private set; }

    /// <summary>QUIC（UDP）备用通道是否已启用。</summary>
    public bool QuicEnabled => _quicListener is not null;

    /// <summary>QUIC 证书指纹（经发现应答下发给从站做固定校验）。</summary>
    public string? QuicThumbprint { get; private set; }

    /// <summary>远程桌面画面通道实际监听的 UDP 端口；0 表示未启用。</summary>
    public int RemoteDesktopPort { get; private set; }

    /// <summary>远程桌面画面通道启动失败时的原因说明（null 表示正常）。</summary>
    public string? RemoteDesktopError { get; private set; }

    /// <summary>远程桌面是否可用（画面通道已监听）。</summary>
    public bool RemoteDesktopEnabled => RemoteDesktopPort > 0;

    public event Action<SlaveConnection>? SessionAdded;

    public event Action<SlaveConnection>? SessionRemoved;

    /// <summary>从站上报了接收目录状态等通知。</summary>
    public event Action<SlaveConnection>? SessionNotified;

    /// <summary>收到从站的远程桌面画面帧（参数：会话标识、从站、画面宽、画面高、JPEG 数据）。</summary>
    public event Action<ushort, SlaveConnection, int, int, byte[]>? RemoteDesktopFrameReceived;

    /// <summary>远程桌面会话状态变化（参数：会话标识、从站、是否开启）。</summary>
    public event Action<ushort, SlaveConnection, bool>? RemoteDesktopSessionChanged;

    public int SessionCount
    {
        get
        {
            lock (_sync)
            {
                return _sessions.Count;
            }
        }
    }

    public IReadOnlyList<SlaveConnection> GetSessions()
    {
        lock (_sync)
        {
            return _sessions.ToList();
        }
    }

    public async Task StartAsync(int tcpPort, int discoveryPort, int remoteDesktopPort = AppSettings.RemoteDesktopPortDisabled)
    {
        if (IsRunning)
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Any, tcpPort);
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            listener.Stop();
            throw new InvalidOperationException($"TCP 端口 {tcpPort} 监听失败：{ex.Message}", ex);
        }

        _listener = listener;
        Port = tcpPort;
        _cts = new CancellationTokenSource();

        // QUIC（UDP）备用通道：与 TCP 同端口号，协议不同互不冲突。
        // 启用后从站 TCP 连接失败时自动改走 QUIC。
        try
        {
            if (QuicTransport.IsSupported)
            {
                var certificate = QuicTransport.GetOrCreateServerCertificate();
                QuicThumbprint = certificate.Thumbprint;
                _quicListener = await QuicTransport.StartServerAsync(
                    tcpPort, certificate, HandleTransportStreamAsync, _cts.Token).ConfigureAwait(false);
            }
            else
            {
                _log.Info("本机不支持 QUIC（缺少 MsQuic），备用传输通道未启用，仅使用 TCP。");
            }
        }
        catch (Exception ex)
        {
            QuicThumbprint = null;
            _quicListener = null;
            _log.Warn($"QUIC（UDP {tcpPort}）备用通道监听失败，仅使用 TCP：{ex.Message}");
        }

        _beacon = new MasterBeaconResponder();
        try
        {
            _beacon.Start(discoveryPort, () => new BeaconMessage
            {
                MasterId = MasterId,
                Name = Name,
                Port = Port,
                MachineName = Environment.MachineName,
                Version = typeof(MasterServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                SlaveCount = SessionCount,
                QuicPort = QuicEnabled ? Port : 0,
                QuicThumbprint = QuicEnabled ? QuicThumbprint : null,
                Hosts = NetworkHelper.GetLocalIPv4Addresses().ToList()
            }, _cts.Token);
            DiscoveryError = null;
        }
        catch (Exception ex)
        {
            DiscoveryError = ex.Message;
            _log.Warn($"UDP 发现端口 {discoveryPort} 不可用：{ex.Message}");
        }

        // 远程桌面画面通道：独立的 UDP 端口。软失败——起不来只影响远程桌面功能，
        // 不应阻断主站的文件分发与脚本下发。
        StartRemoteDesktop(remoteDesktopPort);

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
    }

    /// <summary>启动远程桌面画面通道监听。</summary>
    private void StartRemoteDesktop(int configuredPort)
    {
        RemoteDesktopError = null;
        RemoteDesktopPort = 0;

        if (configuredPort == AppSettings.RemoteDesktopPortDisabled)
        {
            return;
        }

        // 自动协商：从起始端口向上扫描第一个能绑定的端口。
        var candidates = configuredPort == AppSettings.RemoteDesktopPortAuto
            ? Enumerable.Range(AppSettings.RemoteDesktopPortScanStart, 200)
            : [configuredPort];

        foreach (var port in candidates)
        {
            try
            {
                var receiver = new RdUdpReceiver(port);
                receiver.FrameReceived += OnRdFrameReceived;
                receiver.Faulted += message => _log.Warn(message);
                receiver.Start();

                _rdReceiver = receiver;
                RemoteDesktopPort = receiver.Port;
                _log.Info($"远程桌面画面通道已启动（UDP {receiver.Port}）。");
                return;
            }
            catch (Exception ex)
            {
                _log.Warn($"远程桌面 UDP 端口 {port} 不可用：{ex.Message}");
            }
        }

        RemoteDesktopError = configuredPort == AppSettings.RemoteDesktopPortAuto
            ? $"未能找到可用的 UDP 端口（从 {AppSettings.RemoteDesktopPortScanStart} 起扫描 200 个均失败）。"
            : $"远程桌面 UDP 端口 {configuredPort} 不可用。";
        _log.Warn(RemoteDesktopError);
    }

    /// <summary>
    /// 为指定从站开启远程桌面会话。
    /// 会话标识由主站分配，通过握手后的可靠连接（TCP）下发给从站；
    /// 从站据此把画面帧用 UDP 推回来（可丢帧，丢旧保新）。
    /// </summary>
    public async Task<ushort?> OpenRemoteDesktopAsync(SlaveConnection session, int qualityIndex,
        CancellationToken cancellationToken = default)
    {
        if (!RemoteDesktopEnabled)
        {
            _log.Warn("远程桌面未启用（画面通道未启动），无法开启会话。");
            return null;
        }

        // 同一从站同时只允许一个远程桌面会话：先关掉旧的。
        await CloseRemoteDesktopAsync(session, cancellationToken).ConfigureAwait(false);

        ushort sessionId;
        lock (_sync)
        {
            sessionId = _nextRdSessionId++;
            if (_nextRdSessionId == 0)
            {
                _nextRdSessionId = 1;
            }

            _rdSessions[sessionId] = session;
            _rdBySlave[session.Id] = sessionId;
        }

        try
        {
            await session.SendAsync(new Envelope
            {
                Type = MessageTypes.RemoteDesktopOpen,
                Accepted = true,
                MasterId = MasterId,
                MasterName = Name,
                // 画面通道端口：主站监听、从站推流。
                RemoteDesktopPort = RemoteDesktopPort,
                Quality = qualityIndex,
                RdSessionId = sessionId
            }, default, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _rdSessions.Remove(sessionId);
                _rdBySlave.Remove(session.Id);
            }

            _log.Warn($"开启 {session.Name} 的远程桌面失败：{ex.Message}");
            return null;
        }

        RemoteDesktopSessionChanged?.Invoke(sessionId, session, true);
        _log.Success($"已开启 {session.Name} 的远程桌面（会话 {sessionId}，UDP {RemoteDesktopPort}）。");
        return sessionId;
    }

    /// <summary>关闭指定从站的远程桌面会话（若已开启）。</summary>
    public async Task CloseRemoteDesktopAsync(SlaveConnection session, CancellationToken cancellationToken = default)
    {
        ushort sessionId;
        lock (_sync)
        {
            if (!_rdBySlave.TryGetValue(session.Id, out sessionId))
            {
                return;
            }

            _rdBySlave.Remove(session.Id);
            _rdSessions.Remove(sessionId);
        }

        try
        {
            await session.SendAsync(new Envelope
            {
                Type = MessageTypes.RemoteDesktopClose,
                RdSessionId = sessionId
            }, default, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 连接可能已断开，忽略。
        }

        RemoteDesktopSessionChanged?.Invoke(sessionId, session, false);
    }

    /// <summary>
    /// 向从站转发一个输入事件。
    /// 输入事件走现有的 TCP 可靠连接——一次点击丢失等于"点了没反应"，不能容忍。
    /// </summary>
    public async Task SendRemoteDesktopInputAsync(SlaveConnection session, RdInputEvent input,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await session.SendAsync(new Envelope
            {
                Type = MessageTypes.InputEvent,
                RdSessionId = GetRdSessionId(session)
            }, input.ToPayload(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"向 {session.Name} 转发输入事件失败：{ex.Message}");
        }
    }

    /// <summary>取从站当前的远程桌面会话标识；未开启时返回 0。</summary>
    public ushort GetRdSessionId(SlaveConnection session)
    {
        lock (_sync)
        {
            return _rdBySlave.TryGetValue(session.Id, out var id) ? id : (ushort)0;
        }
    }

    /// <summary>收到画面帧：按会话标识找到对应从站并转发给界面。</summary>
    private void OnRdFrameReceived(ushort sessionId, int width, int height, byte[] jpeg)
    {
        SlaveConnection? session;
        lock (_sync)
        {
            if (!_rdSessions.TryGetValue(sessionId, out session))
            {
                // 会话已关闭，丢弃这一帧。
                return;
            }
        }

        RemoteDesktopFrameReceived?.Invoke(sessionId, session, width, height, jpeg);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleTcpClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private Task HandleTcpClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            client.NoDelay = true;
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            }
            catch
            {
                // 部分平台不支持，忽略。
            }
        }
        catch
        {
            // 忽略。
        }

        return HandleChannelAsync(
            new FrameChannel(client.GetStream()),
            client.Client.RemoteEndPoint?.ToString() ?? "未知",
            abortTransport: () =>
            {
                try
                {
                    client.Close();
                }
                catch
                {
                    // 忽略。
                }
            },
            cancellationToken);
    }

    /// <summary>QUIC（UDP）入站流与 TCP 走同一条会话处理路径。</summary>
    private Task HandleTransportStreamAsync(Stream stream, string remote, CancellationToken cancellationToken)
        => HandleChannelAsync(
            new FrameChannel(stream),
            remote,
            abortTransport: () =>
            {
                try
                {
                    stream.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
                }
                catch
                {
                    // 忽略。
                }
            },
            cancellationToken);

    private async Task HandleChannelAsync(FrameChannel channel, string remote, Action abortTransport,
        CancellationToken cancellationToken)
    {
        SlaveConnection? connection = null;

        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(TimeSpan.FromSeconds(15));

            var helloFrame = await channel.ReceiveAsync(handshake.Token).ConfigureAwait(false);
            if (helloFrame is null)
            {
                return;
            }

            var hello = helloFrame.Value.Message;
            if (hello.Type != MessageTypes.Hello)
            {
                await channel.SendAsync(new Envelope
                {
                    Type = MessageTypes.HelloAck,
                    Accepted = false,
                    Reason = "握手消息不正确。"
                }, default, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // 访问密钥校验：主站配置了密钥时，从站必须出示匹配的密钥。
            // 否则局域网内任意程序都能冒充从站接入，开启远程桌面后更可反向接管主站。
            if (!string.IsNullOrEmpty(_accessKey) &&
                !string.Equals(hello.AccessKey, _accessKey, StringComparison.Ordinal))
            {
                _log.Warn($"拒绝了一个访问密钥不正确的连接（来自 {remote}）。");
                await channel.SendAsync(new Envelope
                {
                    Type = MessageTypes.HelloAck,
                    Accepted = false,
                    Reason = "访问密钥不正确。"
                }, default, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            connection = new SlaveConnection(channel, hello, remote, abortTransport);

            SlaveConnection? duplicate = null;
            lock (_sync)
            {
                duplicate = _sessions.FirstOrDefault(s => s.Id == connection.Id);
                if (duplicate is not null)
                {
                    _sessions.Remove(duplicate);
                }

                _sessions.Add(connection);
            }

            if (duplicate is not null)
            {
                duplicate.MarkOffline();
                duplicate.Abort();
                SessionRemoved?.Invoke(duplicate);
            }

            await connection.SendAsync(new Envelope
            {
                Type = MessageTypes.HelloAck,
                Accepted = true,
                MasterId = MasterId,
                MasterName = Name,
                Port = Port,
                // 下发远程桌面画面通道的 UDP 端口：从站拿到后建立独立的推流连接。
                RemoteDesktopPort = RemoteDesktopPort
            }, default, cancellationToken).ConfigureAwait(false);

            SessionAdded?.Invoke(connection);
            _log.Success($"从站已连接：{connection.Name}（{connection.RemoteAddress}）");

            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                connection.Touch();

                switch (frame.Value.Message.Type)
                {
                    case MessageTypes.Status:
                        connection.HandleRemoteStatus(frame.Value.Message);
                        break;
                    case MessageTypes.Result:
                        connection.HandleRemoteResult(frame.Value.Message);
                        break;
                    case MessageTypes.Notice:
                        connection.HandleRemoteNotice(frame.Value.Message);
                        SessionNotified?.Invoke(connection);
                        break;
                    case MessageTypes.ScriptResult:
                        connection.HandleScriptResult(frame.Value.Message);
                        break;
                    case MessageTypes.TargetAck:
                        connection.HandleTargetAck(frame.Value.Message);
                        break;
                    case MessageTypes.SingleFileProbeAck:
                        connection.HandleSingleFileProbeAck(frame.Value.Message);
                        break;
                    case MessageTypes.FsListResult:
                        connection.HandleRemoteListing(frame.Value.Message, frame.Value.Payload);
                        break;
                    case MessageTypes.FsPlacesResult:
                        connection.HandleRemotePlaces(frame.Value.Message, frame.Value.Payload);
                        break;
                    case MessageTypes.BatchAck:
                        connection.HandleBatchAck(frame.Value.Message);
                        break;
                    case MessageTypes.UploadBegin:
                        await connection.HandleUploadBeginAsync(frame.Value.Message).ConfigureAwait(false);
                        break;
                    case MessageTypes.UploadChunk:
                        await connection.HandleUploadChunkAsync(frame.Value.Payload).ConfigureAwait(false);
                        break;
                    case MessageTypes.UploadEnd:
                        await connection.HandleUploadEndAsync(frame.Value.Message).ConfigureAwait(false);
                        break;
                    case MessageTypes.Pong:
                        break;
                }
            }

            connection.Detail = "从站主动断开连接";
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (Exception ex)
        {
            if (connection is null)
            {
                _log.Warn($"拒绝了一个异常连接：{ex.Message}");
            }
            else
            {
                _log.Warn($"与从站 {connection.Name} 的连接中断：{ex.Message}");
            }
        }
        finally
        {
            if (connection is null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                try
                {
                    abortTransport();
                }
                catch
                {
                    // 忽略。
                }
            }
            else
            {
                connection.MarkOffline();
                lock (_sync)
                {
                    _sessions.Remove(connection);
                }

                SessionRemoved?.Invoke(connection);
                await connection.DisposeAsync().ConfigureAwait(false);
                _log.Info($"从站已断开：{connection.Name}（{connection.RemoteAddress}）");
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach (var session in GetSessions())
            {
                try
                {
                    await session.SendAsync(new Envelope
                    {
                        Type = MessageTypes.Ping,
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    }, default, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // 发送失败时由接收循环负责清理会话。
                }
            }

            // 半开连接检测：连续 3 轮（60 秒）未收到任何帧（含 Pong）的从站视为假死，
            // 主动断开并由其接收循环完成清理，避免会话长期显示在线、分发卡到超时。
            var stale = GetSessions()
                .Where(s => DateTime.UtcNow - s.LastActivityUtc > TimeSpan.FromSeconds(60))
                .ToList();
            foreach (var session in stale)
            {
                _log.Warn($"从站 {session.Name}（{session.RemoteAddress}）超过 60 秒无响应，判定为离线。");
                session.MarkOffline();
                session.Abort();
            }
        }
    }

    public async Task KickAsync(SlaveConnection session)
    {
        try
        {
            await session.SendAsync(new Envelope
            {
                Type = MessageTypes.Kick,
                Message = "主站已将你从分发列表中移除。"
            }, default, CancellationToken.None).ConfigureAwait(false);
            await Task.Delay(80).ConfigureAwait(false);
        }
        catch
        {
            // 连接可能已断开，直接关闭。
        }

        session.MarkOffline();
        session.Abort();
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        _cts = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略。
        }

        _listener = null;

        try
        {
            if (_quicListener is not null)
            {
                await _quicListener.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // 忽略。
        }

        _quicListener = null;
        QuicThumbprint = null;
        _beacon?.Stop();
        _beacon = null;

        // 关闭远程桌面画面通道并清空会话表。
        var rdReceiver = _rdReceiver;
        _rdReceiver = null;
        if (rdReceiver is not null)
        {
            try
            {
                rdReceiver.FrameReceived -= OnRdFrameReceived;
                await rdReceiver.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
        }

        RemoteDesktopPort = 0;

        lock (_sync)
        {
            _rdSessions.Clear();
            _rdBySlave.Clear();
        }

        foreach (var session in GetSessions())
        {
            session.MarkOffline();
            session.Abort();
        }

        var tasks = new List<Task>();
        if (_acceptTask is not null) tasks.Add(_acceptTask);
        if (_heartbeatTask is not null) tasks.Add(_heartbeatTask);

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略停止超时。
            }
        }

        _acceptTask = null;
        _heartbeatTask = null;

        lock (_sync)
        {
            _sessions.Clear();
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
