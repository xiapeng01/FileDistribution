using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Files;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Identity;
using FileDistribution.Core.Master;
using FileDistribution.Core.Protocol;
using FileDistribution.Core.Remote;
using FileDistribution.Core.Transport;
using FileDistribution.Services;

namespace FileDistribution.Core.Slave;

/// <summary>从站：连接主站、接收压缩包、校验并强制替换目标目录。一个实例对应一次连接。</summary>
public sealed class SlaveAgent : IAsyncDisposable
{
    private readonly LogService _log;
    private TcpClient? _tcpClient;
    private QuicClientSession? _quicSession;
    private FrameChannel? _channel;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private IncomingJob? _activeJob;
    private readonly SemaphoreSlim _cmdGate = new(1, 1);
    private readonly SemaphoreSlim _pullGate = new(1, 1);
    private string _targetDirectory = string.Empty;
    private string _clientName = Environment.MachineName;
    private int _disposed;

    /// <summary>主站下发的远程桌面画面通道 UDP 端口（0 表示主站未启用远程桌面）。</summary>
    private int _masterRdPort;

    /// <summary>主站的地址（用于把画面帧推回主站）。</summary>
    private string _masterHost = string.Empty;

    /// <summary>远程桌面推流发送端。</summary>
    private RdUdpSender? _rdSender;

    /// <summary>远程桌面会话标识（主站分配）。</summary>
    private ushort _rdSessionId;

    /// <summary>远程桌面推流任务。</summary>
    private Task? _rdTask;

    /// <summary>远程桌面推流任务的取消源。</summary>
    private CancellationTokenSource? _rdCts;

    /// <summary>桌面画面采集器。</summary>
    private readonly RdScreenCapture _rdCapture = new();

    /// <summary>H.264 视频流编码器（仅当主站支持解码且本机支持编码时创建）。</summary>
    private RdH264Encoder? _rdVideoEncoder;

    /// <summary>当前的远程桌面画质档位。</summary>
    private RdQualityPreset _rdQuality = RdQualityPreset.Default;

    /// <summary>当前自动画质控制器；主站回传的丢帧/ping 统计喂给它做升降档决策。</summary>
    private RdQualityController? _rdQualityController;

    /// <summary>剪贴板同步服务：把本机剪贴板的变化推给主站。</summary>
    private RdClipboardSyncService? _rdClipboardSync;

    /// <summary>主站是否已开启剪贴板同步（由主站下发 clipSyncMode 通知）。</summary>
    private bool _rdClipboardSyncEnabled;

    /// <summary>
    /// 剪贴板同步绑定的会话标识。
    ///
    /// 单独记录而不是复用 <see cref="_rdSessionId"/>：会话号是在后台任务里赋值的，
    /// 而剪贴板开关消息可能先到，用消息里带的会话号更可靠。
    /// </summary>
    private ushort _rdClipboardSessionId;

    /// <summary>访问密钥：连接主站时出示；为空表示不校验。</summary>
    private string _accessKey = string.Empty;

    public SlaveAgent(LogService log)
    {
        _log = log;
        ClientId = Guid.NewGuid().ToString("N");

        // 设备名由主站指定、从站保存：启动时读出上次主站给的名称，
        // 握手时随 hello 上报，主站界面即可显示。
        SlaveName = SlaveNameStore.Load();
    }

    public string ClientId { get; }

    /// <summary>
    /// 本机名称（设备名）：只由主站可改，由本机保存；
    /// 空串表示主站尚未命名。
    /// </summary>
    public string SlaveName { get; private set; }

    /// <summary>主站指定了新名称时触发（参数为新名称），宿主据此刷新界面显示。</summary>
    public event Action<string>? SlaveNameChanged;

    /// <summary>客户端类型标识，随握手上报主站：gui（图形界面，默认）/ console（控制台）。</summary>
    public string ClientType { get; set; } = "gui";

    /// <summary>
    /// 升级后拉起新版本进程时附加的命令行参数；宿主可为控制台从站设置恢复参数。
    /// 原始启动参数始终保留，这里只追加宿主需要的额外参数。
    /// </summary>
    public IReadOnlyList<string> UpgradeRestartArguments { get; set; } = Array.Empty<string>();

    public bool IsConnected { get; private set; }

    /// <summary>是否被主站主动剔除。被剔除后从站不应立即重连。</summary>
    public bool WasKicked { get; private set; }

    public string MasterName { get; private set; } = string.Empty;

    public string MasterHost { get; private set; } = string.Empty;

    public int MasterPort { get; private set; }

    /// <summary>接收目录，可在连接期间动态修改。</summary>
    public string TargetDirectory
    {
        get => _targetDirectory;
        set => _targetDirectory = PathHelper.NormalizeDirectory(value);
    }

    /// <summary>访问密钥：连接主站时出示；为空表示不校验。</summary>
    public string AccessKey
    {
        get => _accessKey;
        set => _accessKey = value ?? string.Empty;
    }

    /// <summary>连接成功并完成握手。</summary>
    public event Action<SlaveAgent>? Connected;

    /// <summary>连接结束（参数为原因）。</summary>
    public event Action<string>? Disconnected;

    /// <summary>阶段、百分比、说明。</summary>
    public event Action<SlaveStage, double, string?>? StageChanged;

    /// <summary>一次分发任务的结果。</summary>
    public event Action<bool, string>? JobCompleted;

    /// <summary>主站下发了新的接收目录。</summary>
    public event Action<string>? TargetDirectoryChanged;

    /// <summary>升级文件已替换、新版本进程已拉起（参数为新主程序路径），宿主应尽快退出旧进程。</summary>
    public event Action<string>? UpgradeReady;

    /// <summary>
    /// 收到主站转发来的远程桌面输入事件（发生在注入本机桌面之前）。
    /// 用于诊断与排查远程桌面的输入问题。
    /// </summary>
    public event Action<RdInputEvent>? RemoteDesktopInputReceived;

    /// <summary>
    /// 收到主站推来的剪贴板内容（发生在写入本机剪贴板之前）。
    /// 用于诊断与排查剪贴板同步问题。
    /// </summary>
    public event Action<int>? RemoteDesktopClipboardReceived;

    /// <summary>
    /// 拖放上传被主站拒绝时触发（参数为原因），用于界面提示。
    /// </summary>
    public event Action<string>? DropUploadRejected;

    /// <summary>
    /// 主站下发的拖放请求（主站把文件拖到从站画面上）。
    /// 参数为落点目录解析结果：解析成功时 Directory 非空，文件应落到该目录。
    /// </summary>
    public event Action<string>? DropTargetResolved;

    private TaskCompletionSource<string?>? _scriptDecisionSource;

    /// <summary>等待主站对拖放上传的应答（clipDropAccept）。</summary>
    private TaskCompletionSource<Envelope>? _dropAcceptSource;

    /// <summary>当前等待应答的拖放任务号，用于丢弃过期的应答。</summary>
    private string? _pendingDropJobId;

    public Task ConnectAsync(MasterBeacon beacon, string clientName, string targetDirectory,
        CancellationToken cancellationToken = default)
        => ConnectAsync(beacon.Host, beacon.Port, clientName, targetDirectory, cancellationToken,
            beacon.QuicPort, beacon.QuicThumbprint);

    public async Task ConnectAsync(
        string host,
        int port,
        string clientName,
        string targetDirectory,
        CancellationToken cancellationToken = default,
        int quicPort = 0,
        string? quicThumbprint = null)
    {
        _clientName = string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName;
        TargetDirectory = targetDirectory;
        MasterHost = host;
        MasterPort = port;

        TcpClient? client = null;
        QuicClientSession? session = null;
        FrameChannel? channel = null;

        try
        {
            Stream stream;
            var quicAvailable = quicPort > 0 && QuicTransport.IsSupported;

            if (quicAvailable)
            {
                // TCP 优先：给 5 秒短超时，连不上立即回退 QUIC（UDP）。
                try
                {
                    client = new TcpClient();
                    using var tcpTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    tcpTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await client.ConnectAsync(host, port, tcpTimeout.Token).ConfigureAwait(false);

                    stream = client.GetStream();
                    TransportName = "TCP";
                }
                catch (Exception tcpEx) when (!cancellationToken.IsCancellationRequested)
                {
                    if (client is not null)
                    {
                        try
                        {
                            client.Close();
                        }
                        catch
                        {
                            // 忽略。
                        }

                        client = null;
                    }

                    try
                    {
                        session = await QuicTransport.ConnectClientAsync(host, quicPort, quicThumbprint, cancellationToken)
                            .ConfigureAwait(false);
                        stream = session.Stream;
                        TransportName = "QUIC";
                    }
                    catch (Exception quicEx)
                    {
                        throw new IOException(
                            $"TCP 与 QUIC 均无法连接主站（TCP：{tcpEx.Message}；QUIC：{quicEx.Message}）", tcpEx);
                    }
                }
            }
            else
            {
                client = new TcpClient();
                await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                stream = client.GetStream();
                TransportName = "TCP";
            }

            if (client is not null)
            {
                client.NoDelay = true;
                try
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                }
                catch
                {
                    // 忽略。
                }
            }

            channel = new FrameChannel(stream);
            await CompleteHandshakeAsync(channel, client, session, host, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            IsConnected = false;
            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            CloseTransport();
            throw;
        }
    }

    /// <summary>
    /// 接受主站主动发起的入站 TCP 连接。
    ///
    /// 协议方向保持不变（从站仍先发 Hello、主站回 HelloAck），随后复用与主动连接
    /// 完全相同的握手与消息接收循环，因此主站主动连上的从站与被动连上的从站
    /// 具备完全一致的功能（分发、脚本、远程桌面、文件传输、升级等）。
    /// </summary>
    public async Task AcceptAsync(TcpClient client, string clientName, string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        _clientName = string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName;
        TargetDirectory = targetDirectory;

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

        var remoteIp = client.Client.RemoteEndPoint is IPEndPoint ep
            ? ep.Address.ToString()
            : string.Empty;
        FrameChannel? channel = null;
        try
        {
            channel = new FrameChannel(client.GetStream());
            await CompleteHandshakeAsync(channel, client, null, remoteIp, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            IsConnected = false;
            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            CloseTransport();
            throw;
        }
    }

    /// <summary>握手与接收循环启动：主动连接与被动连接共用，保证功能完全一样。</summary>
    private async Task CompleteHandshakeAsync(FrameChannel channel, TcpClient? client, QuicClientSession? session,
        string host, CancellationToken cancellationToken)
    {
        await channel.SendAsync(new Envelope
        {
            Type = MessageTypes.Hello,
            ClientId = ClientId,
            ClientName = _clientName,
            MachineName = Environment.MachineName,
            AppVersion = BuildInfo.Version,
            ClientType = ClientType,
            AccessKey = _accessKey,
            // 上报本机名称（设备名）：主站据此显示，并可在主站侧改名。
            SlaveName = SlaveName
        }, default, cancellationToken).ConfigureAwait(false);

        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));

        var ack = await channel.ReceiveAsync(handshake.Token).ConfigureAwait(false);
        if (ack is null)
        {
            throw new IOException("主站在握手阶段关闭了连接。");
        }

        var message = ack.Value.Message;
        if (message.Type != MessageTypes.HelloAck || !message.Accepted)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(message.Reason) ? "主站拒绝了连接请求。" : message.Reason!);
        }

        MasterName = string.IsNullOrWhiteSpace(message.MasterName) ? host : message.MasterName!;
        // 记录主站的远程桌面画面通道端口：>0 时本机可以在被要求开启远程桌面后推流。
        _masterRdPort = message.RemoteDesktopPort;
        _masterHost = host;
        _tcpClient = client;
        _quicSession = session;
        _channel = channel;
        _cts = new CancellationTokenSource();
        IsConnected = true;

        _loopTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
        Connected?.Invoke(this);
        _ = SendNoticeAsync();
    }

    /// <summary>当前使用的传输通道名称（TCP / QUIC）。</summary>
    public string TransportName { get; private set; } = "TCP";

    /// <summary>关闭当前底层传输（TCP socket 或 QUIC 会话）。</summary>
    private void CloseTransport()
    {
        try
        {
            _tcpClient?.Close();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _quicSession?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略。
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var reason = "与主站的连接已关闭";
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await _channel!.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                if (!await HandleMessageAsync(frame.Value, cancellationToken).ConfigureAwait(false))
                {
                    reason = "主站已将本机移出分发列表";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "连接已断开";
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        finally
        {
            IsConnected = false;
            CancelActiveJob(keepPartial: true);
            StopRemoteDesktop();
            StopClipboardSync();
            try
            {
                if (_channel is not null)
                {
                    await _channel.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // 忽略。
            }

            CloseTransport();

            Disconnected?.Invoke(reason);
        }
    }

    private async Task<bool> HandleMessageAsync(Frame frame, CancellationToken cancellationToken)
    {
        var message = frame.Message;

        switch (message.Type)
        {
            case MessageTypes.Ping:
                await SendAsync(new Envelope { Type = MessageTypes.Pong }).ConfigureAwait(false);
                return true;

            case MessageTypes.DeployBegin:
                BeginJob(message);
                return true;

            case MessageTypes.DeployChunk:
                await AppendChunkAsync(frame.Payload, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.DeployEnd:
                await CompleteJobAsync(message.JobId, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.BatchBegin:
                await HandleBatchBeginAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.SingleFileProbe:
                await HandleSingleFileProbeAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.FsList:
                await HandleFsListAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.FsPlaces:
                // 驱动器枚举可能因网络盘变慢，放到后台执行，避免阻塞接收循环。
                _ = Task.Run(() => HandleFsPlacesAsync(message));
                return true;

            case MessageTypes.FsPull:
                // 上传可能持续很久，放到后台任务，避免阻塞接收循环（心跳/其他指令仍可处理）。
                _ = Task.Run(() => HandleFsPullAsync(message, cancellationToken));
                return true;

            case MessageTypes.ClipDropAccept:
                // 主站对拖放上传的应答：接受则继续发送内容，拒绝则结束。
                HandleClipDropAccept(message);
                return true;

            case MessageTypes.ClipDropResolve:
                // 主站请求解析拖放落点目录（画面坐标 → 本机目录）。
                await HandleClipDropResolveAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.SetTarget:
                await HandleSetTargetAsync(message, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.SetSlaveName:
                // 主站指定本机名称：校验后保存并回报。
                await HandleSetSlaveNameAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.RunScript:
                await HandleRunScriptAsync(message, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.ScriptDecision:
                HandleScriptDecision(message);
                return true;

            case MessageTypes.RunProcess:
                await HandleRunProcessAsync(message).ConfigureAwait(false);
                return true;

            case MessageTypes.KillProcess:
                await HandleKillProcessAsync(message, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.ClearTarget:
                await HandleClearTargetAsync(message, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.RemoteDesktopOpen:
                // 推流放到后台任务，避免阻塞接收循环（画面采集 + JPEG 编码较耗时）。
                _ = Task.Run(() => StartRemoteDesktopAsync(message, cancellationToken));
                return true;

            case MessageTypes.RemoteDesktopClose:
                StopRemoteDesktop();

                // 会话关闭后剪贴板同步也要停：主站不再接收本机内容，
                // 否则从站会一直往主站推送剪贴板。
                StopClipboardSync();
                return true;

            case MessageTypes.InputEvent:
                HandleRemoteDesktopInput(message.RdSessionId, frame.Payload);
                return true;

            case MessageTypes.RemoteDesktopStats:
                HandleRemoteDesktopStats(message);
                return true;

            case MessageTypes.ClipboardSyncMode:
                // 主站下发剪贴板同步开关：开启后本机剪贴板变化会推给主站。
                SetClipboardSyncMode(message.RdClipboardSync, (ushort)message.RdSessionId);
                return true;

            case MessageTypes.ClipboardSync:
                // 主站推来的剪贴板内容：写入本机剪贴板。
                HandleClipboardFromMaster(message.RdSessionId, frame.Payload);
                return true;

            case MessageTypes.Kick:
                WasKicked = true;
                _log.Warn(message.Message ?? "主站已将本机从分发列表移除。");
                return false;

            default:
                return true;
        }
    }

    /// <summary>
    /// 开启远程桌面推流：按主站指定的画质档位周期性采集桌面并用 UDP 推给主站。
    /// 画面流是尽力而为的——推流失败只影响画面，不应中断文件分发。
    /// </summary>
    private async Task StartRemoteDesktopAsync(Envelope message, CancellationToken cancellationToken)
    {
        StopRemoteDesktop();

        if (_masterRdPort <= 0)
        {
            _log.Warn("主站未下发远程桌面画面通道端口，无法推流。");
            return;
        }

        // 画面通道使用每次会话独立的 AES-GCM 密钥：nonce 由主站经可靠的 rdOpen 下发。
        // 老版本主站不带 nonce，为了不把桌面明文发到 UDP 上，这里直接拒绝开启推流。
        byte[] nonce;
        try
        {
            nonce = string.IsNullOrWhiteSpace(message.RdSessionNonce)
                ? throw new InvalidDataException("主站未下发画面通道会话密钥。")
                : Convert.FromBase64String(message.RdSessionNonce!);
            if (nonce.Length != RdSessionCrypto.NonceSize)
            {
                throw new InvalidDataException($"画面通道会话 nonce 长度无效（{nonce.Length}）。");
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            _log.Warn($"远程桌面推流未启动：{ex.Message}");
            return;
        }

        _rdSessionId = (ushort)Math.Clamp(message.RdSessionId, 1, ushort.MaxValue);

        // 4/5 为自动档位：从站按实际采集+编码耗时在候选预设间升降档。
        var quality = new RdQualityController(message.Quality);
        _rdQualityController = quality;
        _rdQuality = quality.Current;

        // 主站地址：优先用握手时用的 host；解析失败时退回本机路由判断。
        if (!TryResolveMasterAddress(out var masterAddress))
        {
            _log.Warn("无法确定主站地址，远程桌面推流未启动。");
            return;
        }

        var key = RdSessionCrypto.DeriveKey(_accessKey, nonce);
        var sender = new RdUdpSender(new IPEndPoint(masterAddress, _masterRdPort), nonce, key);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _rdSender = sender;
        _rdCts = cts;

        // 主站支持 H.264 解码且本端支持编码时优先走视频流；否则回退分块 JPEG。
        var useVideo = message.RdVideoStream && RdH264Encoder.IsSupported;
        var videoFrameNo = (ushort)0;
        var videoMissCount = 0;

        // 固定档位沿用预设帧率；自动档位每帧按当前探测到的档位取目标间隔。
        var fixedInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / Math.Max(1, _rdQuality.Fps));
        var frameClock = Stopwatch.StartNew();

        _rdTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    frameClock.Restart();

                    var preset = quality.Current;
                    var frameInterval = quality.IsAuto
                        ? TimeSpan.FromMilliseconds(quality.TargetIntervalMs)
                        : fixedInterval;
                    var captureSw = Stopwatch.StartNew();

                    if (useVideo)
                    {
                        // 档位/分辨率变化会改变采集尺寸，编码器必须随之重建。
                        EnsureVideoEncoder(preset);
                        if (_rdVideoEncoder is null)
                        {
                            useVideo = false; // 编码器不可用时无缝回退分块 JPEG。
                            _log.Warn("H.264 视频编码器不可用，远程桌面回退分块 JPEG。");
                        }
                    }

                    var frame = useVideo
                        ? _rdCapture.CaptureVideo(preset, _rdVideoEncoder!)
                        : _rdCapture.Capture(preset);
                    captureSw.Stop();
                    if (frame is null && useVideo && ++videoMissCount >= 30)
                    {
                        // 视频流连续约 2 秒没有产出（编码异常等），回退分块 JPEG 保证画面可用。
                        useVideo = false;
                        _log.Warn("H.264 视频流连续无输出，远程桌面回退分块 JPEG。");
                        continue;
                    }
                    if (frame is not null)
                    {
                        videoMissCount = 0;
                        // 只有真正编码并发出去的帧才计入自动档位的负载评估。
                        quality.Observe(captureSw.Elapsed.TotalMilliseconds);
                        _rdQuality = preset;
                        try
                        {
                            if (useVideo)
                            {
                                await sender.SendVideoFrameAsync(_rdSessionId, unchecked(videoFrameNo++),
                                    frame.Payload, frame.Width, frame.Height, cts.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                await sender.SendFrameAsync(_rdSessionId, frame.Payload, frame.Width, frame.Height,
                                    cts.Token).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            // 推流失败只记录一次，避免刷屏。
                            _log.Warn($"远程桌面推流失败：{ex.Message}");
                            break;
                        }
                    }

                    // 扣掉本帧已耗去的采集/编码时间，避免"固定间隔 + 编码耗时"叠加导致帧率下滑。
                    var remaining = frameInterval - frameClock.Elapsed;
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }
            catch (Exception ex)
            {
                _log.Warn($"远程桌面推流异常：{ex.Message}");
            }
        }, CancellationToken.None);

        var qualityText = quality.IsAuto
            ? $"{quality.Mode}（质量 {quality.Current.Quality}，缩放 {quality.Current.Scale:P0}）"
            : $"{quality.Current.Name}，{quality.Current.Fps}fps";
        var codecText = useVideo ? "H.264 视频流" : "分块 JPEG";
        _log.Info($"远程桌面推流已启动（会话 {_rdSessionId}，画质 {qualityText}，{codecText} → {masterAddress}:{_masterRdPort}）。");
    }

    private void EnsureVideoEncoder(RdQualityPreset preset)
    {
        try
        {
            var bounds = RdScreenCapture.GetVirtualScreenBounds();
            // 与 RdScreenCapture.CaptureSource 相同的向下取偶规则，保证编码器尺寸与采集位图一致。
            var width = Math.Max(2, (int)Math.Round(bounds.Width * preset.Scale));
            var height = Math.Max(2, (int)Math.Round(bounds.Height * preset.Scale));
            width -= width & 1;
            height -= height & 1;
            if (_rdVideoEncoder is not null && _rdVideoEncoder.Width == width && _rdVideoEncoder.Height == height
                && _rdVideoEncoder.Fps == Math.Max(1, preset.Fps)
                && _rdVideoEncoder.BitrateBps == preset.GetBitrateBps())
            {
                return;
            }

            _rdVideoEncoder?.Dispose();
            _rdVideoEncoder = null;
            _rdVideoEncoder = new RdH264Encoder(width, height, Math.Max(1, preset.Fps), preset.GetBitrateBps());
        }
        catch (Exception ex)
        {
            // 任何创建失败（含未预期异常）都回退分块 JPEG，保证画面可用。
            _rdVideoEncoder?.Dispose();
            _rdVideoEncoder = null;
            _log.Warn($"创建 H.264 视频编码器失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 停止远程桌面推流。
    ///
    /// 注意：这里不碰剪贴板同步。开启会话时会先调用本方法清理上一轮的推流状态，
    /// 而剪贴板同步开关是主站单独下发的消息，两者生命周期不同；
    /// 若在这里一并关掉，会把主站刚开启的剪贴板同步误杀。
    /// </summary>
    private void StopRemoteDesktop()
    {
        var cts = _rdCts;
        var sender = _rdSender;
        var task = _rdTask;
        var encoder = _rdVideoEncoder;

        _rdCts = null;
        _rdSender = null;
        _rdTask = null;
        _rdQualityController = null;
        _rdVideoEncoder = null;

        // 会话号一并作废：此后到达的输入事件属于已关闭的会话，必须丢弃，
        // 否则主站关闭远程桌面后，从站桌面仍会被注入按键与鼠标操作。
        _rdSessionId = 0;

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
            task?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 忽略。
        }

        try
        {
            sender?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 忽略。
        }

        try
        {
            encoder?.Dispose();
        }
        catch
        {
            // 忽略。
        }

        cts?.Dispose();
    }

    /// <summary>
    /// 主站回传的画面通道统计：会话号匹配时才喂给当前控制器，
    /// 避免上一会话的统计影响新会话的档位判断。
    /// </summary>
    private void HandleRemoteDesktopStats(Envelope message)
    {
        if (message.RdSessionId <= 0 || message.RdSessionId != _rdSessionId)
        {
            return;
        }

        _rdQualityController?.ObserveNetwork(message.RdLossRate, message.RdThroughputMbps);
    }

    /// <summary>停止剪贴板同步（会话关闭或开关关闭时调用）。</summary>
    private void StopClipboardSync()
    {
        _rdClipboardSyncEnabled = false;
        _rdClipboardSessionId = 0;
        _rdClipboardSync?.Dispose();
        _rdClipboardSync = null;
    }

    /// <summary>
    /// 主站下发剪贴板同步开关。
    ///
    /// 开启后本机剪贴板的变化会推给主站；关闭时停止轮询，
    /// 避免主站已经关掉开关却还在接收本机内容。
    /// </summary>
    private void SetClipboardSyncMode(bool enabled, ushort sessionId)
    {
        _log.Info($"收到主站的剪贴板同步开关：{(enabled ? "开启" : "关闭")}（会话 {sessionId}）。");

        if (!enabled)
        {
            StopClipboardSync();
            return;
        }

        _rdClipboardSyncEnabled = true;
        _rdClipboardSessionId = sessionId;

        if (_rdClipboardSync is null)
        {
            _rdClipboardSync = new RdClipboardSyncService(
                async (payload, ct) => await SendClipboardToMasterAsync(payload, ct).ConfigureAwait(false),
                msg => _log.Info(msg));
        }

        _rdClipboardSync.Start();
    }

    /// <summary>把本机剪贴板内容推给主站。</summary>
    private async Task SendClipboardToMasterAsync(byte[] payload, CancellationToken cancellationToken)
    {
        var sessionId = _rdClipboardSessionId;
        if (sessionId <= 0)
        {
            // 剪贴板同步没有绑定到任何会话，没有可关联的主站会话。
            return;
        }

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipboardSync,
                RdSessionId = sessionId
            }, payload).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"向主站发送剪贴板内容失败：{ex.Message}");
        }
    }

    /// <summary>处理主站推来的剪贴板内容：写入本机剪贴板。</summary>
    private void HandleClipboardFromMaster(int rdSessionId, ReadOnlyMemory<byte> payload)
    {
        // 通知订阅者（便于诊断剪贴板同步链路是否正常）。
        RemoteDesktopClipboardReceived?.Invoke(rdSessionId);

        if (!_rdClipboardSyncEnabled)
        {
            return;
        }

        var sessionId = _rdClipboardSessionId;
        if (sessionId > 0 && rdSessionId > 0 && rdSessionId != sessionId)
        {
            // 会话号不匹配：属于已关闭的会话，直接丢弃。
            return;
        }

        try
        {
            if (_rdClipboardSync?.ApplyRemote(payload) == true)
            {
                _log.Info("已接收主站的剪贴板内容并写入本机剪贴板。");
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"处理主站的剪贴板内容失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 处理主站转发来的输入事件：注入到本机桌面。
    ///
    /// 会话号必须与当前会话一致才注入：会话已关闭（会话号为 0）或会话号不匹配时，
    /// 说明这是过期的事件，直接丢弃，避免关闭远程桌面后仍能操作从站。
    /// </summary>
    private void HandleRemoteDesktopInput(int rdSessionId, ReadOnlyMemory<byte> payload)
    {
        if (rdSessionId <= 0 || rdSessionId != _rdSessionId)
        {
            return;
        }

        var input = RdInputEvent.FromPayload(payload.Span);
        if (input is null)
        {
            return;
        }

        // 通知订阅者（便于诊断与排查远程桌面的输入问题）。
        RemoteDesktopInputReceived?.Invoke(input);

        if (!RdInputInjector.Inject(input))
        {
            _log.Warn("输入事件注入失败（可能缺少权限或会话不匹配）。");
        }
    }

    /// <summary>把主站主机名/地址解析为可用的 IPv4 地址。</summary>
    private bool TryResolveMasterAddress(out IPAddress address)
    {
        address = IPAddress.Loopback;

        var host = _masterHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var parsed))
        {
            address = parsed;
            return true;
        }

        try
        {
            var entries = Dns.GetHostAddresses(host);
            foreach (var entry in entries)
            {
                if (entry.AddressFamily == AddressFamily.InterNetwork)
                {
                    address = entry;
                    return true;
                }
            }
        }
        catch
        {
            // 忽略，走失败分支。
        }

        return false;
    }

    private IncomingJob BeginJob(Envelope message)
    {
        // 单文件未完成的临时分片保留在磁盘上，便于下次重试断点续传；压缩包一律清理。
        CancelActiveJob(keepPartial: true);

        var jobId = string.IsNullOrWhiteSpace(message.JobId) ? Guid.NewGuid().ToString("N") : message.JobId!;
        var isSingleFile = message.SingleFile;
        var isBatchTransfer = message.BatchTransfer && !isSingleFile && !message.Upgrade && !message.DirectoryTransfer;
        var isDirectoryTransfer = message.DirectoryTransfer && !isSingleFile && !message.Upgrade;
        var directory = TempPaths.EnsureSubDirectory("incoming");
        var tempPath = Path.Combine(directory, jobId + (isSingleFile ? ".part" : ".zip"));

        var resumeOffset = 0L;
        FileStream stream;

        if (isSingleFile && message.ResumeOffset > 0 && File.Exists(tempPath))
        {
            // 续传：沿用上次未完成的临时文件，从已收到的字节处继续写入。
            var offset = Math.Clamp(message.ResumeOffset, 0, message.TotalBytes);
            if (offset > 0 && offset <= new FileInfo(tempPath).Length)
            {
                stream = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.None, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                stream.SetLength(offset);
                stream.Seek(offset, SeekOrigin.Begin);
                resumeOffset = offset;
            }
            else
            {
                stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
        }
        else
        {
            stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        string? singleFilePath = null;
        string? directoryDestination = null;
        string? batchDestination = null;
        string? rejectReason;

        if (isSingleFile)
        {
            // 目标目录：主站指定优先，未指定时使用从站接收目录；文件名只取最后一段，防止路径穿越。
            var fileName = FileSystemHelper.SafeFileName(message.FileName, jobId);
            try
            {
                var targetDirectory = string.IsNullOrWhiteSpace(message.TargetPath)
                    ? _targetDirectory
                    : PathHelper.NormalizeDirectory(message.TargetPath);
                rejectReason = DirectoryInstaller.ValidateTargetDirectory(targetDirectory);
                if (rejectReason is null)
                {
                    singleFilePath = Path.Combine(targetDirectory, fileName);
                }
            }
            catch (Exception ex)
            {
                rejectReason = $"单文件目标目录无效：{ex.Message}";
            }
        }
        else if (isBatchTransfer)
        {
            // 整批打包：压缩包内已包含各条目名称，解压到目标目录根下即可。
            try
            {
                var targetDirectory = string.IsNullOrWhiteSpace(message.TargetPath)
                    ? _targetDirectory
                    : PathHelper.NormalizeDirectory(message.TargetPath);
                rejectReason = DirectoryInstaller.ValidateTargetDirectory(targetDirectory);
                if (rejectReason is null)
                {
                    batchDestination = targetDirectory;
                }
            }
            catch (Exception ex)
            {
                rejectReason = $"批量传输目标目录无效：{ex.Message}";
            }
        }
        else if (isDirectoryTransfer)
        {
            var folderName = FileSystemHelper.SafeFileName(message.FileName, jobId);
            try
            {
                var targetDirectory = string.IsNullOrWhiteSpace(message.TargetPath)
                    ? _targetDirectory
                    : PathHelper.NormalizeDirectory(message.TargetPath);
                rejectReason = DirectoryInstaller.ValidateTargetDirectory(targetDirectory);
                if (rejectReason is null)
                {
                    directoryDestination = Path.Combine(targetDirectory, folderName);
                }
            }
            catch (Exception ex)
            {
                rejectReason = $"文件夹目标目录无效：{ex.Message}";
            }
        }
        else
        {
            // 升级包不依赖接收目录有效性
            rejectReason = message.Upgrade ? null : GetTargetProblem();
        }

        _activeJob = new IncomingJob(jobId, tempPath, stream)
        {
            TotalBytes = message.TotalBytes,
            Sha256 = message.Sha256,
            IsUpgrade = message.Upgrade,
            IsSingleFile = isSingleFile,
            IsDirectoryTransfer = isDirectoryTransfer,
            IsBatchTransfer = isBatchTransfer,
            SingleFilePath = singleFilePath,
            DirectoryDestination = directoryDestination,
            BatchDestination = batchDestination,
            RejectReason = rejectReason,
            Received = resumeOffset
        };

        var transferHint = isSingleFile
            ? (resumeOffset > 0 ? $"正在从 {DeployPackage.FormatSize(resumeOffset)} 处续传…" : "正在接收单文件…")
            : isBatchTransfer
                ? "正在接收整批打包内容…"
                : isDirectoryTransfer
                    ? "正在接收文件夹…"
                    : "正在接收压缩包…";
        ReportStage(SlaveStage.Transferring,
            message.TotalBytes <= 0 ? 0 : Math.Clamp(resumeOffset * 100.0 / message.TotalBytes, 0, 100),
            _activeJob.RejectReason ?? transferHint);

        if (isSingleFile)
        {
            var resumeHint = resumeOffset > 0 ? $"（从 {DeployPackage.FormatSize(resumeOffset)} 处续传）" : string.Empty;
            _log.Info($"开始接收单文件：{message.FileName ?? jobId} → {singleFilePath ?? "（目标目录不可用）"}{resumeHint}");
        }
        else if (isBatchTransfer)
        {
            _log.Info($"开始接收整批打包内容：{message.FileName ?? jobId} → {batchDestination ?? "（目标目录不可用）"}");
        }
        else if (isDirectoryTransfer)
        {
            _log.Info($"开始接收文件夹：{message.FileName ?? jobId} → {directoryDestination ?? "（目标目录不可用）"}");
        }
        else
        {
            _log.Info(message.Upgrade
                ? $"开始接收主站升级包：{message.FileName ?? jobId}（{DeployPackage.FormatSize(message.TotalBytes)}）"
                : $"开始接收分发包：{message.FileName ?? jobId}（{DeployPackage.FormatSize(message.TotalBytes)}）");
        }

        return _activeJob;
    }

    /// <summary>
    /// 整批打包开始：先建立接收任务并立即回报 batchAck，
    /// 让主站能区分“从站版本不支持”与“从站拒绝/繁忙”。
    /// </summary>
    private async Task HandleBatchBeginAsync(Envelope message)
    {
        var job = BeginJob(message);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.BatchAck,
                JobId = job.JobId,
                Success = job.RejectReason is null,
                Message = job.RejectReason
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，主站会按超时处理。
        }

        // 被拒绝时主站不会再发数据，立即释放临时文件，避免残留句柄。
        if (job.RejectReason is not null)
        {
            CancelActiveJob();
        }
    }

    private async Task AppendChunkAsync(byte[] payload, CancellationToken cancellationToken)
    {
        var job = _activeJob;
        if (job is null || payload.Length == 0)
        {
            return;
        }

        if (job.RejectReason is null)
        {
            await job.Stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        job.Received += payload.Length;

        var percent = job.TotalBytes <= 0 ? 0 : Math.Clamp(job.Received * 100.0 / job.TotalBytes, 0, 100);
        ReportStage(SlaveStage.Transferring, percent,
            $"已接收 {DeployPackage.FormatSize(job.Received)} / {DeployPackage.FormatSize(job.TotalBytes)}");
    }

    private async Task CompleteJobAsync(string? jobId, CancellationToken cancellationToken)
    {
        var job = _activeJob;
        if (job is null)
        {
            return;
        }

        _activeJob = null;
        var activeId = string.IsNullOrEmpty(jobId) ? job.JobId : jobId!;

        try
        {
            await job.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await job.Stream.DisposeAsync().ConfigureAwait(false);

            if (job.RejectReason is not null)
            {
                throw new InvalidOperationException(job.RejectReason);
            }

            ReportStage(SlaveStage.Verifying, 0, "正在校验文件…");
            await SendStatusAsync(activeId, "verifying", 0, "正在校验文件…").ConfigureAwait(false);

            var actualHash = await ComputeSha256Async(job.TempPath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(job.Sha256) &&
                !string.Equals(actualHash, job.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (job.IsSingleFile)
                {
                    // 续传的分片可能来自已变化的文件：删除后让下次重试从头开始，避免反复续传坏数据。
                    TryDeleteFile(job.TempPath);
                }

                throw new InvalidDataException($"文件校验失败（期望 {job.Sha256}，实际 {actualHash}）。");
            }

            // 整批打包：压缩包内已包含各条目名称，直接解压到目标目录根下（合并覆盖，不删除已有内容）。
            if (job.IsBatchTransfer)
            {
                await SaveBatchTransferAsync(job, activeId, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 文件夹：解压到目标目录下的同名文件夹（合并覆盖，不删除已有内容）。
            if (job.IsDirectoryTransfer)
            {
                await SaveDirectoryTransferAsync(job, activeId, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 单文件：只保存文件本身，不解压、不执行任何脚本。
            if (job.IsSingleFile)
            {
                await SaveSingleFileAsync(job, activeId, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 升级包：解压到暂存目录并生成升级脚本，宿主退出后由脚本完成替换与重启。
            if (job.IsUpgrade)
            {
                await RunUpgradeAsync(job, activeId, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 主站勾选了"分发时清空目标目录"：清空推迟到此刻（接收完成且校验通过后、解压替换之前）执行，
            // 这样传输或校验失败时，从站目录里的旧文件仍然完好。
            if (job.ClearTargetOnInstall)
            {
                await ClearTargetForInstallAsync(activeId, cancellationToken).ConfigureAwait(false);
            }

            ReportStage(SlaveStage.Extracting, 0, "正在解压并替换目录…");
            await SendStatusAsync(activeId, "extracting", 0, "正在解压并替换目录…").ConfigureAwait(false);

            var lastReport = DateTime.MinValue;
            var result = await DirectoryInstaller.ApplyAsync(job.TempPath, _targetDirectory, percent =>
            {
                ReportStage(SlaveStage.Extracting, percent, $"正在解压并替换 {percent:0}%");
                if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(300))
                {
                    lastReport = DateTime.UtcNow;
                    _ = SendStatusAsync(activeId, "extracting", percent, $"正在解压并替换 {percent:0}%");
                }
            }, cancellationToken).ConfigureAwait(false);

            if (result.Success && job.ClearTargetOnInstall)
            {
                result = result with { Message = $"{result.Message}（已先清空目标目录）" };
            }

            if (result.Success)
            {
                if (!string.IsNullOrEmpty(result.Warning))
                {
                    // 备份目录删不掉（如残留文件被占用）：提示用户备份位置，避免旧数据丢失后无从找回。
                    _log.Warn(result.Warning);
                    result = result with { Message = $"{result.Message}；{result.Warning}" };
                }

                ReportStage(SlaveStage.Completed, 100, result.Message);
                _log.Success($"分发完成：{result.Message}");
            }
            else
            {
                ReportStage(SlaveStage.Failed, 0, result.Message);
                _log.Error($"分发失败：{result.Message}");
            }

            await SendResultAsync(activeId, result.Success, result.Message).ConfigureAwait(false);
            JobCompleted?.Invoke(result.Success, result.Message);
        }
        catch (OperationCanceledException)
        {
            await SendResultAsync(activeId, false, "从站处理已取消。").ConfigureAwait(false);
            ReportStage(SlaveStage.Failed, 0, "任务已取消");
            throw;
        }
        catch (Exception ex)
        {
            ReportStage(SlaveStage.Failed, 0, ex.Message);
            _log.Error($"处理分发包失败：{ex.Message}");
            await SendResultAsync(activeId, false, ex.Message).ConfigureAwait(false);
            JobCompleted?.Invoke(false, ex.Message);
        }
        finally
        {
            // 单文件失败时保留临时分片以便断点续传；目标目录无效（未写入任何数据）时直接清理。
            if (!job.IsSingleFile || (job.Received == 0 && job.RejectReason is not null))
            {
                TryDeleteFile(job.TempPath);
            }

            if (!job.IsUpgrade)
            {
                await Task.Delay(150).ConfigureAwait(false);
                if (IsConnected)
                {
                    ReportStage(SlaveStage.Waiting, 0, "等待主站指令");
                }
            }
        }
    }

    /// <summary>把已校验的文件夹压缩包解压到目标目录（合并覆盖，不删除已有内容）。</summary>
    private async Task SaveDirectoryTransferAsync(IncomingJob job, string activeId,
        CancellationToken cancellationToken)
    {
        if (job.TotalBytes > 0 && job.Received != job.TotalBytes)
        {
            throw new InvalidDataException(
                $"文件夹压缩包大小不符：期望 {job.TotalBytes} 字节，实际接收 {job.Received} 字节。");
        }

        var destination = job.DirectoryDestination
                          ?? throw new InvalidOperationException("文件夹目标目录不可用。");

        ReportStage(SlaveStage.Extracting, 0, "正在解压文件夹…");
        await SendStatusAsync(activeId, "extracting", 0, "正在解压文件夹…").ConfigureAwait(false);

        var lastReport = DateTime.MinValue;
        await Task.Run(() => FileSystemHelper.ExtractZipInto(job.TempPath, destination, percent =>
        {
            ReportStage(SlaveStage.Extracting, percent, $"正在解压文件夹 {percent:0}%");
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(300))
            {
                lastReport = DateTime.UtcNow;
                _ = SendStatusAsync(activeId, "extracting", percent, $"正在解压文件夹 {percent:0}%");
            }
        }, cancellationToken), cancellationToken).ConfigureAwait(false);

        var message = $"文件夹已保存：{destination}";
        ReportStage(SlaveStage.Completed, 100, message);
        await SendStatusAsync(activeId, "extracting", 100, message).ConfigureAwait(false);
        await SendResultAsync(activeId, true, message).ConfigureAwait(false);
        JobCompleted?.Invoke(true, message);
        _log.Success(message);
    }

    /// <summary>把已校验的整批压缩包解压到目标目录根下（各条目名称已在包内）。</summary>
    private async Task SaveBatchTransferAsync(IncomingJob job, string activeId,
        CancellationToken cancellationToken)
    {
        if (job.TotalBytes > 0 && job.Received != job.TotalBytes)
        {
            throw new InvalidDataException(
                $"批量压缩包大小不符：期望 {job.TotalBytes} 字节，实际接收 {job.Received} 字节。");
        }

        var destination = job.BatchDestination
                          ?? throw new InvalidOperationException("批量传输目标目录不可用。");

        ReportStage(SlaveStage.Extracting, 0, "正在解压批量内容…");
        await SendStatusAsync(activeId, "extracting", 0, "正在解压批量内容…").ConfigureAwait(false);

        var lastReport = DateTime.MinValue;
        await Task.Run(() => FileSystemHelper.ExtractZipInto(job.TempPath, destination, percent =>
        {
            ReportStage(SlaveStage.Extracting, percent, $"正在解压批量内容 {percent:0}%");
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(300))
            {
                lastReport = DateTime.UtcNow;
                _ = SendStatusAsync(activeId, "extracting", percent, $"正在解压批量内容 {percent:0}%");
            }
        }, cancellationToken), cancellationToken).ConfigureAwait(false);

        var message = $"批量内容已保存：{destination}";
        ReportStage(SlaveStage.Completed, 100, message);
        await SendStatusAsync(activeId, "extracting", 100, message).ConfigureAwait(false);
        await SendResultAsync(activeId, true, message).ConfigureAwait(false);
        JobCompleted?.Invoke(true, message);
        _log.Success(message);
    }

    /// <summary>把已校验的单文件保存到目标目录；不做解压、清空或脚本操作。</summary>
    private async Task SaveSingleFileAsync(IncomingJob job, string activeId, CancellationToken cancellationToken)
    {
        if (job.TotalBytes > 0 && job.Received != job.TotalBytes)
        {
            throw new InvalidDataException(
                $"文件大小不符：期望 {job.TotalBytes} 字节，实际接收 {job.Received} 字节。");
        }

        var destination = job.SingleFilePath
                          ?? throw new InvalidOperationException("单文件目标路径不可用。");
        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(directory))
        {
            throw new InvalidOperationException("无法解析单文件目标目录。");
        }

        await Task.Run(() =>
        {
            Directory.CreateDirectory(directory);
            File.Move(job.TempPath, destination, overwrite: true);
        }, cancellationToken).ConfigureAwait(false);

        var message = $"单文件已保存：{destination}";
        ReportStage(SlaveStage.Completed, 100, message);
        await SendStatusAsync(activeId, "verifying", 100, message).ConfigureAwait(false);
        await SendResultAsync(activeId, true, message).ConfigureAwait(false);
        JobCompleted?.Invoke(true, message);
        _log.Success(message);
    }

    /// <summary>
    /// 处理主站升级包：解压到暂存目录，进程内替换程序文件（运行中的 exe/DLL 通过改名腾位），
    /// 拉起新版本进程，随后上报结果并通知宿主退出。全程连接保持，成功或失败都能如实上报主站。
    /// </summary>
    private async Task RunUpgradeAsync(IncomingJob job, string activeId, CancellationToken cancellationToken)
    {
        ReportStage(SlaveStage.Extracting, 0, "正在准备升级…");
        await SendStatusAsync(activeId, "extracting", 0, "正在准备升级…").ConfigureAwait(false);

        try
        {
            var appDir = AppContext.BaseDirectory;
            var staging = Path.Combine(TempPaths.Root, "upgrade");

            if (Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, true);
                }
                catch
                {
                    // 上次残留清理失败不阻塞升级。
                }
            }

            Directory.CreateDirectory(staging);

            _log.Info("正在解压升级包…");
            await Task.Run(() => ZipFile.ExtractToDirectory(job.TempPath, staging, overwriteFiles: true),
                    cancellationToken).ConfigureAwait(false);

            var exePath = Environment.ProcessPath;
            var exeName = string.IsNullOrWhiteSpace(exePath) ? "FileDistribution.exe" : Path.GetFileName(exePath);
            if (!File.Exists(Path.Combine(staging, exeName)))
            {
                throw new InvalidDataException($"升级包内容不完整：缺少主程序 {exeName}。");
            }

            _log.Info("正在替换程序文件…");
            var failures = new List<string>();
            await Task.Run(() => ReplaceStagingIntoAppDirectory(staging, appDir, failures), cancellationToken)
                .ConfigureAwait(false);

            if (failures.Count > 0)
            {
                throw new InvalidOperationException("以下文件替换失败：" + string.Join("；", failures));
            }

            try
            {
                Directory.Delete(staging, true);
            }
            catch
            {
                // 清理失败不影响升级结果。
            }

            // 拉起新版本进程（新主程序已就位，旧进程在宿主退出前仍短暂共存）。
            // 保留原始启动参数（如控制台从站的 --auto），再追加宿主设置的恢复参数，
            // 避免升级重启后退回交互模式。
            var newExe = Path.Combine(appDir, exeName);
            var startInfo = new ProcessStartInfo(newExe)
            {
                UseShellExecute = true,
                WorkingDirectory = appDir
            };
            var restartArgs = Environment.GetCommandLineArgs()
                .Skip(1)
                .Concat(UpgradeRestartArguments)
                .Where(arg => !string.IsNullOrWhiteSpace(arg))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var arg in restartArgs)
            {
                startInfo.ArgumentList.Add(arg);
            }

            Process.Start(startInfo);
            _log.Success("升级文件替换完成，新版本进程已启动。");

            const string message = "升级文件已替换完成，从站即将重启上线。";
            ReportStage(SlaveStage.Completed, 100, "升级完成，即将重启");
            await SendResultAsync(activeId, true, message).ConfigureAwait(false);
            JobCompleted?.Invoke(true, message);

            UpgradeReady?.Invoke(newExe);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            const string prefix = "升级失败";
            ReportStage(SlaveStage.Failed, 0, $"{prefix}：{ex.Message}");
            _log.Error($"{prefix}：{ex.Message}");
            await SendResultAsync(activeId, false, $"{prefix}：{ex.Message}").ConfigureAwait(false);
            JobCompleted?.Invoke(false, $"{prefix}：{ex.Message}");
        }
    }

    /// <summary>把暂存目录内容替换进程序目录：跳过 settings.json 与 tmp；被占用的文件改名腾位后覆盖。</summary>
    private static void ReplaceStagingIntoAppDirectory(string staging, string appDir, List<string> failures)
    {
        foreach (var src in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(staging, src);
            var dest = Path.Combine(appDir, relative);
            var name = Path.GetFileName(dest);

            // 参数文件不覆盖，从站配置保留。
            if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("settings.json.tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 临时目录（收包缓存、升级暂存等）与本机控制台从站部署目录不覆盖。
            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (first.Equals("tmp", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("console", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("slaveconsole", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            try
            {
                ReplaceFile(src, dest);
            }
            catch (Exception ex)
            {
                failures.Add($"{relative}：{ex.Message}");
            }
        }
    }

    /// <summary>替换单个文件：内容相同则跳过；被占用（运行中的主程序/依赖库）时改名腾位后覆盖。</summary>
    private static void ReplaceFile(string src, string dest)
    {
        if (File.Exists(dest) && FilesEqual(src, dest))
        {
            return;
        }

        try
        {
            File.Copy(src, dest, overwrite: true);
            return;
        }
        catch (IOException)
        {
            // 目标被占用（正在运行的 exe/DLL），走改名腾位。
        }
        catch (UnauthorizedAccessException)
        {
            // 只读或权限问题，同样尝试改名腾位。
        }

        var backup = dest + ".upgrade_old";
        try
        {
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }
        }
        catch
        {
            // 上次备份删除失败不阻塞，Move 会给出真实错误。
        }

        // Windows 允许对运行中的程序文件改名（只是不允许覆盖），改名后即可写入新文件。
        File.Move(dest, backup);
        File.Copy(src, dest, overwrite: true);
    }

    /// <summary>比较两个文件内容是否完全相同。</summary>
    private static bool FilesEqual(string left, string right)
    {
        var infoLeft = new FileInfo(left);
        var infoRight = new FileInfo(right);
        if (infoLeft.Length != infoRight.Length)
        {
            return false;
        }

        using var streamLeft = infoLeft.OpenRead();
        using var streamRight = infoRight.OpenRead();
        var bufferLeft = new byte[81920];
        var bufferRight = new byte[81920];
        int readLeft;
        do
        {
            readLeft = streamLeft.Read(bufferLeft, 0, bufferLeft.Length);
            var readRight = streamRight.Read(bufferRight, 0, bufferRight.Length);
            if (readLeft != readRight ||
                !bufferLeft.AsSpan(0, readLeft).SequenceEqual(bufferRight.AsSpan(0, readRight)))
            {
                return false;
            }
        }
        while (readLeft > 0);

        return true;
    }

    private async Task SendStatusAsync(string jobId, string stage, double percent, string? message)
    {
        if (_channel is null || !IsConnected)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(new Envelope
            {
                Type = MessageTypes.Status,
                JobId = jobId,
                Stage = stage,
                Percent = Math.Clamp(percent, 0, 100),
                Message = message
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，由接收循环负责收尾。
        }
    }

    private async Task SendResultAsync(string jobId, bool success, string message)
    {
        if (_channel is null || !IsConnected)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(new Envelope
            {
                Type = MessageTypes.Result,
                JobId = jobId,
                Success = success,
                Message = message
            }).ConfigureAwait(false);
        }
        catch
        {
            // 忽略。
        }
    }

    /// <summary>
    /// 检查接收目录是否可执行，返回 null 表示可用，否则返回给用户看的问题描述。
    /// 注意：目录不存在不算问题，分发前会自动创建。
    /// </summary>
    public string? GetTargetProblem()
    {
        if (string.IsNullOrWhiteSpace(_targetDirectory))
        {
            return "从站尚未配置接收目录。";
        }

        return DirectoryInstaller.ValidateTargetDirectory(_targetDirectory);
    }

    /// <summary>把当前接收目录状态上报给主站，便于主站提示并下发默认目录。</summary>
    public async Task SendNoticeAsync(CancellationToken cancellationToken = default)
    {
        if (_channel is null || !IsConnected)
        {
            return;
        }

        var problem = GetTargetProblem();
        try
        {
            await _channel.SendAsync(new Envelope
            {
                Type = MessageTypes.Notice,
                TargetPath = _targetDirectory,
                Success = problem is null,
                Message = problem ?? "接收目录已就绪"
            }, default, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，由接收循环收尾。
        }
    }

    /// <summary>回应主站的续传探测：返回该单文件任务未完成临时分片已接收的字节数。</summary>
    private async Task HandleSingleFileProbeAsync(Envelope message)
    {
        var jobId = message.JobId ?? string.Empty;
        long offset = 0;

        try
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                var path = Path.Combine(TempPaths.EnsureSubDirectory("incoming"), jobId + ".part");
                if (File.Exists(path))
                {
                    var length = new FileInfo(path).Length;
                    if (length > 0 && (message.TotalBytes <= 0 || length <= message.TotalBytes))
                    {
                        offset = length;
                    }
                }
            }
        }
        catch
        {
            // 探测失败按 0 处理，主站会完整重发。
            offset = 0;
        }

        await SendAsync(new Envelope
        {
            Type = MessageTypes.SingleFileProbeAck,
            JobId = jobId,
            ResumeOffset = offset,
            Success = true
        }).ConfigureAwait(false);
    }

    /// <summary>处理主站的目录枚举请求；失败时返回错误说明而不是抛出异常。</summary>
    private async Task HandleFsListAsync(Envelope message)
    {
        DirectoryListing listing;
        try
        {
            listing = FileSystemHelper.List(message.TargetPath);
        }
        catch (Exception ex)
        {
            // 兜底：任何未预料的异常都转成列表错误，避免中断整个接收循环。
            listing = new DirectoryListing(false, message.TargetPath ?? string.Empty,
                Array.Empty<FileEntryDto>(), $"读取目录失败：{ex.Message}");
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(listing.Entries, ProtocolJson.Options);

        await SendAsync(new Envelope
        {
            Type = MessageTypes.FsListResult,
            JobId = message.JobId,
            TargetPath = listing.Path,
            Success = listing.Success,
            Message = listing.Error,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, payload).ConfigureAwait(false);
    }

    /// <summary>返回本机常用目录与驱动器列表；枚举失败时返回空列表而不是异常。</summary>
    private async Task HandleFsPlacesAsync(Envelope message)
    {
        IReadOnlyList<FilePlaceDto> places;
        try
        {
            places = FilePlaces.Collect();
        }
        catch
        {
            places = Array.Empty<FilePlaceDto>();
        }

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(places, ProtocolJson.Options);
            await SendAsync(new Envelope
            {
                Type = MessageTypes.FsPlacesResult,
                JobId = message.JobId,
                Success = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, payload).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，主站不再需要这份列表。
        }
    }

    /// <summary>按主站请求把本地文件/文件夹发送到主站；文件夹先压缩，发送完删除临时包。</summary>
    private async Task HandleFsPullAsync(Envelope message, CancellationToken cancellationToken)
    {
        await _pullGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);

        var jobId = string.IsNullOrWhiteSpace(message.JobId) ? Guid.NewGuid().ToString("N") : message.JobId!;
        string? tempZip = null;

        try
        {
            var sourcePath = message.TargetPath;
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                await SendUploadEndAsync(jobId, false, "未指定要发送的路径。").ConfigureAwait(false);
                return;
            }

            var source = Path.GetFullPath(sourcePath);
            var isDirectory = message.DirectoryTransfer;
            var isBatch = isDirectory && message.BatchItems is { Count: > 0 };
            string payloadPath;
            string fileName;

            if (isBatch)
            {
                // 整批下载：把多个条目打成一个压缩包，包内顶层名称即各条目名称。
                var pending = new List<(string Path, string Name, bool IsDirectory)>();
                foreach (var entry in message.BatchItems!)
                {
                    if (string.IsNullOrWhiteSpace(entry.Path))
                    {
                        await SendUploadEndAsync(jobId, false, "批量条目缺少路径。").ConfigureAwait(false);
                        return;
                    }

                    var full = Path.GetFullPath(entry.Path);
                    if (entry.IsDirectory ? !Directory.Exists(full) : !File.Exists(full))
                    {
                        await SendUploadEndAsync(jobId, false,
                            $"{(entry.IsDirectory ? "文件夹" : "文件")}不存在或不可访问：{full}").ConfigureAwait(false);
                        return;
                    }

                    pending.Add((full, entry.Name, entry.IsDirectory));
                }

                fileName = "批量内容";
                tempZip = Path.Combine(TempPaths.EnsureSubDirectory("transfer"), jobId + ".zip");
                await Task.Run(() => FileSystemHelper.CreateZipFromItems(pending, tempZip, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                payloadPath = tempZip;
            }
            else if (isDirectory)
            {
                if (!Directory.Exists(source))
                {
                    await SendUploadEndAsync(jobId, false, $"文件夹不存在或不可访问：{source}").ConfigureAwait(false);
                    return;
                }

                fileName = FileSystemHelper.SafeFileName(
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(source)), jobId);
                tempZip = Path.Combine(TempPaths.EnsureSubDirectory("transfer"), jobId + ".zip");
                await Task.Run(() => FileSystemHelper.CreateZipFromDirectory(source, tempZip, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                payloadPath = tempZip;
            }
            else
            {
                if (!File.Exists(source))
                {
                    await SendUploadEndAsync(jobId, false, $"文件不存在或不可访问：{source}").ConfigureAwait(false);
                    return;
                }

                fileName = Path.GetFileName(source);
                payloadPath = source;
            }

            var info = new FileInfo(payloadPath);
            var sha256 = await ComputeSha256Async(payloadPath, cancellationToken).ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.UploadBegin,
                JobId = jobId,
                FileName = fileName,
                TotalBytes = info.Length,
                Sha256 = sha256,
                DirectoryTransfer = isDirectory,
                BatchTransfer = isBatch,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }).ConfigureAwait(false);

            _log.Info(isBatch
                ? $"正在向主站发送整批打包内容（{message.BatchItems!.Count} 项）"
                : $"正在向主站发送{(isDirectory ? "文件夹" : "文件")}：{source}");

            var buffer = new byte[128 * 1024];
            await using (var stream = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await SendAsync(new Envelope
                    {
                        Type = MessageTypes.UploadChunk,
                        JobId = jobId
                    }, buffer.AsMemory(0, read)).ConfigureAwait(false);
                }
            }

            await SendAsync(new Envelope
            {
                Type = MessageTypes.UploadEnd,
                JobId = jobId,
                TotalBytes = info.Length,
                Success = true
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await SendUploadEndAsync(jobId, false, "发送已取消。").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error($"向主站发送文件失败：{ex.Message}");
            await SendUploadEndAsync(jobId, false, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(tempZip);
            _pullGate.Release();
        }
    }

    /// <summary>
    /// 把用户拖入本机的文件/文件夹上传给主站。
    ///
    /// 流程：从站先发 clipDropReq（带条目清单与落点坐标），
    /// 主站解析自己的落点目录后回 clipDropAcc 表示接受，
    /// 从站再把内容打包成 zip 并用既有的 UploadBegin/Chunk/End 通道发过去。
    ///
    /// 返回结果说明：Accepted 表示主站是否接受，Message 是给用户看的原因。
    /// </summary>
    public async Task<(bool Accepted, string Message)> UploadDroppedFilesAsync(
        IEnumerable<string> paths, double dropX, double dropY, CancellationToken cancellationToken = default)
    {
        if (!IsConnected || _channel is null)
        {
            return (false, "尚未连接到主站，无法传送。");
        }

        var items = RdDropTransfer.BuildItems(paths, out var skipped);
        if (items.Count == 0)
        {
            return (false, skipped.Count > 0 ? "没有可传送的内容：" + string.Join("；", skipped) : "没有可传送的内容。");
        }

        var jobId = Guid.NewGuid().ToString("N");

        // 等待主站应答：主站会回 clipDropAcc，说明它愿不愿意收、以及落在哪里。
        var acceptSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _dropAcceptSource, acceptSource);
        _pendingDropJobId = jobId;

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropRequest,
                JobId = jobId,
                DropItems = items,
                DropX = dropX,
                DropY = dropY,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }).ConfigureAwait(false);

            var accept = await acceptSource.Task
                .WaitAsync(TimeSpan.FromMinutes(2), cancellationToken)
                .ConfigureAwait(false);

            if (!accept.Accepted)
            {
                var reason = string.IsNullOrWhiteSpace(accept.Message) ? "主站拒绝接收。" : accept.Message!;
                DropUploadRejected?.Invoke(reason);
                return (false, reason);
            }

            // 主站已准备好接收，按整批打包方式发送内容。
            await SendDroppedContentAsync(jobId, items, accept.TargetPath, cancellationToken).ConfigureAwait(false);
            return (true, accept.Message ?? $"已传送到主站：{accept.TargetPath}");
        }
        catch (OperationCanceledException)
        {
            return (false, "传送已取消。");
        }
        catch (Exception ex)
        {
            _log.Warn($"向主站传送拖放内容失败：{ex.Message}");
            return (false, ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _dropAcceptSource, null, acceptSource);
            _pendingDropJobId = null;
        }
    }

    /// <summary>把拖放的条目打包成 zip 并通过既有上传通道发给主站。</summary>
    private async Task SendDroppedContentAsync(string jobId, IReadOnlyList<BatchItem> items,
        string? targetDirectory, CancellationToken cancellationToken)
    {
        await _pullGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);

        string? tempZip = null;
        try
        {
            tempZip = await RdDropTransfer.PackAsync(items, jobId, cancellationToken).ConfigureAwait(false);

            var info = new FileInfo(tempZip);
            var sha256 = await ComputeSha256Async(tempZip, cancellationToken).ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.UploadBegin,
                JobId = jobId,
                FileName = "拖放内容",
                TotalBytes = info.Length,
                Sha256 = sha256,
                DirectoryTransfer = true,
                BatchTransfer = true,
                TargetPath = targetDirectory,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }).ConfigureAwait(false);

            _log.Info($"正在向主站发送拖放内容（{items.Count} 项）");

            var buffer = new byte[128 * 1024];
            await using (var stream = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await SendAsync(new Envelope
                    {
                        Type = MessageTypes.UploadChunk,
                        JobId = jobId
                    }, buffer.AsMemory(0, read)).ConfigureAwait(false);
                }
            }

            await SendAsync(new Envelope
            {
                Type = MessageTypes.UploadEnd,
                JobId = jobId,
                TotalBytes = info.Length,
                Success = true
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await SendUploadEndAsync(jobId, false, "传送已取消。").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"向主站发送拖放内容失败：{ex.Message}");
            await SendUploadEndAsync(jobId, false, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(tempZip);
            _pullGate.Release();
        }
    }

    /// <summary>处理主站对拖放上传的应答。</summary>
    private void HandleClipDropAccept(Envelope message)
    {
        var source = Volatile.Read(ref _dropAcceptSource);
        if (source is null)
        {
            return;
        }

        // JobId 对不上时直接忽略，避免上一次任务的应答串到本次。
        if (!string.IsNullOrEmpty(_pendingDropJobId) &&
            !string.Equals(message.JobId, _pendingDropJobId, StringComparison.Ordinal))
        {
            return;
        }

        source.TrySetResult(message);
    }

    /// <summary>
    /// 处理主站的落点目录解析请求：主站把画面上的归一化坐标发过来，
    /// 从站换算成本机桌面坐标，探测那个位置上的窗口当前打开的目录并回报。
    /// </summary>
    private async Task HandleClipDropResolveAsync(Envelope message)
    {
        var jobId = message.JobId ?? string.Empty;
        var directory = ResolveDropDirectory(message.DropX, message.DropY);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropResolve,
                JobId = jobId,
                TargetPath = directory,
                Success = !string.IsNullOrEmpty(directory),
                Message = string.IsNullOrEmpty(directory)
                    ? "未能识别落点所在目录，将使用默认接收目录。"
                    : directory
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，主站会回退到默认落点。
        }
    }

    /// <summary>
    /// 解析主站拖放落点对应的目录：主站画面上的落点坐标换算到本机桌面，
    /// 再探测那个位置上的窗口当前打开的目录。探测不到时返回空串，由调用方回退默认目录。
    /// </summary>
    public string ResolveDropDirectory(double dropX, double dropY)
    {
        var (x, y) = RdDropTransfer.ToAbsolute(dropX, dropY);
        var resolved = RdDropTarget.Resolve(x, y);
        if (resolved.Success)
        {
            // 落点必须真能接收文件：探测到的目录可能是受保护的程序目录，
            // 这种目录探测得到但写不进去，回退到接收目录比传一半失败要好。
            if (!FileSystemHelper.CanWriteInto(resolved.Directory, out _))
            {
                _log.Warn($"落点目录不可写，改用接收目录：{resolved.Directory}");
                return string.Empty;
            }

            // 与接收时的目录校验保持一致：这里放行的目录，后面才不会被拒，
            // 否则会传到一半才失败，用户看到的还是"不允许替换系统目录"这种费解的提示。
            var invalid = DirectoryInstaller.ValidateTargetDirectory(resolved.Directory);
            if (invalid is not null)
            {
                _log.Warn($"落点目录不可用于接收文件，改用接收目录：{resolved.Directory}（{invalid}）");
                return string.Empty;
            }

            DropTargetResolved?.Invoke(resolved.Directory);
            return resolved.Directory;
        }

        return string.Empty;
    }

    /// <summary>回报一次失败的发送结果；连接已断开时静默忽略，避免后台任务抛出未观察异常。</summary>
    private async Task SendUploadEndAsync(string jobId, bool success, string message)
    {
        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.UploadEnd,
                JobId = jobId,
                Success = success,
                Message = message
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，主站已无法收到回报。
        }
    }

    /// <summary>
    /// 处理主站下发的接收目录：主站目录优先；校验格式、创建并实际探测可写性，
    /// 只有主站目录不可用时才回退到本程序目录下的临时目录。
    /// </summary>
    private async Task HandleSetTargetAsync(Envelope message, CancellationToken cancellationToken)
    {
        var path = PathHelper.NormalizeDirectory(message.TargetPath);
        var error = DirectoryInstaller.ValidateTargetDirectory(path);

        if (error is null)
        {
            try
            {
                Directory.CreateDirectory(path);
                if (!FileSystemHelper.CanWriteInto(path, out var writeError))
                {
                    error = writeError;
                }
            }
            catch (Exception ex)
            {
                error = $"无法创建接收目录：{ex.Message}";
            }
        }

        if (error is not null)
        {
            _log.Warn($"主站下发的接收目录不可用：{error}");

            var fallback = string.Empty;
            try
            {
                fallback = TempPaths.Root;
                if (FileSystemHelper.CanWriteInto(fallback, out var fallbackError))
                {
                    _log.Warn($"改用本机临时目录作为接收目录：{fallback}");
                    TargetDirectory = fallback;
                    TargetDirectoryChanged?.Invoke(fallback);
                }
                else
                {
                    _log.Warn($"本机临时目录也不可用：{fallbackError}，保持原接收目录。");
                    fallback = string.Empty;
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"无法使用本机临时目录作为接收目录：{ex.Message}");
                fallback = string.Empty;
            }

            await SendAsync(new Envelope
            {
                Type = MessageTypes.TargetAck,
                Success = false,
                TargetPath = fallback.Length > 0 ? fallback : path,
                Message = fallback.Length > 0
                    ? $"{error}；已回退到本机临时目录：{fallback}"
                    : error
            }).ConfigureAwait(false);
            await SendNoticeAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        TargetDirectory = path;
        _log.Success($"主站已将接收目录设置为：{path}");

        await SendAsync(new Envelope
        {
            Type = MessageTypes.TargetAck,
            Success = true,
            TargetPath = path,
            Message = $"接收目录已更新：{path}"
        }).ConfigureAwait(false);

        TargetDirectoryChanged?.Invoke(path);
        await SendNoticeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 处理主站指定的本机名称：校验后保存到名称文件，并回报结果。
    ///
    /// 名称只由主站可改，本机不提供修改入口；保存位置在程序目录之外，
    /// 因此升级替换程序目录不会把名称丢掉。
    /// </summary>
    private async Task HandleSetSlaveNameAsync(Envelope message)
    {
        var requested = message.SlaveName ?? string.Empty;
        var error = SlaveNameStore.Validate(requested);

        if (error is null)
        {
            var name = requested.Trim();
            if (!SlaveNameStore.TrySave(name, out var saveError))
            {
                error = saveError;
            }
            else
            {
                SlaveName = name;
                _log.Success($"主站已为本机指定名称：{name}");
                SlaveNameChanged?.Invoke(name);
            }
        }
        else
        {
            _log.Warn($"主站下发的名称不可用：{error}");
        }

        await SendAsync(new Envelope
        {
            Type = MessageTypes.SlaveNameAck,
            Success = error is null,
            SlaveName = SlaveName,
            Message = error ?? $"名称已保存：{SlaveName}"
        }).ConfigureAwait(false);
    }

    /// <summary>执行主站下发的前置/后置/CMD 脚本，并回报执行状态；前置/后置失败时等待主站决定（重试/继续/放弃）。</summary>
    private async Task HandleRunScriptAsync(Envelope message, CancellationToken cancellationToken)
    {
        var stage = message.Stage switch
        {
            "post" => "post",
            "cmd" => "cmd",
            _ => "pre"
        };
        var stageName = stage switch
        {
            "post" => "后置脚本",
            "cmd" => "CMD 脚本",
            _ => "前置脚本"
        };
        var script = message.ScriptContent ?? string.Empty;
        var jobId = message.JobId;

        if (string.IsNullOrWhiteSpace(script))
        {
            await SendScriptResultAsync(stage, true, $"{stageName}为空，已跳过。", jobId).ConfigureAwait(false);
            return;
        }

        if (stage == "cmd")
        {
            // 主站脚本列表下发：后台执行并回报结果，避免长时间脚本阻塞接收循环（Ping/其他指令）。
            _log.Info($"开始执行主站下发的{stageName}…");

            _ = Task.Run(async () =>
            {
                await _cmdGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var (cmdOk, cmdOutput) = await ScriptRunner.RunAsync(script, _targetDirectory, cancellationToken)
                        .ConfigureAwait(false);

                    if (cmdOk)
                    {
                        _log.Success($"主站下发的{stageName}执行成功。{cmdOutput}");
                    }
                    else
                    {
                        _log.Error($"主站下发的{stageName}执行失败：{cmdOutput}");
                    }

                    await SendScriptResultAsync(stage, cmdOk, cmdOutput, jobId).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 连接断开或任务被取消。
                }
                catch (Exception ex)
                {
                    _log.Error($"主站下发的{stageName}执行异常：{ex.Message}");
                    await SendScriptResultAsync(stage, false, $"执行异常：{ex.Message}", jobId).ConfigureAwait(false);
                }
                finally
                {
                    _cmdGate.Release();
                }
            }, CancellationToken.None);

            return;
        }

        // 前置/后置脚本：后台执行，避免脚本失败后等待主站决策（ScriptDecision）时阻塞接收循环——
        // 决策消息只能由接收循环处理，内联等待会导致死锁、只能 30 分钟超时兜底。
        _ = Task.Run(async () =>
        {
            await _cmdGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await RunDeployScriptAsync(stage, stageName, script, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 连接断开或任务被取消。
            }
            catch (Exception ex)
            {
                _log.Error($"主站下发的{stageName}执行异常：{ex.Message}");
                await SendScriptResultAsync(stage, false, $"执行异常：{ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                _cmdGate.Release();
            }
        }, CancellationToken.None);
    }

    /// <summary>前置/后置脚本的执行与决策循环（在 _cmdGate 保护的后台任务中运行）。</summary>
    private async Task RunDeployScriptAsync(string stage, string stageName, string script,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            SetDetail(stage, $"{stageName}正在执行…");
            _log.Info($"开始执行主站下发的{stageName}…");

            var (success, output) = await ScriptRunner.RunAsync(script, _targetDirectory, cancellationToken)
                .ConfigureAwait(false);

            await SendScriptResultAsync(stage, success, output).ConfigureAwait(false);
            SetDetail(stage, success ? $"{stageName}执行成功" : $"{stageName}执行失败，等待主站处理…");

            if (success)
            {
                _log.Success($"{stageName}执行成功。");
                return;
            }

            _log.Error($"{stageName}执行失败：{output}");

            var decision = await WaitScriptDecisionAsync(cancellationToken).ConfigureAwait(false);

            if (decision == "continue")
            {
                _log.Warn($"主站选择继续执行，{stageName}失败已忽略。");
                await SendScriptResultAsync(stage, true, $"{stageName}失败，主站选择继续执行。").ConfigureAwait(false);
                SetDetail(stage, $"{stageName}失败，主站选择继续");
                return;
            }

            if (decision == "abort")
            {
                _log.Warn($"主站放弃：{stageName}执行失败。");
                if (stage == "pre")
                {
                    CancelActiveJob();
                    ReportStage(SlaveStage.Failed, 0, "前置脚本失败，主站放弃分发");
                }

                await SendScriptResultAsync(stage, false, $"{stageName}执行失败，主站放弃。").ConfigureAwait(false);
                return;
            }

            _log.Info($"主站选择重新执行{stageName}。");
        }
    }

    /// <summary>
    /// 结束名称包含指定关键字的所有进程；全部结束后才继续，
    /// 失败时等待主站决定（重试/继续/放弃），执行状态回报主站。
    /// </summary>
    private async Task HandleKillProcessAsync(Envelope message, CancellationToken cancellationToken)
    {
        var pattern = message.ProcessPattern?.Trim();

        if (string.IsNullOrWhiteSpace(pattern))
        {
            await SendScriptResultAsync("kill", true, "未指定进程关键字，已跳过。").ConfigureAwait(false);
            return;
        }

        // 后台执行：结束进程失败等待主站决策时不能阻塞接收循环（与脚本处理一致，否则决策消息无法送达）。
        _ = Task.Run(async () =>
        {
            await _cmdGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await RunKillProcessAsync(pattern, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 连接断开或任务被取消。
            }
            catch (Exception ex)
            {
                _log.Error($"结束进程处理异常：{ex.Message}");
                await SendScriptResultAsync("kill", false, $"结束进程异常：{ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                _cmdGate.Release();
            }
        }, CancellationToken.None);
    }

    /// <summary>结束进程的执行与决策循环（在 _cmdGate 保护的后台任务中运行）。</summary>
    private async Task RunKillProcessAsync(string pattern, CancellationToken cancellationToken)
    {
        while (true)
        {
            SetDetail("kill", $"正在结束包含“{pattern}”的进程…");
            _log.Info($"正在结束名称包含“{pattern}”的进程…");

            var (success, output) = await KillProcessesAsync(pattern, cancellationToken).ConfigureAwait(false);

            await SendScriptResultAsync("kill", success, output).ConfigureAwait(false);
            SetDetail("kill", success ? "进程处理完成" : "结束进程失败，等待主站处理…");

            if (success)
            {
                _log.Success(output);
                return;
            }

            _log.Error(output);

            var decision = await WaitScriptDecisionAsync(cancellationToken).ConfigureAwait(false);

            if (decision == "continue")
            {
                _log.Warn("主站选择继续执行，结束进程失败已忽略。");
                await SendScriptResultAsync("kill", true, "结束进程失败，主站选择继续执行。").ConfigureAwait(false);
                return;
            }

            if (decision == "abort")
            {
                _log.Warn("主站放弃：结束进程失败。");
                CancelActiveJob();
                ReportStage(SlaveStage.Failed, 0, "结束进程失败，主站放弃分发");
                await SendScriptResultAsync("kill", false, "结束进程失败，主站放弃。").ConfigureAwait(false);
                return;
            }

            _log.Info("主站选择重新结束进程。");
        }
    }

    private static async Task<(bool Success, string Output)> KillProcessesAsync(string pattern,
        CancellationToken cancellationToken)
    {
        // 关键字可写进程名、可执行文件名（含/不含扩展名，如 Au 或 Au.exe）或完整路径，
        // 同时匹配进程名与可执行文件路径，避免因写了 .exe 后缀而匹配不到任何进程。
        var patternKeys = GetPatternKeys(pattern);

        List<Process> targets;
        try
        {
            targets = Process.GetProcesses()
                .Where(p => p.Id != Environment.ProcessId)
                .Where(p => GetProcessKeys(p).Any(key =>
                    patternKeys.Any(keyword => key.Contains(keyword, StringComparison.OrdinalIgnoreCase))))
                .ToList();
        }
        catch (Exception ex)
        {
            return (false, $"枚举进程失败：{ex.Message}");
        }

        if (targets.Count == 0)
        {
            return (true, $"未发现名称包含“{pattern}”的进程。");
        }

        var builder = new StringBuilder();
        var failed = new List<string>();

        foreach (var process in targets)
        {
            string name;
            try
            {
                name = process.ProcessName;
            }
            catch
            {
                name = $"PID {process.Id}";
            }

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                failed.Add($"{name}(PID {process.Id})：{ex.Message}");
            }
        }

        // 等待进程真正退出（最多 10 秒），避免文件仍被占用。
        foreach (var process in targets)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 已退出或等待超时，超时按失败处理。
                try
                {
                    if (!process.HasExited)
                    {
                        failed.Add($"{process.ProcessName}(PID {process.Id})：等待退出超时");
                    }
                }
                catch
                {
                    // 进程已退出。
                }
            }
        }

        var text = $"共匹配 {targets.Count} 个进程。";
        if (failed.Count > 0)
        {
            return (false, $"{text} 结束失败的进程：{string.Join("；", failed)}");
        }

        return (true, $"{text} 已全部结束。");
    }

    /// <summary>关键字的匹配形态：原样 + 去掉扩展名（如 "Au.exe" 额外生成 "Au"）。</summary>
    private static List<string> GetPatternKeys(string pattern)
    {
        var keys = new List<string> { pattern };

        var withoutExtension = Path.GetFileNameWithoutExtension(pattern);
        if (!string.IsNullOrWhiteSpace(withoutExtension) &&
            !string.Equals(withoutExtension, pattern, StringComparison.OrdinalIgnoreCase))
        {
            keys.Add(withoutExtension);
        }

        return keys;
    }

    /// <summary>单个进程的可匹配形态：进程名、可执行文件完整路径、文件名（含/不含扩展名）。</summary>
    private static IEnumerable<string> GetProcessKeys(Process process)
    {
        var keys = new List<string>();

        try
        {
            if (!string.IsNullOrEmpty(process.ProcessName))
            {
                keys.Add(process.ProcessName);
            }
        }
        catch
        {
            // 进程已退出或无权限读取名称。
        }

        try
        {
            var path = process.MainModule?.FileName;
            if (!string.IsNullOrEmpty(path))
            {
                keys.Add(path);
                keys.Add(Path.GetFileName(path));
                keys.Add(Path.GetFileNameWithoutExtension(path));
            }
        }
        catch
        {
            // 无权限访问主模块（如系统进程）时忽略。
        }

        return keys;
    }

    /// <summary>
    /// 启动主站指定的可执行文件：相对路径时基于从站接收目录解析；
    /// 一发即忘，不等待进程退出，仅回报启动是否成功。
    /// </summary>
    private async Task HandleRunProcessAsync(Envelope message)
    {
        var raw = message.ExecutablePath?.Trim();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var path = raw;
        if (!Path.IsPathRooted(path))
        {
            path = Path.GetFullPath(Path.Combine(string.IsNullOrWhiteSpace(_targetDirectory) ? "." : _targetDirectory, path));
        }

        if (!File.Exists(path))
        {
            _log.Error($"未找到主站指定的可执行文件：{path}");
            await SendProcessNoticeAsync(false, $"未找到可执行文件：{path}").ConfigureAwait(false);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                WorkingDirectory = Path.GetDirectoryName(path),
                UseShellExecute = true
            });

            _log.Success($"已启动主站指定的可执行文件：{path}");
            await SendProcessNoticeAsync(true, $"已启动可执行文件：{Path.GetFileName(path)}").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error($"启动可执行文件失败：{path}，{ex.Message}");
            await SendProcessNoticeAsync(false, $"启动可执行文件失败：{ex.Message}").ConfigureAwait(false);
        }
    }

    /// <summary>把可执行文件的启动结果以 notice 形式回报给主站。</summary>
    private async Task SendProcessNoticeAsync(bool success, string text)
    {
        if (_channel is null || !IsConnected)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(new Envelope
            {
                Type = MessageTypes.Notice,
                Success = success,
                Message = text
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，由接收循环负责收尾。
        }
    }

    /// <summary>
    /// 处理主站的清空目标目录指令：分发流程中这里只做安全校验并"登记"清空任务，
    /// 真正的清空推迟到接收完成、校验通过之后、解压替换之前执行（避免传输失败时旧文件已被删除）。
    /// 没有对应接收任务时按独立指令立即清空。
    /// </summary>
    private async Task HandleClearTargetAsync(Envelope message, CancellationToken cancellationToken)
    {
        var target = _targetDirectory;
        var problem = ValidateClearTarget(target);

        if (problem is not null)
        {
            _log.Warn($"清空目标目录已跳过：{problem}");
            // 校验失败主站必然放弃分发：立即释放已建立的分发任务（临时 zip 与文件句柄）。
            CancelActiveJob();
            ReportStage(SlaveStage.Failed, 0, "清空目标目录被拒绝，分发已放弃");
            await SendScriptResultAsync("clearTarget", false, problem, message.JobId).ConfigureAwait(false);
            return;
        }

        // 分发流程：登记清空任务，实际清空在接收完成、校验通过后执行。
        var job = _activeJob;
        if (job is not null)
        {
            if (!string.IsNullOrWhiteSpace(message.JobId) &&
                !string.Equals(job.JobId, message.JobId, StringComparison.OrdinalIgnoreCase))
            {
                // 与当前接收任务不是同一次分发：拒绝清空，避免误删正在接收的任务目录。
                _log.Warn("清空目标目录已跳过：与当前接收任务不匹配。");
                ReportStage(SlaveStage.Failed, 0, "清空目标目录与当前任务不匹配，分发已放弃");
                await SendScriptResultAsync("clearTarget", false, "清空目标目录与当前接收任务不匹配。", message.JobId)
                    .ConfigureAwait(false);
                return;
            }

            job.ClearTargetOnInstall = true;
            _log.Info("已登记清空目标目录任务（接收完成并校验通过后执行）。");
            await SendScriptResultAsync("clearTarget", true,
                "已登记清空目标目录任务，将在接收完成并校验通过后执行。", message.JobId).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(message.JobId))
        {
            // 带了任务标识却找不到对应任务：说明任务已结束或不属于本次分发，
            // 此时清空会误删刚安装好的内容，拒绝执行。
            _log.Warn("清空目标目录已跳过：未找到对应的接收任务。");
            ReportStage(SlaveStage.Failed, 0, "清空目标目录未找到对应任务，分发已放弃");
            await SendScriptResultAsync("clearTarget", false, "未找到对应的接收任务，已拒绝清空目标目录。", message.JobId)
                .ConfigureAwait(false);
            return;
        }

        // 没有对应的接收任务（例如单独下发的清空指令）：立即清空。
        if (!Directory.Exists(target))
        {
            await SendScriptResultAsync("clearTarget", true, "目标目录不存在，无需清空。", message.JobId)
                .ConfigureAwait(false);
            return;
        }

        ReportStage(SlaveStage.Extracting, 0, "正在清空目标目录…");
        _log.Info($"正在清空目标目录：{target}");

        try
        {
            await Task.Run(() => ClearDirectoryContents(target), cancellationToken).ConfigureAwait(false);
            _log.Success($"已清空目标目录：{target}");
            await SendScriptResultAsync("clearTarget", true, "已清空目标目录", message.JobId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var hint = ex is IOException or UnauthorizedAccessException
                ? "（文件可能正被运行中的程序占用，或具有只读属性；可在主站分发配置中填写「分发前结束进程」关键字，或手动关闭相关程序/去掉只读属性后重试）"
                : string.Empty;
            _log.Error($"清空目标目录失败：{ex.Message}");
            // 清空失败主站必然放弃分发：立即释放已建立的分发任务（临时 zip 与文件句柄）。
            CancelActiveJob();
            ReportStage(SlaveStage.Failed, 0, "清空目标目录失败，分发已放弃");
            await SendScriptResultAsync("clearTarget", false, $"清空目标目录失败：{ex.Message}{hint}", message.JobId)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 接收完成、校验通过后执行清空目标目录（主站勾选"分发前清空目标目录"时）。
    /// 清空失败抛出异常，由调用方按"分发失败"上报；此时目标目录可能已被部分清空。
    /// </summary>
    private async Task ClearTargetForInstallAsync(string activeId, CancellationToken cancellationToken)
    {
        var target = _targetDirectory;

        var problem = ValidateClearTarget(target);
        if (problem is not null)
        {
            throw new InvalidOperationException($"清空目标目录被拒绝：{problem}");
        }

        if (!Directory.Exists(target))
        {
            _log.Info("目标目录不存在，无需清空。");
            return;
        }

        ReportStage(SlaveStage.Extracting, 0, "正在清空目标目录…");
        await SendStatusAsync(activeId, "extracting", 0, "正在清空目标目录…").ConfigureAwait(false);
        _log.Info($"正在清空目标目录：{target}");

        try
        {
            await Task.Run(() => ClearDirectoryContents(target), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var hint = ex is IOException or UnauthorizedAccessException
                ? "（文件可能正被运行中的程序占用，或具有只读属性；可在主站分发配置中填写「分发前结束进程」关键字，或手动关闭相关程序/去掉只读属性后重试）"
                : string.Empty;
            _log.Error($"清空目标目录失败：{ex.Message}");
            throw new IOException($"清空目标目录失败：{ex.Message}{hint}", ex);
        }

        _log.Success($"已清空目标目录：{target}");
    }

    /// <summary>
    /// 清空前的安全校验：只允许清空驱动器根目录之下、层级至少 1 级的目录；
    /// 驱动器根目录（如 C:\）一律拒绝。返回 null 表示通过，否则返回拒绝原因。
    /// </summary>
    private static string? ValidateClearTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return "从站尚未配置接收目录。";
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        }
        catch
        {
            return $"接收目录路径无效：{target}";
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return $"接收目录路径无效：{target}";
        }

        if (string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
        {
            return "目标目录是驱动器根目录，为安全起见拒绝清空。";
        }

        var depth = full[root.Length..]
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length;
        if (depth < 1)
        {
            return "目标目录层级不足，为安全起见拒绝清空。";
        }

        return null;
    }

    /// <summary>
    /// 删除目录下的全部内容（子目录与文件），保留目录本身，不影响其上级目录。
    /// 只读/隐藏/系统属性会令删除被拒绝（Access denied），删除前先重置为 Normal；
    /// 文件被短暂占用（如杀毒软件扫描）时自动重试几次。
    /// </summary>
    private static void ClearDirectoryContents(string target)
    {
        // 先删全部文件再删目录，避免 Directory.Delete(recursive) 在只读文件上直接中断。
        foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
        {
            RetryDelete(() =>
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            });
        }

        foreach (var directory in Directory.EnumerateDirectories(target))
        {
            RetryDelete(() =>
            {
                // 重试时目录可能已被上一次部分删除，跳过即可。
                if (!Directory.Exists(directory))
                {
                    return;
                }

                try
                {
                    File.SetAttributes(directory, FileAttributes.Normal);
                }
                catch
                {
                    // 属性读取/设置失败不阻塞删除，保留原始异常。
                }

                Directory.Delete(directory, recursive: true);
            });
        }
    }

    /// <summary>删除操作失败（文件被短暂占用等）时稍候重试，仍失败则抛出最后一次的原始异常。</summary>
    private static void RetryDelete(Action delete, int maxAttempts = 3)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < maxAttempts - 1)
            {
                Thread.Sleep(150);
            }
        }
    }

    private async Task SendScriptResultAsync(string stage, bool success, string output, string? jobId = null)
    {
        if (_channel is null || !IsConnected)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(new Envelope
            {
                Type = MessageTypes.ScriptResult,
                Stage = stage,
                // 回传请求的 JobId：主站据此把结果交给对应的等待方，避免多条脚本并发时串台。
                JobId = jobId,
                Success = success,
                Message = output
            }).ConfigureAwait(false);
        }
        catch
        {
            // 连接已断开，由接收循环负责收尾。
        }
    }

    private async Task<string> WaitScriptDecisionAsync(CancellationToken cancellationToken)
    {
        var source = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _scriptDecisionSource, source);

        try
        {
            // 主站长时间不决定时按放弃处理，避免永久挂起。
            var decision = await source.Task.WaitAsync(TimeSpan.FromMinutes(30), cancellationToken)
                .ConfigureAwait(false);
            return decision ?? "abort";
        }
        catch (TimeoutException)
        {
            return "abort";
        }
        finally
        {
            Interlocked.Exchange(ref _scriptDecisionSource, null);
        }
    }

    private void HandleScriptDecision(Envelope message)
    {
        var source = Interlocked.CompareExchange(ref _scriptDecisionSource, null, null);
        source?.TrySetResult(message.Decision ?? "abort");
    }

    /// <summary>更新界面上的任务说明（复用当前阶段，仅刷新文案）。</summary>
    private void SetDetail(string stage, string detail)
        => ReportStage(stage == "post" ? SlaveStage.Completed : SlaveStage.Transferring,
            stage == "post" ? 100 : 0, detail);

    private async Task SendAsync(Envelope message, ReadOnlyMemory<byte> payload = default)
    {
        if (_channel is null)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(message, payload).ConfigureAwait(false);
        }
        catch
        {
            // 忽略发送失败。
        }
    }

    private void ReportStage(SlaveStage stage, double percent, string? detail)
        => StageChanged?.Invoke(stage, Math.Clamp(percent, 0, 100), detail);

    private void CancelActiveJob(bool keepPartial = false)
    {
        var job = _activeJob;
        if (job is null)
        {
            return;
        }

        _activeJob = null;
        try
        {
            job.Stream.Dispose();
        }
        catch
        {
            // 忽略。
        }

        // 单文件断线/退出时保留已收到的分片，供下次重试断点续传。
        if (!keepPartial || !job.IsSingleFile)
        {
            TryDeleteFile(job.TempPath);
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略。
        }
    }

    public void Disconnect()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        CloseTransport();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Disconnect();

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
        }

        // 先停掉推流并等待其退出，再释放采集器缓存的位图与编码器资源。
        if (_rdTask is not null)
        {
            try
            {
                await _rdTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
        }

        _rdCapture.Dispose();

        _cts?.Dispose();
        CancelActiveJob(keepPartial: true);
    }

    private sealed class IncomingJob
    {
        public IncomingJob(string jobId, string tempPath, FileStream stream)
        {
            JobId = jobId;
            TempPath = tempPath;
            Stream = stream;
        }

        public string JobId { get; }

        public string TempPath { get; }

        public FileStream Stream { get; }

        public long TotalBytes { get; init; }

        public long Received { get; set; }

        public string? Sha256 { get; init; }

        public string? RejectReason { get; init; }

        /// <summary>true 表示这是主站升级包（deployBegin.Upgrade = true）。</summary>
        public bool IsUpgrade { get; init; }

        /// <summary>true 表示这是单文件传输（deployBegin.SingleFile = true）。</summary>
        public bool IsSingleFile { get; init; }

        /// <summary>true 表示这是文件夹传输（deployBegin.DirectoryTransfer = true）。</summary>
        public bool IsDirectoryTransfer { get; init; }

        /// <summary>true 表示这是整批打包传输（batchBegin.BatchTransfer = true）。</summary>
        public bool IsBatchTransfer { get; init; }

        /// <summary>单文件传输时校验后的最终保存路径。</summary>
        public string? SingleFilePath { get; init; }

        /// <summary>文件夹传输时解压到的最终文件夹路径。</summary>
        public string? DirectoryDestination { get; init; }

        /// <summary>整批打包传输时解压到的目标目录（根）。</summary>
        public string? BatchDestination { get; init; }

        /// <summary>
        /// true 表示主站要求"接收完成后清空目标目录"：清空动作在接收完成、校验通过后执行，
        /// 而不是收到指令时立即清空（传输失败时旧文件仍然完好）。
        /// </summary>
        public bool ClearTargetOnInstall { get; set; }
    }
}
