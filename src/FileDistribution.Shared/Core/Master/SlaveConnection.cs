using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Files;
using FileDistribution.Core.Identity;
using FileDistribution.Core.Protocol;

namespace FileDistribution.Core.Master;

public enum SlaveStage
{
    /// <summary>等待命令</summary>
    Waiting,

    /// <summary>传输中</summary>
    Transferring,

    /// <summary>校验/保存中（单文件传输与压缩包校验共用）</summary>
    Verifying,

    /// <summary>校验/解压中</summary>
    Extracting,

    /// <summary>成功完成</summary>
    Completed,

    /// <summary>发生异常</summary>
    Failed,

    /// <summary>连接已断开</summary>
    Offline
}

/// <summary>主站侧的一个从站会话，同时作为界面绑定模型。</summary>
public sealed class SlaveConnection : ObservableObject, IAsyncDisposable
{
    private readonly Action _abortTransport;
    private readonly FrameChannel _channel;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _deployLock = new(1, 1);
    private TaskCompletionSource<Envelope>? _resultSource;
    private TaskCompletionSource<Envelope>? _targetAckSource;
    private TaskCompletionSource<Envelope>? _nameAckSource;
    private TaskCompletionSource<Envelope>? _probeSource;
    private TaskCompletionSource<Envelope>? _batchAckSource;
    private TaskCompletionSource<IReadOnlyList<FilePlaceDto>>? _placesSource;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _scriptResultSources = new(StringComparer.Ordinal);

    /// <summary>
    /// CMD 脚本（stage="cmd"）的等待队列：按下发顺序排队，
    /// 新从站按 JobId 精确匹配，旧从站不回报 JobId 时按先进先出顺序取走最早的一条。
    /// 这样批量（一发即忘）与等待型脚本不会互相取走对方的结果。
    /// </summary>
    private readonly object _cmdWaiterLock = new();
    private readonly List<(string Id, TaskCompletionSource<Envelope>? Source)> _cmdWaiters = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DirectoryListing>> _listingSources = new(StringComparer.Ordinal);
    private PullReceiveContext? _pullContext;

    /// <summary>
    /// 落点目录解析结果回调：主站收到从站的拖放请求时，
    /// 用它把"从站拖到了主站画面的哪个位置"换算成主站上的目录。
    /// 返回空串表示探测不到，主站回退到默认落点目录。
    /// </summary>
    public Func<double, double, string>? DropDirectoryResolver { get; set; }

    /// <summary>探测到的落点目录不可用时的原因（用于提示用户已回退到默认目录）。</summary>
    private string? _dropTargetProbeError;

    /// <summary>等待从站对落点目录解析请求的应答。</summary>
    private TaskCompletionSource<Envelope>? _dropResolveSource;
    private SlaveStage _stage = SlaveStage.Waiting;
    private double _progress;
    private string _detail = "已连接，等待主站指令";
    private string? _errorMessage;
    private string? _currentJobId;
    private DateTime? _lastResultAt;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;
    private string _remoteTargetDirectory = string.Empty;
    private bool _needsTarget;
    private string? _slaveName;

    public SlaveConnection(FrameChannel channel, Envelope hello, string remoteAddress, Action abortTransport)
    {
        _abortTransport = abortTransport;
        _channel = channel;
        Id = string.IsNullOrWhiteSpace(hello.ClientId) ? Guid.NewGuid().ToString("N") : hello.ClientId!;
        Name = string.IsNullOrWhiteSpace(hello.ClientName) ? hello.MachineName ?? "未知从站" : hello.ClientName!;
        MachineName = hello.MachineName ?? string.Empty;
        AppVersion = hello.AppVersion ?? string.Empty;
        ClientType = string.IsNullOrWhiteSpace(hello.ClientType) ? "gui" : hello.ClientType!;
        RemoteAddress = remoteAddress;
        ConnectedAt = DateTime.Now;

        // 从站上报的设备名（主站此前指定的）：握手时一并带来，直接显示。
        SlaveName = string.IsNullOrWhiteSpace(hello.SlaveName) ? null : hello.SlaveName!.Trim();
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>
    /// 主站为该从站指定的名称（设备名）；为空表示主站尚未命名。
    /// 该名称由从站保存，升级后依然保留。
    /// </summary>
    public string? SlaveName
    {
        get => _slaveName;
        private set
        {
            if (SetProperty(ref _slaveName, value))
            {
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(HasSlaveName));
            }
        }
    }

    /// <summary>界面上显示的名称：优先用主站指定的设备名，没有则用从站自己的客户端名。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(SlaveName) ? Name : SlaveName!;

    /// <summary>是否已有主站指定的名称（用于在界面上额外显示机器名）。</summary>
    public bool HasSlaveName => !string.IsNullOrWhiteSpace(SlaveName);

    public string MachineName { get; }

    public string RemoteAddress { get; }

    public string AppVersion { get; }

    /// <summary>客户端类型：gui（图形界面）/ console（控制台）。</summary>
    public string ClientType { get; }

    /// <summary>是否为控制台客户端。</summary>
    public bool IsConsoleClient => string.Equals(ClientType, "console", StringComparison.OrdinalIgnoreCase);

    /// <summary>主站自身版本号。</summary>
    private static Version MasterVersion =>
        Version.TryParse(BuildInfo.Version, out var version) ? version : new Version(1, 0, 0);

    /// <summary>
    /// 主站目录下 Console 子目录内的控制台从站版本（由主站界面扫描后设置；
    /// null 表示没有可用的控制台升级包，控制台从站不显示升级按钮）。
    /// </summary>
    public static Version? ConsoleTargetVersion { get; set; }

    /// <summary>该从站对应的升级目标版本文本（控制台 → Console 目录版本，GUI → 主站版本）。</summary>
    public string TargetVersionText => IsConsoleClient
        ? ConsoleTargetVersion?.ToString() ?? "无"
        : BuildInfo.Version;

    /// <summary>从站版本低于对应升级包版本（GUI → 主站版本，控制台 → Console 目录版本）时为 true，主站界面据此显示升级按钮。</summary>
    public bool NeedsUpgrade
    {
        get
        {
            Version? target = IsConsoleClient ? ConsoleTargetVersion : MasterVersion;
            if (target is null || string.IsNullOrWhiteSpace(AppVersion))
            {
                return false;
            }

            return !Version.TryParse(AppVersion, out var slave) || slave < target;
        }
    }

    /// <summary>升级按钮的悬停提示。</summary>
    public string UpgradeHint => NeedsUpgrade
        ? $"从站版本 {AppVersion} 低于升级包版本 {TargetVersionText}，点击强制升级（从站将自动重启）"
        : "版本一致，无需升级";

    public DateTime ConnectedAt { get; }

    public SlaveStage Stage
    {
        get => _stage;
        private set
        {
            if (SetProperty(ref _stage, value))
            {
                OnPropertyChanged(nameof(StageText));
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAcceptJob));
                OnPropertyChanged(nameof(CanRetry));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
            {
                OnPropertyChanged(nameof(ProgressText));
            }
        }
    }

    public string Detail
    {
        get => _detail;
        internal set => SetProperty(ref _detail, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>从站当前的接收目录（由从站上报）。</summary>
    public string RemoteTargetDirectory
    {
        get => _remoteTargetDirectory;
        private set
        {
            if (SetProperty(ref _remoteTargetDirectory, value))
            {
                OnPropertyChanged(nameof(TargetDisplay));
            }
        }
    }

    public string TargetDisplay => string.IsNullOrWhiteSpace(RemoteTargetDirectory)
        ? "接收目录未设置"
        : RemoteTargetDirectory;

    /// <summary>从站上报的目录状态（仅供参考；主站默认目录每次连接都会下发，不再依赖此标志）。</summary>
    public bool NeedsTarget
    {
        get => _needsTarget;
        private set => SetProperty(ref _needsTarget, value);
    }

    public string? CurrentJobId
    {
        get => _currentJobId;
        private set
        {
            if (SetProperty(ref _currentJobId, value))
            {
                OnPropertyChanged(nameof(JobShortText));
            }
        }
    }

    public DateTime? LastResultAt
    {
        get => _lastResultAt;
        private set
        {
            if (SetProperty(ref _lastResultAt, value))
            {
                OnPropertyChanged(nameof(LastResultText));
            }
        }
    }

    public bool IsBusy => Stage is SlaveStage.Transferring or SlaveStage.Verifying or SlaveStage.Extracting;

    public bool CanAcceptJob => Stage is SlaveStage.Waiting or SlaveStage.Completed or SlaveStage.Failed;

    /// <summary>
    /// 最近一次任务失败时才需要重试：主站界面据此只在必要时显示「重试」按钮，
    /// 避免每台从站后面都挂一排用不上的按钮。
    /// </summary>
    public bool CanRetry => Stage is SlaveStage.Failed;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public string StageText => Stage switch
    {
        SlaveStage.Waiting => "等待命令",
        SlaveStage.Transferring => "传输中",
        SlaveStage.Verifying => "校验中",
        SlaveStage.Extracting => "解压中",
        SlaveStage.Completed => "已完成",
        SlaveStage.Failed => "异常",
        _ => "已断开"
    };

    public string ProgressText => $"{Progress:0}%";

    public string JobShortText => string.IsNullOrEmpty(CurrentJobId) ? "—" : CurrentJobId![..Math.Min(8, CurrentJobId.Length)];

    public string LastResultText => LastResultAt is null ? "—" : LastResultAt.Value.ToString("HH:mm:ss");

    public string HeaderText => $"{Name}  ·  {RemoteAddress}";

    internal Task SendAsync(Envelope message, ReadOnlyMemory<byte> payload = default, CancellationToken cancellationToken = default)
        => _channel.SendAsync(message, payload, cancellationToken);

    /// <summary>按 128KB 分块发送文件内容，并把发送进度更新到界面；startOffset 表示从该字节处续传。</summary>
    private async Task SendChunksAsync(string jobId, string filePath, long totalBytes, string label,
        CancellationToken token, long startOffset = 0, IProgress<FileTransferProgress>? progress = null)
    {
        var buffer = new byte[128 * 1024];
        var lastPercent = -1.0;
        long sent = 0;

        await using (var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                         128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (startOffset > 0)
            {
                sent = Math.Min(startOffset, file.Length);
                file.Seek(sent, SeekOrigin.Begin);
            }

            int read;
            while ((read = await file.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await SendAsync(new Envelope
                {
                    Type = MessageTypes.DeployChunk,
                    JobId = jobId
                }, buffer.AsMemory(0, read), token).ConfigureAwait(false);

                sent += read;
                var percent = totalBytes <= 0 ? 100 : sent * 100.0 / totalBytes;
                Progress = Math.Clamp(percent, 0, 99.5);
                Detail = $"{label} {DeployPackage.FormatSize(sent)} / {DeployPackage.FormatSize(totalBytes)}";

                if (progress is not null)
                {
                    var rounded = Math.Floor(percent);
                    if (rounded != lastPercent)
                    {
                        lastPercent = rounded;
                        progress.Report(new FileTransferProgress(Math.Clamp(percent, 0, 100), Detail));
                    }
                }
            }
        }
    }

    /// <summary>把整个压缩包分块发送给从站，并等待从站回报最终结果。</summary>
    public async Task DeployAsync(DeployPackage package, string? killPattern = null, string? preScript = null,
        string? postScript = null, string? postExecutable = null,
        Func<string, string, string, string>? scriptGate = null, bool clearTargetBeforeDeploy = false,
        CancellationToken cancellationToken = default)
    {
        if (!_deployLock.Wait(0))
        {
            Detail = "已有分发任务正在执行，本次跳过";
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        var resultSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _resultSource, resultSource);

        try
        {
            ErrorMessage = null;
            CurrentJobId = package.JobId;
            Stage = SlaveStage.Transferring;
            Progress = 0;
            Detail = "正在发送压缩包…";
            LastResultAt = null;

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployBegin,
                JobId = package.JobId,
                FileName = package.FileName,
                TotalBytes = package.TotalBytes,
                Sha256 = package.Sha256,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            // 结束进程：在分发前结束包含指定关键字的进程，失败时由用户决定重试/继续/放弃。
            if (!string.IsNullOrWhiteSpace(killPattern) && scriptGate is not null)
            {
                var killOk = await RunScriptGateAsync(package.JobId, "kill", string.Empty, scriptGate, token,
                    killPattern).ConfigureAwait(false);

                if (!killOk)
                {
                    Stage = SlaveStage.Failed;
                    Detail = "结束进程失败，已放弃分发";
                    LastResultAt = DateTime.Now;
                    return;
                }
            }

            // 前置脚本：在从站接收压缩包前执行，失败时由用户决定重试/继续/放弃。
            if (!string.IsNullOrWhiteSpace(preScript) && scriptGate is not null)
            {
                var preOk = await RunScriptGateAsync(package.JobId, "pre", preScript, scriptGate, token)
                    .ConfigureAwait(false);

                if (!preOk)
                {
                    Stage = SlaveStage.Failed;
                    Detail = "前置脚本失败，已放弃分发";
                    LastResultAt = DateTime.Now;
                    return;
                }

                Detail = "前置脚本已执行，正在发送压缩包…";
            }

            // 清空目标目录（可选）：这里只是把"清空"登记到本次分发任务上，
            // 从站会在接收完成且校验通过之后、解压替换之前真正清空，避免传输失败时旧文件已被删除。
            if (clearTargetBeforeDeploy)
            {
                var clearOk = await RunClearTargetAsync(package.JobId, token).ConfigureAwait(false);

                if (!clearOk)
                {
                    Stage = SlaveStage.Failed;
                    Detail = "清空目标目录失败，已放弃分发";
                    LastResultAt = DateTime.Now;
                    return;
                }

                Detail = "已登记清空目标目录（从站接收完成并校验通过后执行），正在发送压缩包…";
            }

            await SendChunksAsync(package.JobId, package.ZipPath, package.TotalBytes, "已发送", token)
                .ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployEnd,
                JobId = package.JobId,
                TotalBytes = package.TotalBytes
            }, default, token).ConfigureAwait(false);

            Progress = 100;
            Stage = SlaveStage.Extracting;
            Detail = "从站正在校验并解压…";

            var result = await resultSource.Task
                .WaitAsync(TimeSpan.FromMinutes(60), token)
                .ConfigureAwait(false);

            LastResultAt = DateTime.Now;
            var message = string.IsNullOrWhiteSpace(result.Message) ? "分发完成" : result.Message!;

            if (result.Success)
            {
                // 后置脚本：替换成功后执行，失败时同样可重试/继续/放弃。
                if (!string.IsNullOrWhiteSpace(postScript) && scriptGate is not null)
                {
                    var postOk = await RunScriptGateAsync(package.JobId, "post", postScript, scriptGate, token)
                        .ConfigureAwait(false);

                    if (!postOk)
                    {
                        Stage = SlaveStage.Failed;
                        Detail = "后置脚本失败，用户放弃";
                        ErrorMessage = "文件已替换，但后置脚本执行失败，用户选择放弃。";
                        LastResultAt = DateTime.Now;
                        return;
                    }

                    message = $"{message}（后置脚本已执行）";
                }

                Stage = SlaveStage.Completed;
                Progress = 100;
                Detail = message;

                // 一发即忘：通知从站启动主站指定的可执行文件，不等待启动结果。
                if (!string.IsNullOrWhiteSpace(postExecutable))
                {
                    await SendAsync(new Envelope
                    {
                        Type = MessageTypes.RunProcess,
                        JobId = package.JobId,
                        ExecutablePath = postExecutable,
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    }, default, token).ConfigureAwait(false);
                }
            }
            else
            {
                Stage = SlaveStage.Failed;
                Detail = "从站报告失败";
                ErrorMessage = message;
            }
        }
        catch (OperationCanceledException)
        {
            Stage = SlaveStage.Failed;
            Detail = "分发已中断";
            ErrorMessage = "分发被取消或连接已断开。";
            LastResultAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            Stage = SlaveStage.Failed;
            Detail = "发送过程中发生异常";
            ErrorMessage = ex.Message;
            LastResultAt = DateTime.Now;
        }
        finally
        {
            Interlocked.Exchange(ref _resultSource, null);
            try
            {
                _deployLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // 断线时 DisposeAsync 抢先释放了信号量，无需再释放。
            }
        }
    }

    /// <summary>
    /// 向 GUI 从站下发主站升级包：复用分发通道（deployBegin/chunk/deployEnd，Upgrade = true），
    /// 从站接收校验通过后会自行退出、替换文件并重启上线。
    /// </summary>
    public async Task SendUpgradeAsync(DeployPackage package, CancellationToken cancellationToken = default)
    {
        if (!_deployLock.Wait(0))
        {
            Detail = "已有分发任务正在执行，本次跳过";
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        var resultSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _resultSource, resultSource);

        try
        {
            ErrorMessage = null;
            CurrentJobId = package.JobId;
            Stage = SlaveStage.Transferring;
            Progress = 0;
            Detail = "正在发送升级包…";
            LastResultAt = null;

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployBegin,
                JobId = package.JobId,
                FileName = package.FileName,
                TotalBytes = package.TotalBytes,
                Sha256 = package.Sha256,
                Upgrade = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            await SendChunksAsync(package.JobId, package.ZipPath, package.TotalBytes, "升级包已发送", token)
                .ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployEnd,
                JobId = package.JobId,
                TotalBytes = package.TotalBytes
            }, default, token).ConfigureAwait(false);

            Progress = 100;
            Stage = SlaveStage.Extracting;
            Detail = "从站正在校验升级包…";

            var result = await resultSource.Task
                .WaitAsync(TimeSpan.FromMinutes(10), token)
                .ConfigureAwait(false);

            LastResultAt = DateTime.Now;

            if (result.Success)
            {
                Stage = SlaveStage.Completed;
                Detail = "升级已下发，等待从站升级重启上线";
                ErrorMessage = null;
            }
            else
            {
                Stage = SlaveStage.Failed;
                Detail = "从站升级失败";
                ErrorMessage = result.Message ?? "从站升级失败。";
            }
        }
        catch (OperationCanceledException)
        {
            Stage = SlaveStage.Failed;
            Detail = "升级已中断";
            ErrorMessage = "升级被取消或连接已断开。";
            LastResultAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            Stage = SlaveStage.Failed;
            Detail = "发送升级包时发生异常";
            ErrorMessage = ex.Message;
            LastResultAt = DateTime.Now;
        }
        finally
        {
            Interlocked.Exchange(ref _resultSource, null);
            try
            {
                _deployLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // 断线时 DisposeAsync 抢先释放了信号量。
            }
        }
    }

    /// <summary>
    /// 单纯传送一个文件到从站：复用部署分块通道，但不走打包解压与任何前置/后置脚本。
    /// 目标目录由主站指定；为空时从站使用自己的接收目录。
    /// </summary>
    public async Task<(bool Ok, string Message)> SendSingleFileAsync(SingleFileRequest request,
        CancellationToken cancellationToken = default, IProgress<FileTransferProgress>? progress = null)
    {
        if (!_deployLock.Wait(0))
        {
            Detail = "已有传输任务正在执行，本次跳过";
            return (false, "该从站正在执行其他传输任务，请稍后再试。");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        var resultSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _resultSource, resultSource);

        try
        {
            ErrorMessage = null;
            CurrentJobId = request.JobId;
            Stage = SlaveStage.Transferring;
            Progress = 0;
            Detail = $"正在发送单文件 {request.FileName}…";
            LastResultAt = null;

            // 重试时先询问从站已收到多少字节，能从断点继续就不重发整个文件。
            var resumeOffset = 0L;
            if (request.AttemptResume)
            {
                Detail = "正在检查断点…";
                resumeOffset = await ProbeResumeOffsetAsync(request, token).ConfigureAwait(false);
            }

            if (resumeOffset > 0)
            {
                Progress = request.TotalBytes <= 0
                    ? 0
                    : Math.Clamp(resumeOffset * 100.0 / request.TotalBytes, 0, 99.5);
                Detail = $"从 {DeployPackage.FormatSize(resumeOffset)} 处续传…";
            }

            progress?.Report(new FileTransferProgress(
                request.TotalBytes <= 0 ? 0 : Math.Clamp(Progress, 0, 99.5), Detail));

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployBegin,
                JobId = request.JobId,
                FileName = request.FileName,
                TotalBytes = request.TotalBytes,
                Sha256 = request.Sha256,
                SingleFile = true,
                ResumeOffset = resumeOffset,
                TargetPath = request.TargetDirectory,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            await SendChunksAsync(request.JobId, request.SourcePath, request.TotalBytes, "单文件已发送", token,
                    resumeOffset, progress)
                .ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployEnd,
                JobId = request.JobId,
                TotalBytes = request.TotalBytes
            }, default, token).ConfigureAwait(false);

            Progress = 100;
            Stage = SlaveStage.Verifying;
            Detail = "从站正在校验并保存文件…";
            progress?.Report(new FileTransferProgress(100, Detail));

            var result = await resultSource.Task
                .WaitAsync(TimeSpan.FromMinutes(60), token)
                .ConfigureAwait(false);

            LastResultAt = DateTime.Now;
            var message = string.IsNullOrWhiteSpace(result.Message) ? "单文件传送完成" : result.Message!;

            if (result.Success)
            {
                Stage = SlaveStage.Completed;
                Progress = 100;
                Detail = message;
                ErrorMessage = null;
            }
            else
            {
                Stage = SlaveStage.Failed;
                Detail = "从站报告单文件传送失败";
                ErrorMessage = message;
            }

            progress?.Report(new FileTransferProgress(result.Success ? 100 : 0, message));
            return (result.Success, message);
        }
        catch (OperationCanceledException)
        {
            Stage = SlaveStage.Failed;
            Detail = "单文件传送已中断";
            ErrorMessage = "传送被取消或连接已断开。";
            LastResultAt = DateTime.Now;
            return (false, ErrorMessage);
        }
        catch (Exception ex)
        {
            Stage = SlaveStage.Failed;
            Detail = "发送单文件时发生异常";
            ErrorMessage = ex.Message;
            LastResultAt = DateTime.Now;
            return (false, ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _resultSource, null);
            try
            {
                _deployLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // 断线时 DisposeAsync 抢先释放了信号量。
            }
        }
    }

    /// <summary>
    /// 把本地文件夹压缩后发送到从站的目标目录：从站解压到“目标目录/文件夹名”下（合并覆盖，不删除）。
    /// </summary>
    public async Task<(bool Ok, string Message)> SendFolderAsync(string sourceDirectory, string folderName,
        string? targetDirectory, IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_deployLock.Wait(0))
        {
            Detail = "已有传输任务正在执行，本次跳过";
            return (false, "该从站正在执行其他传输任务，请稍后再试。");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        var resultSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _resultSource, resultSource);

        var jobId = Guid.NewGuid().ToString("N");
        var zipPath = Path.Combine(TempPaths.EnsureSubDirectory("transfer"), jobId + ".zip");

        try
        {
            progress?.Report(new FileTransferProgress(0, $"正在打包文件夹 {folderName}…"));
            await Task.Run(() => FileSystemHelper.CreateZipFromDirectory(sourceDirectory, zipPath, token), token)
                .ConfigureAwait(false);

            var info = new FileInfo(zipPath);
            var sha256 = await ComputeSha256Async(zipPath, token).ConfigureAwait(false);

            ErrorMessage = null;
            CurrentJobId = jobId;
            Stage = SlaveStage.Transferring;
            Progress = 0;
            Detail = $"正在发送文件夹 {folderName}…";
            LastResultAt = null;

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployBegin,
                JobId = jobId,
                FileName = folderName,
                TotalBytes = info.Length,
                Sha256 = sha256,
                DirectoryTransfer = true,
                TargetPath = targetDirectory,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            await SendChunksAsync(jobId, zipPath, info.Length, "文件夹已发送", token, 0, progress)
                .ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployEnd,
                JobId = jobId,
                TotalBytes = info.Length
            }, default, token).ConfigureAwait(false);

            Progress = 100;
            Stage = SlaveStage.Extracting;
            Detail = "从站正在解压文件夹…";
            progress?.Report(new FileTransferProgress(100, Detail));

            var result = await resultSource.Task
                .WaitAsync(TimeSpan.FromMinutes(60), token)
                .ConfigureAwait(false);

            LastResultAt = DateTime.Now;
            var message = string.IsNullOrWhiteSpace(result.Message) ? "文件夹传送完成" : result.Message!;

            if (result.Success)
            {
                Stage = SlaveStage.Completed;
                Progress = 100;
                Detail = message;
                ErrorMessage = null;
            }
            else
            {
                Stage = SlaveStage.Failed;
                Detail = "从站报告文件夹传送失败";
                ErrorMessage = message;
            }

            progress?.Report(new FileTransferProgress(result.Success ? 100 : 0, message));
            return (result.Success, message);
        }
        catch (OperationCanceledException)
        {
            Stage = SlaveStage.Failed;
            Detail = "文件夹传送已中断";
            ErrorMessage = "传送被取消或连接已断开。";
            LastResultAt = DateTime.Now;
            progress?.Report(new FileTransferProgress(0, ErrorMessage!));
            return (false, ErrorMessage);
        }
        catch (Exception ex)
        {
            Stage = SlaveStage.Failed;
            Detail = "发送文件夹时发生异常";
            ErrorMessage = ex.Message;
            LastResultAt = DateTime.Now;
            progress?.Report(new FileTransferProgress(0, ex.Message));
            return (false, ex.Message);
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(zipPath);
            Interlocked.Exchange(ref _resultSource, null);
            try
            {
                _deployLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // 断线时 DisposeAsync 抢先释放了信号量。
            }
        }
    }

    /// <summary>
    /// 把多个勾选项打成一个压缩包发给从站，由从站解压到目标目录根下（保持各条目名称）。
    /// 发送前先等从站回 batchAck；旧版从站不会回应，据此判断不支持，避免长时间空等。
    /// </summary>
    public async Task<(bool Ok, string Message)> SendBatchAsync(IReadOnlyList<BatchItem> items,
        string? targetDirectory, IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return (false, "没有要传输的内容。");
        }

        if (!_deployLock.Wait(0))
        {
            Detail = "已有传输任务正在执行，本次跳过";
            return (false, "该从站正在执行其他传输任务，请稍后再试。");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        var ackSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _batchAckSource, ackSource);

        var jobId = Guid.NewGuid().ToString("N");
        var zipPath = Path.Combine(TempPaths.EnsureSubDirectory("transfer"), jobId + ".zip");

        try
        {
            progress?.Report(new FileTransferProgress(0, $"正在打包 {items.Count} 项内容…"));
            var entries = items.Select(item => (item.Path, item.Name, item.IsDirectory)).ToList();
            await Task.Run(() => FileSystemHelper.CreateZipFromItems(entries, zipPath, token), token)
                .ConfigureAwait(false);

            var info = new FileInfo(zipPath);
            var sha256 = await ComputeSha256Async(zipPath, token).ConfigureAwait(false);

            ErrorMessage = null;
            CurrentJobId = jobId;
            Stage = SlaveStage.Transferring;
            Progress = 0;
            Detail = $"正在发送 {items.Count} 项内容…";
            LastResultAt = null;

            await SendAsync(new Envelope
            {
                Type = MessageTypes.BatchBegin,
                JobId = jobId,
                FileName = $"批量内容（{items.Count} 项）",
                TotalBytes = info.Length,
                Sha256 = sha256,
                BatchTransfer = true,
                TargetPath = targetDirectory,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            Envelope ack;
            try
            {
                ack = await ackSource.Task.WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new NotSupportedException(
                    "从站没有响应整批打包请求（可能是从站版本较旧）。可取消勾选「多选时整批打包传输」后重试。");
            }

            if (!ack.Success)
            {
                throw new InvalidOperationException(ack.Message ?? "从站拒绝了本次整批传输。");
            }

            var resultSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _resultSource, resultSource);

            await SendChunksAsync(jobId, zipPath, info.Length, "内容已发送", token, 0, progress)
                .ConfigureAwait(false);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.DeployEnd,
                JobId = jobId,
                TotalBytes = info.Length
            }, default, token).ConfigureAwait(false);

            Progress = 100;
            Stage = SlaveStage.Extracting;
            Detail = "从站正在解压批量内容…";
            progress?.Report(new FileTransferProgress(100, Detail));

            var result = await resultSource.Task
                .WaitAsync(TimeSpan.FromMinutes(60), token)
                .ConfigureAwait(false);

            LastResultAt = DateTime.Now;
            var message = string.IsNullOrWhiteSpace(result.Message) ? "批量传输完成" : result.Message!;

            if (result.Success)
            {
                Stage = SlaveStage.Completed;
                Progress = 100;
                Detail = message;
                ErrorMessage = null;
            }
            else
            {
                Stage = SlaveStage.Failed;
                Detail = "从站报告批量传输失败";
                ErrorMessage = message;
            }

            progress?.Report(new FileTransferProgress(result.Success ? 100 : 0, message));
            return (result.Success, message);
        }
        catch (OperationCanceledException)
        {
            Stage = SlaveStage.Failed;
            Detail = "批量传输已中断";
            ErrorMessage = "传输被取消或连接已断开。";
            LastResultAt = DateTime.Now;
            progress?.Report(new FileTransferProgress(0, ErrorMessage!));
            return (false, ErrorMessage);
        }
        catch (Exception ex)
        {
            Stage = SlaveStage.Failed;
            Detail = "批量传输失败";
            ErrorMessage = ex.Message;
            LastResultAt = DateTime.Now;
            progress?.Report(new FileTransferProgress(0, ex.Message));
            return (false, ex.Message);
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(zipPath);
            Interlocked.Exchange(ref _resultSource, null);
            Interlocked.Exchange(ref _batchAckSource, null);
            try
            {
                _deployLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // 断线时 DisposeAsync 抢先释放了信号量。
            }
        }
    }

    /// <summary>从站对 batchBegin 的应答，用于区分“不支持批量”与“真的失败”。</summary>
    internal void HandleBatchAck(Envelope message)
    {
        var source = Interlocked.CompareExchange(ref _batchAckSource, null, null);
        source?.TrySetResult(message);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>询问从站该单文件任务已接收的字节数；无应答或异常时按 0 处理（完整重发）。</summary>
    private async Task<long> ProbeResumeOffsetAsync(SingleFileRequest request, CancellationToken token)
    {
        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _probeSource, source);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.SingleFileProbe,
                JobId = request.JobId,
                FileName = request.FileName,
                TotalBytes = request.TotalBytes,
                Sha256 = request.Sha256,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            var ack = await source.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            return Math.Clamp(ack.ResumeOffset, 0, request.TotalBytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return 0;
        }
        finally
        {
            Interlocked.Exchange(ref _probeSource, null);
        }
    }

    /// <summary>从站对单文件续传探测的应答。</summary>
    internal void HandleSingleFileProbeAck(Envelope message)
    {
        var source = Interlocked.CompareExchange(ref _probeSource, null, null);
        source?.TrySetResult(message);
    }

    /// <summary>枚举从站目录；任何异常都转换成失败结果，供界面显示。</summary>
    public async Task<DirectoryListing> ListDirectoryAsync(string? path,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var jobId = Guid.NewGuid().ToString("N");
        var source = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        _listingSources[jobId] = source;

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.FsList,
                JobId = jobId,
                TargetPath = path,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            return await source.Task.WaitAsync(TimeSpan.FromSeconds(30), linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new DirectoryListing(false, path ?? string.Empty, Array.Empty<FileEntryDto>(),
                $"读取从站目录失败：{ex.Message}");
        }
        finally
        {
            _listingSources.TryRemove(jobId, out _);
        }
    }

    /// <summary>从站返回的目录列表（条目在二进制负载中）。</summary>
    internal void HandleRemoteListing(Envelope message, byte[] payload)
    {
        if (string.IsNullOrEmpty(message.JobId) ||
            !_listingSources.TryRemove(message.JobId!, out var source))
        {
            return;
        }

        IReadOnlyList<FileEntryDto> entries = Array.Empty<FileEntryDto>();
        if (payload.Length > 0)
        {
            try
            {
                entries = JsonSerializer.Deserialize<List<FileEntryDto>>(payload, ProtocolJson.Options)
                          ?? new List<FileEntryDto>();
            }
            catch
            {
                entries = Array.Empty<FileEntryDto>();
            }
        }

        source.TrySetResult(new DirectoryListing(
            message.Success,
            message.TargetPath ?? string.Empty,
            entries,
            message.Success ? null : message.Message ?? "从站返回了未知错误。"));
    }

    /// <summary>请求从站的常用目录与驱动器；失败时返回空列表，界面按“暂无快捷位置”处理。</summary>
    public async Task<IReadOnlyList<FilePlaceDto>> GetPlacesAsync(
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var source = new TaskCompletionSource<IReadOnlyList<FilePlaceDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _placesSource, source);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.FsPlaces,
                JobId = Guid.NewGuid().ToString("N"),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            return await source.Task.WaitAsync(TimeSpan.FromSeconds(15), linked.Token).ConfigureAwait(false);
        }
        catch
        {
            return Array.Empty<FilePlaceDto>();
        }
        finally
        {
            Interlocked.CompareExchange(ref _placesSource, null, source);
        }
    }

    /// <summary>从站返回的常用目录与驱动器（条目在二进制负载中）。</summary>
    internal void HandleRemotePlaces(Envelope message, byte[] payload)
    {
        var source = Interlocked.CompareExchange(ref _placesSource, null, null);
        if (source is null)
        {
            return;
        }

        IReadOnlyList<FilePlaceDto> places = Array.Empty<FilePlaceDto>();
        if (payload.Length > 0)
        {
            try
            {
                places = JsonSerializer.Deserialize<List<FilePlaceDto>>(payload, ProtocolJson.Options)
                         ?? new List<FilePlaceDto>();
            }
            catch
            {
                places = Array.Empty<FilePlaceDto>();
            }
        }

        source.TrySetResult(places);
    }

    /// <summary>
    /// 请求从站把文件/文件夹发送到主站本地目录；文件夹由从站压缩后传输，主站解压到“本地目录/文件夹名”。
    /// </summary>
    public async Task<(bool Ok, string Message)> PullAsync(string remotePath, bool isDirectory,
        string localTargetDirectory, IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var jobId = Guid.NewGuid().ToString("N");
        var context = new PullReceiveContext(jobId, localTargetDirectory, isDirectory, progress);

        if (Interlocked.CompareExchange(ref _pullContext, context, null) is not null)
        {
            return (false, "已有下载任务正在执行，请稍后再试。");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.FsPull,
                JobId = jobId,
                TargetPath = remotePath,
                DirectoryTransfer = isDirectory,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var result = await context.Result.Task
                .WaitAsync(TimeSpan.FromMinutes(60), linked.Token)
                .ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            context.Cancel();
            return (false, "传输已取消。");
        }
        catch (Exception ex)
        {
            context.Cancel();
            return (false, ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pullContext, null, context);
            await context.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 批量下载：让从站把多个远端条目打成一个压缩包回传，主站解压到本地目标目录根下。
    /// </summary>
    public async Task<(bool Ok, string Message)> PullBatchAsync(IReadOnlyList<BatchItem> items,
        string localTargetDirectory, IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return (false, "没有要传输的内容。");
        }

        var jobId = Guid.NewGuid().ToString("N");
        var context = new PullReceiveContext(jobId, localTargetDirectory, isDirectory: true, progress,
            isBatch: true);

        if (Interlocked.CompareExchange(ref _pullContext, context, null) is not null)
        {
            return (false, "已有下载任务正在执行，请稍后再试。");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.FsPull,
                JobId = jobId,
                TargetPath = items[0].Path,
                DirectoryTransfer = true,
                BatchTransfer = true,
                BatchItems = items.ToList(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var result = await context.Result.Task
                .WaitAsync(TimeSpan.FromMinutes(60), linked.Token)
                .ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            context.Cancel();
            return (false, "传输已取消。");
        }
        catch (Exception ex)
        {
            context.Cancel();
            return (false, ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pullContext, null, context);
            await context.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async Task HandleUploadBeginAsync(Envelope message)
    {
        var context = Volatile.Read(ref _pullContext);
        if (context is null || !string.Equals(context.JobId, message.JobId, StringComparison.Ordinal))
        {
            return;
        }

        await context.BeginAsync(message).ConfigureAwait(false);
    }

    internal Task HandleUploadChunkAsync(byte[] payload)
    {
        var context = Volatile.Read(ref _pullContext);
        return context?.AppendAsync(payload) ?? Task.CompletedTask;
    }

    internal Task HandleUploadEndAsync(Envelope message)
    {
        var context = Volatile.Read(ref _pullContext);
        if (context is null || !string.Equals(context.JobId, message.JobId, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        // 解压/落盘可能耗时较久，放到后台执行，避免阻塞接收循环触发半开连接检测。
        Interlocked.CompareExchange(ref _pullContext, null, context);
        _ = Task.Run(() => context.CompleteAsync(message));
        return Task.CompletedTask;
    }

    /// <summary>
    /// 处理从站发来的拖放上传请求。
    ///
    /// 步骤：
    /// 1. 用落点坐标解析出主站上对应的目录（从站把文件拖到了主站画面的某个位置）；
    /// 2. 探测不到就回退到默认落点目录；
    /// 3. 建立接收上下文，回 clipDropAcc 告诉从站"接受，落在哪"；
    /// 4. 从站随后用既有的 UploadBegin/Chunk/End 把内容发过来。
    /// </summary>
    internal async Task HandleClipDropRequestAsync(Envelope message)
    {
        var jobId = message.JobId ?? string.Empty;
        if (string.IsNullOrEmpty(jobId))
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropAccept,
                Accepted = false,
                Message = "拖放请求缺少任务号。"
            }).ConfigureAwait(false);
            return;
        }

        if (message.DropItems is not { Count: > 0 })
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropAccept,
                JobId = jobId,
                Accepted = false,
                Message = "拖放内容为空。"
            }).ConfigureAwait(false);
            return;
        }

        // 解析落点目录：优先用主站画面上的落点位置，探测不到则用默认落点。
        var directory = string.Empty;
        var resolver = DropDirectoryResolver;
        if (resolver is not null)
        {
            try
            {
                directory = resolver(message.DropX, message.DropY) ?? string.Empty;
            }
            catch
            {
                // 探测失败按"探测不到"处理。
            }
        }

        // 目录存在不等于可写（受保护的程序目录等）：落点必须确认能接受文件，
        // 否则要等到传输中途解压失败才报错，用户这边却毫无提示。
        // 探测到的落点不可用时回退默认目录，而不是直接拒绝这次拖放。
        if (!string.IsNullOrEmpty(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _dropTargetProbeError = ex.Message;
                directory = string.Empty;
            }

            if (!string.IsNullOrEmpty(directory) &&
                !FileSystemHelper.CanWriteInto(directory, out var probeError))
            {
                _dropTargetProbeError = probeError;
                directory = string.Empty;
            }
        }

        if (string.IsNullOrEmpty(directory))
        {
            directory = DefaultDropDirectory();
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                var reason = $"落点目录不可用：{ex.Message}";
                DropUploadReceived?.Invoke(this, directory, false, reason);
                await SendAsync(new Envelope
                {
                    Type = MessageTypes.ClipDropAccept,
                    JobId = jobId,
                    Accepted = false,
                    Message = reason
                }).ConfigureAwait(false);
                return;
            }
        }

        if (!FileSystemHelper.CanWriteInto(directory, out var writeError))
        {
            var reason = $"落点目录无法接收文件：{writeError}";
            DropUploadReceived?.Invoke(this, directory, false, reason);
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropAccept,
                JobId = jobId,
                Accepted = false,
                Message = reason
            }).ConfigureAwait(false);
            return;
        }

        // 建立接收上下文，等从站把内容发过来。
        var context = new PullReceiveContext(jobId, directory, isDirectory: true, progress: null, isBatch: true);
        if (Interlocked.CompareExchange(ref _pullContext, context, null) is not null)
        {
            DropUploadReceived?.Invoke(this, directory, false, "已有下载任务正在执行，请稍后再试。");
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropAccept,
                JobId = jobId,
                Accepted = false,
                Message = "已有下载任务正在执行，请稍后再试。"
            }).ConfigureAwait(false);
            return;
        }

        // 先通知再应答：通知晚于应答时，从站可能已经带着"被拒绝"的结论返回了。
        var acceptMessage = $"接收拖放内容，保存到：{directory}";
        if (!string.IsNullOrEmpty(_dropTargetProbeError))
        {
            acceptMessage += $"（原落点目录不可用，已改用默认接收目录：{_dropTargetProbeError}）";
            _dropTargetProbeError = null;
        }

        DropUploadReceived?.Invoke(this, directory, true, acceptMessage);

        await SendAsync(new Envelope
        {
            Type = MessageTypes.ClipDropAccept,
            JobId = jobId,
            Accepted = true,
            TargetPath = directory,
            Message = acceptMessage
        }).ConfigureAwait(false);

        // 落盘结束后再回报一次结果：拖放是"先接受、后落盘"，
        // 用户需要知道文件最终有没有真的写进去。
        _ = Task.Run(async () =>
        {
            var result = await context.Result.Task.ConfigureAwait(false);
            DropUploadReceived?.Invoke(this, directory, result.Ok, result.Message);
        });
    }

    /// <summary>
    /// 默认落点目录：主站程序目录下的 received 文件夹。
    /// </summary>
    private string DefaultDropDirectory()
    {
        try
        {
            return Path.Combine(AppContext.BaseDirectory, "received");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "received");
        }
    }

    /// <summary>
    /// 请求从站解析拖放落点目录：画面上的归一化坐标 → 从站上该位置的目录。
    /// 从站探测不到时返回空串，调用方回退到默认接收目录。
    /// </summary>
    public async Task<string> ResolveDropDirectoryAsync(double dropX, double dropY,
        CancellationToken cancellationToken = default)
    {
        var jobId = Guid.NewGuid().ToString("N");
        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _dropResolveSource, source);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClipDropResolve,
                JobId = jobId,
                DropX = dropX,
                DropY = dropY,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var reply = await source.Task.WaitAsync(TimeSpan.FromSeconds(10), linked.Token).ConfigureAwait(false);
            return reply.Success ? reply.TargetPath ?? string.Empty : string.Empty;
        }
        catch
        {
            // 超时或连接断开：按"探测不到"处理，调用方回退默认目录。
            return string.Empty;
        }
        finally
        {
            Interlocked.CompareExchange(ref _dropResolveSource, null, source);
        }
    }

    /// <summary>处理从站对落点目录解析请求的应答。</summary>
    internal void HandleClipDropResolve(Envelope message)
    {
        var source = Volatile.Read(ref _dropResolveSource);
        source?.TrySetResult(message);
    }

    /// <summary>主站下发接收目录，并等待从站确认。</summary>
    public async Task<(bool Ok, string Message)> SetTargetAsync(string path,
        CancellationToken cancellationToken = default)
    {
        var ackSource = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _targetAckSource, ackSource);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.SetTarget,
                TargetPath = path,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var ack = await ackSource.Task.WaitAsync(TimeSpan.FromSeconds(15), linked.Token).ConfigureAwait(false);
            var message = string.IsNullOrWhiteSpace(ack.Message) ? "从站已确认" : ack.Message!;

            if (ack.Success)
            {
                if (!string.IsNullOrWhiteSpace(ack.TargetPath))
                {
                    RemoteTargetDirectory = ack.TargetPath!;
                }

                NeedsTarget = false;
                ErrorMessage = null;
                Detail = message;
            }

            return (ack.Success, message);
        }
        catch (Exception ex)
        {
            return (false, $"设置接收目录失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _targetAckSource, null);
        }
    }

    /// <summary>从站对 setTarget 的确认。</summary>
    internal void HandleTargetAck(Envelope message)
    {
        var source = Interlocked.CompareExchange(ref _targetAckSource, null, null);
        source?.TrySetResult(message);
    }

    /// <summary>
    /// 主站为从站指定名称（设备名），并等待从站保存后确认。
    ///
    /// 名称只由主站可改：从站收到后校验并写入名称文件，升级不会丢失。
    /// </summary>
    public async Task<(bool Ok, string Message)> SetSlaveNameAsync(string name,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var invalid = SlaveNameStore.Validate(trimmed);
        if (invalid is not null)
        {
            return (false, invalid);
        }

        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _nameAckSource, source);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.SetSlaveName,
                SlaveName = trimmed,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var ack = await source.Task.WaitAsync(TimeSpan.FromSeconds(15), linked.Token).ConfigureAwait(false);

            if (ack.Success && !string.IsNullOrWhiteSpace(ack.SlaveName))
            {
                SlaveName = ack.SlaveName!.Trim();
            }

            var message = string.IsNullOrWhiteSpace(ack.Message)
                ? (ack.Success ? "从站已保存名称" : "从站拒绝了该名称")
                : ack.Message!;

            return (ack.Success, message);
        }
        catch (Exception ex)
        {
            return (false, $"设置名称失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _nameAckSource, null);
        }
    }

    /// <summary>从站对 setName 的确认。</summary>
    internal void HandleSlaveNameAck(Envelope message)
    {
        // 从站可能在没有对应请求时（例如补发）先报名称，这里一并刷新显示。
        if (message.Success && !string.IsNullOrWhiteSpace(message.SlaveName))
        {
            SlaveName = message.SlaveName!.Trim();
        }

        var source = Interlocked.CompareExchange(ref _nameAckSource, null, null);
        source?.TrySetResult(message);
    }

    /// <summary>一发即忘脚本执行完成后触发（参数：从站、是否成功、输出）。</summary>
    public event Action<SlaveConnection, bool, string>? CommandFinished;

    /// <summary>分发阶段（结束进程/前置脚本/清空目录/后置脚本）结果回报（参数：从站、阶段名、是否成功、输出）。</summary>
    public event Action<SlaveConnection, string, bool, string>? DeployStageFinished;

    /// <summary>
    /// 收到从站拖来的内容时触发（参数：从站、落点目录、是否接受、说明）。
    /// 主站界面据此提示用户"文件拖到了哪里"。
    /// </summary>
    public event Action<SlaveConnection, string, bool, string>? DropUploadReceived;

    /// <summary>
    /// 下发一条 CMD 脚本到该从站，一发即忘：不等待执行结果，结果经 CommandFinished 事件回报。
    /// </summary>
    public async Task SendCommandAsync(string script, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("N");

        // 进入队列再下发：旧从站不回报 JobId 时，结果按下发顺序返回给最早的一条等待项。
        EnqueueCmdWaiter(id, null);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.RunScript,
                Stage = "cmd",
                JobId = id,
                ScriptContent = script,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            RemoveCmdWaiter(id);
            throw;
        }
    }

    /// <summary>
    /// 下发一条 CMD 脚本到该从站并等待执行结果（用于主站脚本列表的逐条发送）；
    /// 失败不进入重试/决策流程，仅返回结果供调用方记录。
    /// </summary>
    public async Task<(bool Ok, string Output)> RunCommandAsync(string script,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        // 先注册等待器再下发，避免从站回包过快时结果被丢弃导致一直等待。
        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid().ToString("N");
        EnqueueCmdWaiter(id, source);

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.RunScript,
                Stage = "cmd",
                JobId = id,
                ScriptContent = script,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, linked.Token).ConfigureAwait(false);

            var result = await source.Task.WaitAsync(TimeSpan.FromMinutes(30), linked.Token).ConfigureAwait(false);
            var output = string.IsNullOrWhiteSpace(result.Message) ? "（无输出）" : result.Message!;
            return (result.Success, output);
        }
        catch (Exception ex)
        {
            return (false, $"下发或等待结果失败：{ex.Message}");
        }
        finally
        {
            RemoveCmdWaiter(id);
        }
    }

    /// <summary>登记一条 CMD 脚本等待项；source 为 null 表示一发即忘（只排队占位）。</summary>
    private void EnqueueCmdWaiter(string id, TaskCompletionSource<Envelope>? source)
    {
        lock (_cmdWaiterLock)
        {
            _cmdWaiters.Add((id, source));
        }
    }

    /// <summary>移除一条 CMD 脚本等待项（超时、失败或已处理）。</summary>
    private void RemoveCmdWaiter(string id)
    {
        lock (_cmdWaiterLock)
        {
            var index = _cmdWaiters.FindIndex(w => w.Id == id);
            if (index >= 0)
            {
                _cmdWaiters.RemoveAt(index);
            }
        }
    }

    /// <summary>
    /// 取走一条与回报结果对应的等待项：新从站按 JobId 精确匹配，
    /// 旧从站不回报 JobId 时按下发顺序取最早的一条。
    /// </summary>
    private bool TryTakeCmdWaiter(Envelope message, out TaskCompletionSource<Envelope>? source)
    {
        lock (_cmdWaiterLock)
        {
            var id = message.JobId;
            if (!string.IsNullOrEmpty(id))
            {
                var index = _cmdWaiters.FindIndex(w => w.Id == id);
                if (index < 0)
                {
                    source = null;
                    return false;
                }

                source = _cmdWaiters[index].Source;
                _cmdWaiters.RemoveAt(index);
                return true;
            }

            if (_cmdWaiters.Count == 0)
            {
                source = null;
                return false;
            }

            source = _cmdWaiters[0].Source;
            _cmdWaiters.RemoveAt(0);
            return true;
        }
    }

    /// <summary>
    /// 下发清空目标目录指令并等待从站登记结果；失败返回 false。
    /// 从站收到后只做安全校验并登记清空任务，实际清空在接收完成、校验通过之后执行。
    /// </summary>
    private async Task<bool> RunClearTargetAsync(string jobId, CancellationToken token)
    {
        // 先注册等待器再下发，避免从站回包过快时结果被丢弃。
        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptResultSources["clearTarget"] = source;
        Detail = "正在通知从站清空目标目录（接收完成后执行）…";

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.ClearTarget,
                JobId = jobId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            var reply = await source.Task.WaitAsync(TimeSpan.FromMinutes(30), token).ConfigureAwait(false);

            if (reply.Success)
            {
                return true;
            }

            ErrorMessage = string.IsNullOrWhiteSpace(reply.Message) ? "清空目标目录失败" : reply.Message;
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"清空目标目录指令失败：{ex.Message}";
            return false;
        }
        finally
        {
            _scriptResultSources.TryRemove("clearTarget", out _);
        }
    }

    /// <summary>下发脚本或结束进程指令并等待执行结果；失败时通过 gate 弹窗决定重试/继续/放弃。</summary>
    private async Task<bool> RunScriptGateAsync(string jobId, string stage, string script,
        Func<string, string, string, string> scriptGate, CancellationToken token, string? processPattern = null)
    {
        var stageName = stage switch
        {
            "post" => "后置脚本",
            "kill" => "结束进程",
            _ => "前置脚本"
        };

        while (true)
        {
            Detail = $"正在执行{stageName}…";

            var request = processPattern is not null
                ? new Envelope
                {
                    Type = MessageTypes.KillProcess,
                    JobId = jobId,
                    ProcessPattern = processPattern,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }
                : new Envelope
                {
                    Type = MessageTypes.RunScript,
                    JobId = jobId,
                    Stage = stage,
                    ScriptContent = script,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

            // 先注册等待器再下发，避免脚本秒回时回执先于注册到达被丢弃，导致 30 分钟超时误判。
            var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            _scriptResultSources[stage] = source;

            Envelope result;
            try
            {
                await SendAsync(request, default, token).ConfigureAwait(false);
                result = await source.Task.WaitAsync(TimeSpan.FromMinutes(30), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                ErrorMessage = $"{stageName}执行超时（30 分钟无响应）。";
                return false;
            }
            finally
            {
                _scriptResultSources.TryRemove(stage, out _);
            }

            var output = string.IsNullOrWhiteSpace(result.Message) ? "（无输出）" : result.Message!;

            if (result.Success)
            {
                Detail = $"{stageName}执行成功";
                ErrorMessage = null;
                return true;
            }

            ErrorMessage = $"{stageName}执行失败：{output}";

            var decision = scriptGate(Name, stageName, output);

            await SendAsync(new Envelope
            {
                Type = MessageTypes.ScriptDecision,
                Stage = stage,
                Decision = decision,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default, token).ConfigureAwait(false);

            if (decision == "continue")
            {
                ErrorMessage = $"{stageName}执行失败，用户选择继续";
                Detail = $"{stageName}失败，继续分发";
                return true;
            }

            if (decision == "abort")
            {
                return false;
            }

            // retry：重新下发脚本。
        }
    }

    /// <summary>从站上报的脚本执行结果。</summary>
    internal void HandleScriptResult(Envelope message)
    {
        var stage = message.Stage is "post" or "kill" or "cmd" or "clearTarget" ? message.Stage! : "pre";
        var stageName = stage switch
        {
            "post" => "后置脚本",
            "kill" => "结束进程",
            "cmd" => "CMD 脚本",
            "clearTarget" => "清空目标目录",
            _ => "前置脚本"
        };

        var output = string.IsNullOrWhiteSpace(message.Message) ? string.Empty : message.Message!;

        if (message.Success)
        {
            // 清空目标目录：从站现在只回"已登记"，直接用从站的原文更准确。
            Detail = stage == "clearTarget" && !string.IsNullOrWhiteSpace(output)
                ? output
                : $"{stageName}执行成功";
        }

        // 分发阶段结果回报给宿主（主站界面据此写日志）；CMD 批量脚本走 CommandFinished 通道。
        if (stage != "cmd")
        {
            DeployStageFinished?.Invoke(this, stageName, message.Success, output);
        }

        if (stage == "cmd")
        {
            // CMD 脚本单独走等待队列：等待型请求取走自己的等待器，一发即忘的走广播通道。
            if (TryTakeCmdWaiter(message, out var cmdSource) && cmdSource is not null)
            {
                cmdSource.TrySetResult(message);
            }
            else
            {
                // 一发即忘的批量脚本：没有等待器，直接把结果广播出去。
                CommandFinished?.Invoke(this, message.Success, output);
            }

            return;
        }

        if (_scriptResultSources.TryRemove(stage, out var source))
        {
            source.TrySetResult(message);
        }
    }

    /// <summary>从站上报的接收目录状态。</summary>
    internal void HandleRemoteNotice(Envelope message)
    {
        if (!string.IsNullOrWhiteSpace(message.TargetPath))
        {
            RemoteTargetDirectory = message.TargetPath!;
        }

        NeedsTarget = !message.Success;

        if (message.Success)
        {
            ErrorMessage = null;
            return;
        }

        ErrorMessage = message.Message ?? "从站接收目录不可用";
        Detail = "从站接收目录不可用";
    }

    /// <summary>收到从站主动上报的阶段进度。</summary>
    internal void HandleRemoteStatus(Envelope message)
    {
        if (!string.IsNullOrEmpty(message.JobId) && !string.IsNullOrEmpty(CurrentJobId) &&
            !string.Equals(message.JobId, CurrentJobId, StringComparison.Ordinal))
        {
            // 忽略过期任务的状态上报。
            return;
        }

        var percent = Math.Clamp(message.Percent, 0, 100);
        switch (message.Stage)
        {
            case "transferring":
                if (Stage != SlaveStage.Transferring)
                {
                    Stage = SlaveStage.Transferring;
                }

                Progress = Math.Max(Progress, percent);
                Detail = message.Message ?? $"从站接收中 {percent:0}%";
                break;
            case "verifying":
                Stage = SlaveStage.Verifying;
                Progress = Math.Max(Progress, percent);
                Detail = message.Message ?? "从站正在校验…";
                break;
            case "extracting":
                Stage = SlaveStage.Extracting;
                Progress = percent;
                Detail = message.Message ?? $"从站正在解压替换 {percent:0}%";
                break;
        }
    }

    internal void HandleRemoteResult(Envelope message)
    {
        var source = Interlocked.CompareExchange(ref _resultSource, null, null);
        source?.TrySetResult(message);
    }

    internal void HandleKick()
    {
        Detail = "已被主站移除";
    }

    internal void MarkOffline()
    {
        Stage = SlaveStage.Offline;
        Detail = "连接已断开";
        var source = Interlocked.CompareExchange(ref _resultSource, null, null);
        source?.TrySetException(new IOException("与从站的连接已断开。"));
        FailPendingTransfers();
        try
        {
            _lifetime.Cancel();
        }
        catch
        {
            // 忽略。
        }
    }

    internal void RequestClose() => _lifetime.Cancel();

    /// <summary>记录最近一次收到该从站任何帧（含 Pong）的时间，用于半开连接检测。</summary>
    internal void Touch() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    /// <summary>最近一次收到该从站任何帧（含 Pong）的时间（UTC）。</summary>
    public DateTime LastActivityUtc => new(Volatile.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    /// <summary>立即关闭底层传输，用于剔除从站。</summary>
    internal void Abort()
    {
        try
        {
            _abortTransport();
        }
        catch
        {
            // 忽略。
        }
    }

    private void FailPendingTransfers()
    {
        var pull = Interlocked.Exchange(ref _pullContext, null);
        pull?.Fail("与从站的连接已断开。");

        var batchAck = Interlocked.Exchange(ref _batchAckSource, null);
        batchAck?.TrySetException(new IOException("与从站的连接已断开。"));

        var places = Interlocked.Exchange(ref _placesSource, null);
        places?.TrySetException(new IOException("与从站的连接已断开。"));

        foreach (var listing in _listingSources)
        {
            listing.Value.TrySetException(new IOException("与从站的连接已断开。"));
        }

        _listingSources.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch
        {
            // 忽略。
        }

        FailPendingTransfers();

        await _channel.DisposeAsync().ConfigureAwait(false);
        try
        {
            _abortTransport();
        }
        catch
        {
            // 忽略。
        }

        _lifetime.Dispose();
        _deployLock.Dispose();
    }
}

/// <summary>主站接收从站上传（下载到本机）时的临时文件与校验上下文。</summary>
internal sealed class PullReceiveContext : IAsyncDisposable
{
    private readonly string _targetDirectory;
    private readonly bool _isDirectory;
    private readonly IProgress<FileTransferProgress>? _progress;
    private readonly string _tempPath;
    private FileStream? _stream;
    private long _totalBytes;
    private long _received;
    private string? _sha256;
    private string? _fileName;
    private string? _rejectReason;
    private bool _canceled;
    private bool _saved;
    private bool _isBatch;

    public PullReceiveContext(string jobId, string targetDirectory, bool isDirectory,
        IProgress<FileTransferProgress>? progress, bool isBatch = false)
    {
        JobId = jobId;
        _targetDirectory = targetDirectory;
        _isDirectory = isDirectory;
        _progress = progress;
        _isBatch = isBatch;
        _tempPath = Path.Combine(TempPaths.EnsureSubDirectory("incoming-upload"),
            jobId + (isDirectory ? ".zip" : ".part"));
    }

    public string JobId { get; }

    public TaskCompletionSource<(bool Ok, string Message)> Result { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task BeginAsync(Envelope message)
    {
        _totalBytes = message.TotalBytes;
        _sha256 = message.Sha256;
        _fileName = FileSystemHelper.SafeFileName(message.FileName, JobId);
        _isBatch = _isBatch || message.BatchTransfer;

        try
        {
            if (string.IsNullOrWhiteSpace(_targetDirectory))
            {
                throw new InvalidOperationException("本地目标目录不可用。");
            }

            var parent = Path.GetDirectoryName(_tempPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            _progress?.Report(new FileTransferProgress(0, $"正在接收 {_fileName}…"));
        }
        catch (Exception ex)
        {
            _rejectReason = ex.Message;
        }

        return Task.CompletedTask;
    }

    public async Task AppendAsync(byte[] payload)
    {
        if (_stream is null || _canceled || _rejectReason is not null || payload.Length == 0)
        {
            return;
        }

        try
        {
            await _stream.WriteAsync(payload).ConfigureAwait(false);
            _received += payload.Length;

            var percent = _totalBytes <= 0 ? 0 : Math.Clamp(_received * 100.0 / _totalBytes, 0, 100);
            _progress?.Report(new FileTransferProgress(percent,
                $"已接收 {DeployPackage.FormatSize(_received)} / {DeployPackage.FormatSize(_totalBytes)}"));
        }
        catch (Exception ex)
        {
            _rejectReason = ex.Message;
            Cancel();
        }
    }

    public async Task CompleteAsync(Envelope message)
    {
        try
        {
            if (_stream is not null)
            {
                await _stream.FlushAsync().ConfigureAwait(false);
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
            }

            if (_canceled)
            {
                Result.TrySetResult((false, "传输已取消。"));
                return;
            }

            if (!message.Success)
            {
                Result.TrySetResult((false, message.Message ?? "从站发送失败。"));
                return;
            }

            if (_rejectReason is not null)
            {
                throw new InvalidOperationException(_rejectReason);
            }

            if (_totalBytes > 0 && _received != _totalBytes)
            {
                throw new InvalidDataException(
                    $"接收大小不符：期望 {_totalBytes} 字节，实际接收 {_received} 字节。");
            }

            var actualHash = await ComputeSha256Async(_tempPath, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(_sha256) &&
                !string.Equals(actualHash, _sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"文件校验失败（期望 {_sha256}，实际 {actualHash}）。");
            }

            var root = FileSystemHelper.Normalize(_targetDirectory);
            Directory.CreateDirectory(root);

            // 整批打包的压缩包内已包含各条目名称，直接解压到目标目录根下。
            var destination = _isBatch ? root : Path.Combine(root, _fileName!);

            if (_isDirectory)
            {
                var label = _isBatch ? "批量内容" : "文件夹";
                _progress?.Report(new FileTransferProgress(100, $"正在解压{label}…"));
                await Task.Run(() => FileSystemHelper.ExtractZipInto(_tempPath, destination,
                        percent => _progress?.Report(new FileTransferProgress(percent, $"正在解压{label} {percent:0}%"))))
                    .ConfigureAwait(false);
                FileSystemHelper.TryDeleteFile(_tempPath);
            }
            else
            {
                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Move(_tempPath, destination, overwrite: true);
            }

            _saved = true;
            var resultMessage = _isDirectory
                ? _isBatch
                    ? $"批量内容已保存：{destination}"
                    : $"文件夹已保存：{destination}"
                : $"文件已保存：{destination}";
            _progress?.Report(new FileTransferProgress(100, resultMessage));
            Result.TrySetResult((true, resultMessage));
        }
        catch (Exception ex)
        {
            _progress?.Report(new FileTransferProgress(0, ex.Message));
            Result.TrySetResult((false, ex.Message));
        }
        finally
        {
            if (!_saved)
            {
                FileSystemHelper.TryDeleteFile(_tempPath);
            }
        }
    }

    public void Cancel() => _canceled = true;

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Fail(string message)
    {
        _canceled = true;
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // 忽略。
        }

        _stream = null;
        Result.TrySetResult((false, message));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_stream is not null)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
            }
        }
        catch
        {
            // 忽略。
        }

        if (!_saved)
        {
            FileSystemHelper.TryDeleteFile(_tempPath);
        }
    }
}

/// <summary>一次单文件传送的快照；重试时复制并生成新的 JobId。</summary>
public sealed record SingleFileRequest(
    string SourcePath,
    string FileName,
    string? TargetDirectory,
    long TotalBytes,
    string Sha256)
{
    public string JobId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>true 表示这是重试：先探测从站已收字节数，尽量断点续传。</summary>
    public bool AttemptResume { get; init; }
}
