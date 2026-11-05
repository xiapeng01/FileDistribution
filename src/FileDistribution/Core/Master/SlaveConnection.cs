using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Windows.Media;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Protocol;

namespace FileDistribution.Core.Master;

public enum SlaveStage
{
    /// <summary>等待命令</summary>
    Waiting,

    /// <summary>传输中</summary>
    Transferring,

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
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _scriptResultSources = new(StringComparer.Ordinal);
    private SlaveStage _stage = SlaveStage.Waiting;
    private double _progress;
    private string _detail = "已连接，等待主站指令";
    private string? _errorMessage;
    private string? _currentJobId;
    private DateTime? _lastResultAt;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;
    private string _remoteTargetDirectory = string.Empty;
    private bool _needsTarget;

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
    }

    public string Id { get; }

    public string Name { get; }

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
                OnPropertyChanged(nameof(StageBrush));
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAcceptJob));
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

    /// <summary>从站报告接收目录不可用，需要主站设置。</summary>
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

    public bool IsBusy => Stage is SlaveStage.Transferring or SlaveStage.Extracting;

    public bool CanAcceptJob => Stage is SlaveStage.Waiting or SlaveStage.Completed or SlaveStage.Failed;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public string StageText => StageVisuals.GetText(Stage);

    public Brush StageBrush => StageVisuals.GetBrush(Stage);

    public string ProgressText => $"{Progress:0}%";

    public string JobShortText => string.IsNullOrEmpty(CurrentJobId) ? "—" : CurrentJobId![..Math.Min(8, CurrentJobId.Length)];

    public string LastResultText => LastResultAt is null ? "—" : LastResultAt.Value.ToString("HH:mm:ss");

    public string HeaderText => $"{Name}  ·  {RemoteAddress}";

    internal Task SendAsync(Envelope message, ReadOnlyMemory<byte> payload = default, CancellationToken cancellationToken = default)
        => _channel.SendAsync(message, payload, cancellationToken);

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

            // 清空目标目录（可选）：在前置/结束进程脚本成功后、发送压缩包前由从站执行。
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

                Detail = "目标目录已清空，正在发送压缩包…";
            }

            var buffer = new byte[128 * 1024];
            long sent = 0;

            await using (var file = new FileStream(package.ZipPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await file.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    await SendAsync(new Envelope
                    {
                        Type = MessageTypes.DeployChunk,
                        JobId = package.JobId
                    }, buffer.AsMemory(0, read), token).ConfigureAwait(false);

                    sent += read;
                    var percent = package.TotalBytes <= 0 ? 100 : sent * 100.0 / package.TotalBytes;
                    Progress = Math.Clamp(percent, 0, 99.5);
                    Detail = $"已发送 {DeployPackage.FormatSize(sent)} / {DeployPackage.FormatSize(package.TotalBytes)}";
                }
            }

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

            var buffer = new byte[128 * 1024];
            long sent = 0;

            await using (var file = new FileStream(package.ZipPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await file.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    await SendAsync(new Envelope
                    {
                        Type = MessageTypes.DeployChunk,
                        JobId = package.JobId
                    }, buffer.AsMemory(0, read), token).ConfigureAwait(false);

                    sent += read;
                    var percent = package.TotalBytes <= 0 ? 100 : sent * 100.0 / package.TotalBytes;
                    Progress = Math.Clamp(percent, 0, 99.5);
                    Detail = $"升级包已发送 {DeployPackage.FormatSize(sent)} / {DeployPackage.FormatSize(package.TotalBytes)}";
                }
            }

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

    /// <summary>一发即忘脚本执行完成后触发（参数：从站、是否成功、输出）。</summary>
    public event Action<SlaveConnection, bool, string>? CommandFinished;

    /// <summary>分发阶段（结束进程/前置脚本/清空目录/后置脚本）结果回报（参数：从站、阶段名、是否成功、输出）。</summary>
    public event Action<SlaveConnection, string, bool, string>? DeployStageFinished;

    /// <summary>
    /// 下发一条 CMD 脚本到该从站，一发即忘：不等待执行结果，结果经 CommandFinished 事件回报。
    /// </summary>
    public async Task SendCommandAsync(string script, CancellationToken cancellationToken = default)
    {
        await SendAsync(new Envelope
        {
            Type = MessageTypes.RunScript,
            Stage = "cmd",
            ScriptContent = script,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, default, cancellationToken).ConfigureAwait(false);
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
        _scriptResultSources["cmd"] = source;

        try
        {
            await SendAsync(new Envelope
            {
                Type = MessageTypes.RunScript,
                Stage = "cmd",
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
            _scriptResultSources.TryRemove("cmd", out _);
        }
    }

    /// <summary>下发清空目标目录指令并等待从站执行结果；失败返回 false。</summary>
    private async Task<bool> RunClearTargetAsync(string jobId, CancellationToken token)
    {
        // 先注册等待器再下发，避免从站回包过快时结果被丢弃。
        var source = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptResultSources["clearTarget"] = source;
        Detail = "正在清空从站目标目录…";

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
            Detail = $"{stageName}执行成功";
        }

        // 分发阶段结果回报给宿主（主站界面据此写日志）；CMD 批量脚本走 CommandFinished 通道。
        if (stage != "cmd")
        {
            DeployStageFinished?.Invoke(this, stageName, message.Success, output);
        }

        if (_scriptResultSources.TryRemove(stage, out var source))
        {
            source.TrySetResult(message);
        }
        else if (stage == "cmd")
        {
            // 一发即忘的批量脚本：没有等待器，直接把结果广播出去。
            CommandFinished?.Invoke(this, message.Success, output);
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
                Stage = SlaveStage.Extracting;
                Progress = 0;
                Detail = message.Message ?? "从站正在校验压缩包…";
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
