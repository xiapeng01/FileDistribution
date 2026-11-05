using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Master;
using FileDistribution.Core.Protocol;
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
    private string _targetDirectory = string.Empty;
    private string _clientName = Environment.MachineName;
    private int _disposed;

    public SlaveAgent(LogService log)
    {
        _log = log;
        ClientId = Guid.NewGuid().ToString("N");
    }

    public string ClientId { get; }

    /// <summary>客户端类型标识，随握手上报主站：gui（图形界面，默认）/ console（控制台）。</summary>
    public string ClientType { get; set; } = "gui";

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

    private TaskCompletionSource<string?>? _scriptDecisionSource;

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
            await channel.SendAsync(new Envelope
            {
                Type = MessageTypes.Hello,
                ClientId = ClientId,
                ClientName = _clientName,
                MachineName = Environment.MachineName,
                AppVersion = BuildInfo.Version,
                ClientType = ClientType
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
            _tcpClient = client;
            _quicSession = session;
            _channel = channel;
            _cts = new CancellationTokenSource();
            IsConnected = true;

            _loopTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
            Connected?.Invoke(this);
            _ = SendNoticeAsync();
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
            CancelActiveJob();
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

            case MessageTypes.SetTarget:
                await HandleSetTargetAsync(message, cancellationToken).ConfigureAwait(false);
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

            case MessageTypes.Kick:
                WasKicked = true;
                _log.Warn(message.Message ?? "主站已将本机从分发列表移除。");
                return false;

            default:
                return true;
        }
    }

    private void BeginJob(Envelope message)
    {
        CancelActiveJob();

        var jobId = string.IsNullOrWhiteSpace(message.JobId) ? Guid.NewGuid().ToString("N") : message.JobId!;
        var directory = TempPaths.EnsureSubDirectory("incoming");
        var tempPath = Path.Combine(directory, jobId + ".zip");

        var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        _activeJob = new IncomingJob(jobId, tempPath, stream)
        {
            TotalBytes = message.TotalBytes,
            Sha256 = message.Sha256,
            IsUpgrade = message.Upgrade,
            // 升级包不依赖接收目录有效性
            RejectReason = message.Upgrade ? null : GetTargetProblem()
        };

        ReportStage(SlaveStage.Transferring, 0,
            _activeJob.RejectReason ?? "正在接收压缩包…");

        _log.Info(message.Upgrade
            ? $"开始接收主站升级包：{message.FileName ?? jobId}（{DeployPackage.FormatSize(message.TotalBytes)}）"
            : $"开始接收分发包：{message.FileName ?? jobId}（{DeployPackage.FormatSize(message.TotalBytes)}）");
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

            ReportStage(SlaveStage.Extracting, 0, "正在校验压缩包…");
            await SendStatusAsync(activeId, "verifying", 0, "正在校验压缩包…").ConfigureAwait(false);

            var actualHash = await ComputeSha256Async(job.TempPath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(job.Sha256) &&
                !string.Equals(actualHash, job.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包校验失败（期望 {job.Sha256}，实际 {actualHash}）。");
            }

            // 升级包：解压到暂存目录并生成升级脚本，宿主退出后由脚本完成替换与重启。
            if (job.IsUpgrade)
            {
                await RunUpgradeAsync(job, activeId, cancellationToken).ConfigureAwait(false);
                return;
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

            if (result.Success)
            {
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
            TryDeleteFile(job.TempPath);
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
            var newExe = Path.Combine(appDir, exeName);
            Process.Start(new ProcessStartInfo(newExe)
            {
                UseShellExecute = true,
                WorkingDirectory = appDir
            });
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

    /// <summary>处理主站下发的接收目录：校验、创建、保存并回报结果。</summary>
    private async Task HandleSetTargetAsync(Envelope message, CancellationToken cancellationToken)
    {
        var path = PathHelper.NormalizeDirectory(message.TargetPath);
        var error = DirectoryInstaller.ValidateTargetDirectory(path);

        if (error is null)
        {
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex)
            {
                error = $"无法创建接收目录：{ex.Message}";
            }
        }

        if (error is not null)
        {
            _log.Warn($"主站下发的接收目录不可用：{error}");
            await SendAsync(new Envelope
            {
                Type = MessageTypes.TargetAck,
                Success = false,
                TargetPath = path,
                Message = error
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

        if (string.IsNullOrWhiteSpace(script))
        {
            await SendScriptResultAsync(stage, true, $"{stageName}为空，已跳过。").ConfigureAwait(false);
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

                    await SendScriptResultAsync(stage, cmdOk, cmdOutput).ConfigureAwait(false);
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

    /// <summary>处理主站的清空目标目录指令（分发选项开启时，在前置脚本结束后、发送压缩包前执行）。</summary>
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
            await SendScriptResultAsync("clearTarget", false, problem).ConfigureAwait(false);
            return;
        }

        if (!Directory.Exists(target))
        {
            await SendScriptResultAsync("clearTarget", true, "目标目录不存在，无需清空。").ConfigureAwait(false);
            return;
        }

        ReportStage(SlaveStage.Extracting, 0, "正在清空目标目录…");
        _log.Info($"正在清空目标目录：{target}");

        try
        {
            await Task.Run(() => ClearDirectoryContents(target), cancellationToken).ConfigureAwait(false);
            _log.Success($"已清空目标目录：{target}");
            await SendScriptResultAsync("clearTarget", true, "已清空目标目录").ConfigureAwait(false);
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
            await SendScriptResultAsync("clearTarget", false, $"清空目标目录失败：{ex.Message}{hint}").ConfigureAwait(false);
        }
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

    private async Task SendScriptResultAsync(string stage, bool success, string output)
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

    private async Task SendAsync(Envelope message)
    {
        if (_channel is null)
        {
            return;
        }

        try
        {
            await _channel.SendAsync(message).ConfigureAwait(false);
        }
        catch
        {
            // 忽略发送失败。
        }
    }

    private void ReportStage(SlaveStage stage, double percent, string? detail)
        => StageChanged?.Invoke(stage, Math.Clamp(percent, 0, 100), detail);

    private void CancelActiveJob()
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

        TryDeleteFile(job.TempPath);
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

        _cts?.Dispose();
        CancelActiveJob();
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
    }
}
