using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Protocol;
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

    public MasterServer(LogService log)
    {
        _log = log;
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

    public event Action<SlaveConnection>? SessionAdded;

    public event Action<SlaveConnection>? SessionRemoved;

    /// <summary>从站上报了接收目录状态等通知。</summary>
    public event Action<SlaveConnection>? SessionNotified;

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

    public async Task StartAsync(int tcpPort, int discoveryPort)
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

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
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
                Port = Port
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
