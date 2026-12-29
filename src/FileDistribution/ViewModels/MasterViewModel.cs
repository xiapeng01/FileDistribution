using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using FileDistribution.Common;
using FileDistribution.Core;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Master;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

public sealed class MasterViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly LogService _log;
    private readonly IDialogService _dialogs;
    private readonly HashSet<string> _pushedDefaultTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SingleFileRequest> _lastFileRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _lastJobIsSingleFile = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _scriptsSaveCts;
    private MasterServer? _server;
    private string? _lastSingleFilePath;
    private ScriptTargetOption? _selectedFileTarget;
    private SourceDirectoryItem? _selectedSourceDirectory;
    private bool _suppressSourceDirectorySave;
    private bool _isRunning;
    private bool _isPackaging;
    private ScriptTargetOption? _selectedScriptTarget;
    private bool _isSendingScripts;
    private string _statusMessage = "主站尚未启动";
    private string _packageInfo = "尚未生成分发包";
    private string _quickScriptText = string.Empty;
    private ScriptTargetOption? _selectedQuickScriptTarget;
    private bool _isRunningQuickScript;

    public MasterViewModel(AppSettings settings, SettingsService settingsService, LogService log, IDialogService dialogs)
    {
        _settings = settings;
        _settingsService = settingsService;
        _log = log;
        _dialogs = dialogs;

        // 主站目录下不存在 Console 目录时自动创建（用于存放控制台从站升级包），
        // 随后扫描其中的控制台版本作为控制台从站的升级目标版本。
        try
        {
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Console"));
        }
        catch
        {
            // 创建失败（权限等）不影响主站运行，仅控制台从站无法升级。
        }

        SlaveConnection.ConsoleTargetVersion = DetectConsolePackageVersion();

        ConnectSlaveCommand = new AsyncRelayCommand(ConnectSlaveAsync);
        ConnectSlaveCommand.ExecutionFailed += (_, ex) => ReportCommandFailure("主动连接从站", ex);
        DistributeCommand = new AsyncRelayCommand(DistributeAsync);
        DeployOneCommand = new AsyncRelayCommand(DeployOneAsync);
        RetryCommand = new AsyncRelayCommand(RetryAsync);
        KickCommand = new AsyncRelayCommand(KickAsync);
        SetTargetCommand = new AsyncRelayCommand(SetTargetAsync);
        RenameSlaveCommand = new AsyncRelayCommand(RenameSlaveAsync);
        KickCommand.ExecutionFailed += (_, ex) => ReportCommandFailure("剔除从站", ex);
        SetTargetCommand.ExecutionFailed += (_, ex) => ReportCommandFailure("设置接收目录", ex);
        RenameSlaveCommand.ExecutionFailed += (_, ex) => ReportCommandFailure("修改从站名称", ex);
        UpgradeSlaveCommand = new AsyncRelayCommand(UpgradeSlaveAsync,
            p => p is SlaveConnection { NeedsUpgrade: true });
        BrowseSourceCommand = new RelayCommand(BrowseSource);
        OpenSourceFolderCommand = new RelayCommand(OpenSourceFolder);
        ClearFinishedCommand = new RelayCommand(ClearFinished);
        AddScriptCommand = new RelayCommand(AddScript);
        RemoveScriptCommand = new RelayCommand(RemoveScript);
        SendScriptCommand = new AsyncRelayCommand(SendScriptAsync);
        RunBatchCommand = new AsyncRelayCommand(RunBatchAsync);
        RunQuickScriptCommand = new AsyncRelayCommand(RunQuickScriptAsync);
        ClearQuickScriptResultsCommand = new RelayCommand(ClearQuickScriptResults);
        SendSingleFileCommand = new AsyncRelayCommand(SendSingleFileAsync);
        BrowseSingleFileTargetCommand = new RelayCommand(BrowseSingleFileTarget);
        ForceUpgradeAllCommand = new AsyncRelayCommand(ForceUpgradeAllAsync);
        FileTransferCommand = new RelayCommand(OpenFileTransfer);
        RemoteDesktopCommand = new RelayCommand(OpenRemoteDesktop);
        AddSourceDirectoryCommand = new RelayCommand(AddSourceDirectory);
        AddCurrentSourceDirectoryCommand = new RelayCommand(AddCurrentSourceDirectory);
        EditSourceDirectoryCommand = new RelayCommand(EditSourceDirectory);
        RemoveSourceDirectoryCommand = new RelayCommand(RemoveSourceDirectory);

        Slaves.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SlaveCountText));
            OnPropertyChanged(nameof(HasSlaves));
            OnPropertyChanged(nameof(ShowEmptyHint));
            RefreshScriptTargets();
            RefreshFileTargets();
        };

        RefreshScriptTargets();
        RefreshFileTargets();
        LoadScriptsFromSettings();
        LoadSourceDirectoriesFromSettings();

        CommandScripts.CollectionChanged += (_, _) =>
            OnPropertyChanged(nameof(ScriptCountText));
    }

    public ObservableCollection<SlaveConnection> Slaves { get; } = new();

    /// <summary>主站主动连接从站的命令；连上后自动加入从站列表，断开即剔除。</summary>
    public AsyncRelayCommand ConnectSlaveCommand { get; }

    public AsyncRelayCommand DistributeCommand { get; }

    public AsyncRelayCommand DeployOneCommand { get; }

    public AsyncRelayCommand RetryCommand { get; }

    public AsyncRelayCommand KickCommand { get; }

    public AsyncRelayCommand SetTargetCommand { get; }

    /// <summary>为指定从站指定名称（设备名）：只有主站能改，从站负责保存。</summary>
    public AsyncRelayCommand RenameSlaveCommand { get; }

    public AsyncRelayCommand UpgradeSlaveCommand { get; }

    /// <summary>忽略版本号，把所有已连接从站强制更新到主站版本。</summary>
    public AsyncRelayCommand ForceUpgradeAllCommand { get; }

    /// <summary>打开指定从站的双向文件传输窗口。</summary>
    public RelayCommand FileTransferCommand { get; }

    /// <summary>打开指定从站的远程桌面窗口。</summary>
    public RelayCommand RemoteDesktopCommand { get; }

    /// <summary>分发目录列表：新增 / 修改 / 删除。</summary>
    public RelayCommand AddSourceDirectoryCommand { get; }

    /// <summary>把当前分发源目录直接加入列表。</summary>
    public RelayCommand AddCurrentSourceDirectoryCommand { get; }

    public RelayCommand EditSourceDirectoryCommand { get; }

    public RelayCommand RemoveSourceDirectoryCommand { get; }

    public RelayCommand BrowseSourceCommand { get; }

    public RelayCommand OpenSourceFolderCommand { get; }

    public RelayCommand ClearFinishedCommand { get; }

    public RelayCommand AddScriptCommand { get; }

    public RelayCommand RemoveScriptCommand { get; }

    public AsyncRelayCommand SendScriptCommand { get; }

    public AsyncRelayCommand RunBatchCommand { get; }

    /// <summary>执行「快速脚本」输入框中的多行 CMD 脚本，并等待每个从站回传结果。</summary>
    public AsyncRelayCommand RunQuickScriptCommand { get; }

    /// <summary>清空快速脚本的执行结果。</summary>
    public RelayCommand ClearQuickScriptResultsCommand { get; }

    /// <summary>选择单文件传送目标：所有已连接从站或指定从站。</summary>
    public AsyncRelayCommand SendSingleFileCommand { get; }

    public RelayCommand BrowseSingleFileTargetCommand { get; }

    public ObservableCollection<ScriptItem> CommandScripts { get; } = new();

    public ObservableCollection<ScriptTargetOption> ScriptTargets { get; } = new();

    /// <summary>快速脚本的目标下拉项（与脚本列表的目标下拉独立，互不影响）。</summary>
    public ObservableCollection<ScriptTargetOption> QuickScriptTargets { get; } = new();

    public ObservableCollection<ScriptTargetOption> FileTargets { get; } = new();

    public ScriptTargetOption? SelectedFileTarget
    {
        get => _selectedFileTarget;
        set => SetProperty(ref _selectedFileTarget, value);
    }

    public ScriptTargetOption? SelectedScriptTarget
    {
        get => _selectedScriptTarget;
        set => SetProperty(ref _selectedScriptTarget, value);
    }

    public bool IsSendingScripts
    {
        get => _isSendingScripts;
        private set => SetProperty(ref _isSendingScripts, value);
    }

    /// <summary>快速脚本输入框内容（支持多行）。</summary>
    public string QuickScriptText
    {
        get => _quickScriptText;
        set => SetProperty(ref _quickScriptText, value);
    }

    /// <summary>快速脚本的目标从站（所有已连接从站或指定从站）。</summary>
    public ScriptTargetOption? SelectedQuickScriptTarget
    {
        get => _selectedQuickScriptTarget;
        set => SetProperty(ref _selectedQuickScriptTarget, value);
    }

    /// <summary>是否正在执行快速脚本。</summary>
    public bool IsRunningQuickScript
    {
        get => _isRunningQuickScript;
        private set => SetProperty(ref _isRunningQuickScript, value);
    }

    /// <summary>快速脚本的执行结果（每个从站一条）。</summary>
    public ObservableCollection<QuickScriptResult> QuickScriptResults { get; } = new();

    /// <summary>快速脚本结果区的标题文字。</summary>
    public string QuickScriptResultText => QuickScriptResults.Count == 0
        ? "暂无执行结果"
        : $"{QuickScriptResults.Count} 个从站 · {QuickScriptResults.Count(r => r.Success)} 个成功";

    /// <summary>是否显示快速脚本结果区。</summary>
    public bool HasQuickScriptResults => QuickScriptResults.Count > 0;

    public string ScriptCountText => $"{CommandScripts.Count} 条脚本";

    public string SourceDirectory => _settings.SourceDirectory;

    public bool HasSourceDirectory => !string.IsNullOrWhiteSpace(_settings.SourceDirectory);

    /// <summary>可切换的分发目录列表，随配置持久化。</summary>
    public ObservableCollection<SourceDirectoryItem> SourceDirectories { get; } = new();

    public SourceDirectoryItem? SelectedSourceDirectory
    {
        get => _selectedSourceDirectory;
        set => SetProperty(ref _selectedSourceDirectory, value);
    }

    public string SourceDirectoryCountText =>
        SourceDirectories.Count == 0 ? "暂无目录" : $"{SourceDirectories.Count} 个目录";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(RunningText));
                OnPropertyChanged(nameof(RunningBrush));
                OnPropertyChanged(nameof(ShowEmptyHint));
            }
        }
    }

    public bool IsPackaging
    {
        get => _isPackaging;
        private set => SetProperty(ref _isPackaging, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string PackageInfo
    {
        get => _packageInfo;
        private set => SetProperty(ref _packageInfo, value);
    }

    public int SlaveCount => Slaves.Count;

    public string SlaveCountText => Slaves.Count == 0 ? "暂无从站连接" : $"{Slaves.Count} 个从站在线";

    public bool HasSlaves => Slaves.Count > 0;

    public bool ShowEmptyHint => Slaves.Count == 0;

    public string RunningText => IsRunning ? "主站运行中" : "主站未运行";

    public string RunningBrush => IsRunning ? "#16A34A" : "#9CA3AF";

    public string ListenText => _settings.EnableDiscovery
        ? $"监听端口 {_settings.TcpPort} · 发现端口 {_settings.DiscoveryPort} · 本机 {NetworkHelper.GetLocalIpv4List()}"
        : $"监听端口 {_settings.TcpPort} · 发现已关闭 · 本机 {NetworkHelper.GetLocalIpv4List()}";

    public async Task StartAsync()
    {
        if (_server is not null)
        {
            return;
        }

        try
        {
            var server = new MasterServer(_log) { Name = _settings.ClientName };
            server.AccessKey = _settings.AccessKey;
            server.AdvertisedHost = _settings.AdvertisedHost;
            server.EnableDiscovery = _settings.EnableDiscovery;
            server.SessionAdded += OnSessionAdded;
            server.SessionRemoved += OnSessionRemoved;
            server.SessionNotified += OnSessionNotified;
            _pushedDefaultTargets.Clear();
            await server.StartAsync(_settings.TcpPort, _settings.DiscoveryPort, _settings.RemoteDesktopPort)
                .ConfigureAwait(true);
            _server = server;
            IsRunning = true;
            var discoveryText = _settings.EnableDiscovery
                ? $"发现端口 {_settings.DiscoveryPort}"
                : "发现已关闭";
            StatusMessage = $"主站已启动，等待从站连接（TCP {_settings.TcpPort}，{discoveryText}）";
            OnPropertyChanged(nameof(ListenText));
            _log.Success($"主站已启动：TCP {_settings.TcpPort}，{discoveryText}");

            if (!string.IsNullOrEmpty(server.DiscoveryError))
            {
                _log.Warn($"UDP 发现服务启动失败：{server.DiscoveryError}");
            }

            if (!string.IsNullOrEmpty(server.RemoteDesktopError))
            {
                _log.Warn($"远程桌面画面通道未启用：{server.RemoteDesktopError}");
            }
            else if (server.RemoteDesktopEnabled)
            {
                _log.Success($"远程桌面画面通道已就绪（UDP {server.RemoteDesktopPort}）。");
            }
        }
        catch (Exception ex)
        {
            IsRunning = false;
            StatusMessage = ex.Message;
            _log.Error($"主站启动失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 主站主动连接从站的监听端口。
    /// 连接与握手成功后 MasterServer 的 SessionAdded 会自动把从站加入 Slaves，
    /// 断开后 SessionRemoved 会自动剔除；所有功能与被动连接从站完全一样。
    /// </summary>
    private async Task ConnectSlaveAsync()
    {
        var server = _server;
        if (server is null || !server.IsRunning)
        {
            _dialogs.ShowError("主动连接失败", "主站尚未启动，无法主动连接从站。");
            return;
        }

        var input = _dialogs.PromptText("主动连接从站",
            $"输入从站地址（IP 或主机名，可带端口；省略端口时使用默认 {AppSettings.DefaultSlaveListenPort}）：",
            string.Empty);
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var text = input.Trim();
        var host = text;
        var port = AppSettings.DefaultSlaveListenPort;

        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close > 0)
            {
                host = text[1..close];
                var rest = text[(close + 1)..];
                if (rest.StartsWith(':'))
                {
                    if (!int.TryParse(rest[1..], out port) || port is < 1 or > 65535)
                    {
                        _dialogs.ShowError("地址无效", "端口必须是 1 - 65535 之间的整数。");
                        return;
                    }
                }
            }
        }
        else
        {
            var idx = text.LastIndexOf(':');
            if (idx > 0 && int.TryParse(text[(idx + 1)..], out var parsedPort))
            {
                host = text[..idx];
                port = parsedPort;
            }
        }

        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            _dialogs.ShowError("地址无效", "请输入有效的从站地址，例如 192.168.1.20 或 192.168.1.20:5180。");
            return;
        }

        try
        {
            var displayName = await server.ConnectToSlaveAsync(host, port).ConfigureAwait(true);
            StatusMessage = $"已主动连接从站 {displayName}（{host}:{port}）";
            _log.Success($"主动连接从站成功：{displayName}（{host}:{port}）");
        }
        catch (Exception ex)
        {
            _log.Warn($"主动连接从站 {host}:{port} 失败：{ex.Message}");
            _dialogs.ShowError("主动连接失败", $"无法连接从站 {host}:{port}：{ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        var server = _server;
        _server = null;

        if (server is not null)
        {
            server.SessionAdded -= OnSessionAdded;
            server.SessionRemoved -= OnSessionRemoved;
            server.SessionNotified -= OnSessionNotified;
            await server.StopAsync().ConfigureAwait(true);
            _log.Info("主站已停止监听。");
        }

        IsRunning = false;
        StatusMessage = "主站已停止";
        Slaves.Clear();
    }

    /// <summary>退出时同步停止主站服务。</summary>
    public void ShutdownImmediate()
    {
        var server = _server;
        _server = null;
        if (server is null)
        {
            return;
        }

        try
        {
            server.StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // 忽略退出异常。
        }
    }

    public void NotifySettingsChanged()
    {
        OnPropertyChanged(nameof(SourceDirectory));
        OnPropertyChanged(nameof(HasSourceDirectory));
        OnPropertyChanged(nameof(SingleFileTargetDirectory));
        OnPropertyChanged(nameof(ListenText));
    }

    /// <summary>供视图在交互失败时统一提示用户，避免静默无响应。</summary>
    public void ShowError(string title, string message) => _dialogs.ShowError(title, message);

    /// <summary>右键菜单命令抛出未预期异常时记日志并弹窗，不再静默吞掉。</summary>
    private void ReportCommandFailure(string action, Exception ex)
    {
        _log.Error($"[{action}] 操作失败：{ex.Message}");
        _dialogs.ShowError("操作失败", $"{action}失败：{ex.Message}");
    }

    private void OnSessionAdded(SlaveConnection session)
    {
        session.CommandFinished += OnCommandFinished;
        session.DeployStageFinished += OnDeployStageFinished;
        session.DropUploadReceived += OnDropUploadReceived;
        UiDispatcher.Post(() =>
        {
            if (!Slaves.Contains(session))
            {
                Slaves.Add(session);
            }

            OnPropertyChanged(nameof(SlaveCount));
            OnPropertyChanged(nameof(SlaveCountText));

            // 每次新连接都重新以主站目录为准：清掉同 ID 旧会话的标记并立即下发一次。
            _pushedDefaultTargets.Remove(session.Id);
            _ = ApplyDefaultTargetAsync(session);
        });
    }

    private void OnSessionRemoved(SlaveConnection session)
    {
        session.CommandFinished -= OnCommandFinished;
        session.DeployStageFinished -= OnDeployStageFinished;
        session.DropUploadReceived -= OnDropUploadReceived;
        UiDispatcher.Post(() =>
        {
            _pushedDefaultTargets.Remove(session.Id);
            _lastFileRequests.TryRemove(session.Id, out _);
            _lastJobIsSingleFile.TryRemove(session.Id, out _);
            Slaves.Remove(session);
            OnPropertyChanged(nameof(SlaveCount));
            OnPropertyChanged(nameof(SlaveCountText));
        });
    }

    /// <summary>从站把文件拖到主站时，提示落点目录与接收结果。</summary>
    private void OnDropUploadReceived(SlaveConnection session, string directory, bool accepted, string message)
        => UiDispatcher.Post(() =>
        {
            if (accepted)
            {
                _log.Success($"[{session.DisplayName}] {message}");
                StatusMessage = string.IsNullOrEmpty(directory)
                    ? $"来自 {session.DisplayName} 的拖放内容：{message}"
                    : $"来自 {session.DisplayName} 的拖放内容已落到：{directory}";
            }
            else
            {
                _log.Warn($"[{session.DisplayName}] 拖放内容未被接收：{message}");
                StatusMessage = $"来自 {session.DisplayName} 的拖放内容未被接收：{message}";
            }
        });

    /// <summary>分发阶段（结束进程/前置脚本/清空目录/后置脚本）的从站执行结果写入日志面板。</summary>
    private void OnDeployStageFinished(SlaveConnection session, string stageName, bool success, string output)
        => UiDispatcher.Post(() =>
        {
            var text = string.IsNullOrWhiteSpace(output) ? "（无输出）" : output;
            if (success)
            {
                _log.Info($"[{session.DisplayName}] {stageName}：{text}");
            }
            else
            {
                _log.Error($"[{session.DisplayName}] {stageName}失败：{text}");
            }
        });

    private void OnSessionNotified(SlaveConnection session)
        => UiDispatcher.Post(() => _ = ApplyDefaultTargetAsync(session));

    /// <summary>一发即忘脚本的执行结果回报（从站侧脚本完成后异步到达）。</summary>
    private void OnCommandFinished(SlaveConnection session, bool ok, string output)
    {
        if (ok)
        {
            _log.Success($"[{session.DisplayName}] CMD 脚本执行完成：{output}");
        }
        else
        {
            _log.Error($"[{session.DisplayName}] CMD 脚本执行失败：{output}");
        }
    }

    /// <summary>每次连接后都下发主站配置的默认目录：主站目录优先，不采纳从站自报的“已配置”状态。</summary>
    private async Task ApplyDefaultTargetAsync(SlaveConnection session)
    {
        if (!Slaves.Contains(session))
        {
            return;
        }

        var path = _settings.DefaultSlaveTargetDirectory;
        if (string.IsNullOrWhiteSpace(path))
        {
            StatusMessage = "主站未配置默认接收目录，请右键该从站选择“设置目录”为其指定。";
            return;
        }

        // 每次连接只下发一次；从站确认后的 notice 也会走到这里，不能重复下发。
        if (!_pushedDefaultTargets.Add(session.Id))
        {
            return;
        }

        _log.Info($"从站 {session.DisplayName} 已连接，正在下发主站默认目录：{path}");
        var (ok, message) = await session.SetTargetAsync(path).ConfigureAwait(true);

        if (ok)
        {
            _log.Success($"已为从站 {session.DisplayName} 设置接收目录：{path}");
            StatusMessage = $"已为 {session.DisplayName} 设置接收目录";
        }
        else
        {
            // 不自动重试，避免从站反复上报导致循环；用户可手动“设置目录”。
            _log.Warn($"为从站 {session.DisplayName} 下发默认目录失败：{message}");
            StatusMessage = $"为 {session.DisplayName} 下发默认目录失败：{message}";
        }
    }

    /// <summary>主站主页：分发时清空从站目标目录（接收完成并校验通过后执行，保存到配置）。</summary>
    public bool ClearTargetBeforeDeploy
    {
        get => _settings.ClearTargetBeforeDeploy;
        set
        {
            if (_settings.ClearTargetBeforeDeploy == value)
            {
                return;
            }

            _settings.ClearTargetBeforeDeploy = value;
            OnPropertyChanged();
            _settingsService.Save(_settings);
            _log.Info(value
                ? "已开启“分发时清空目标目录”：每次分发会在从站接收完成并校验通过后、清空从站接收目录内容。"
                : "已关闭“分发时清空目标目录”。");
        }
    }

    /// <summary>单文件传送的目标目录；留空时使用从站自己的接收目录。</summary>
    public string SingleFileTargetDirectory
    {
        get => _settings.SingleFileTargetDirectory;
        set
        {
            if (string.Equals(_settings.SingleFileTargetDirectory, value, StringComparison.Ordinal))
            {
                return;
            }

            _settings.SingleFileTargetDirectory = value;
            OnPropertyChanged();
            _settingsService.Save(_settings);
        }
    }

    /// <summary>向单个从站分发（含前置/后置脚本联动）。</summary>
    private async Task DeployToSlaveAsync(SlaveConnection session, DeployPackage package)
    {
        _lastJobIsSingleFile[session.Id] = false;
        await session.DeployAsync(
            package,
            _settings.KillProcessPattern,
            _settings.PreDeployScript,
            _settings.PostDeployScript,
            _settings.PostDeployExecutable,
            ScriptGate,
            _settings.ClearTargetBeforeDeploy).ConfigureAwait(true);
    }

    /// <summary>脚本执行失败时弹出三选一对话框（重试/继续/放弃）。</summary>
    private string ScriptGate(string slaveName, string stageName, string output)
    {
        // gate 在后台线程被调用，弹窗必须回到 UI 线程。
        return Application.Current.Dispatcher.Invoke(() =>
        {
            _log.Warn($"从站 {slaveName} 的{stageName}执行失败：{output}");
            var decision = _dialogs.AskScriptDecision(slaveName, stageName, output);
            _log.Info($"从站 {slaveName} 的{stageName}失败处理：{DecisionText(decision)}");
            StatusMessage = $"从站 {slaveName} {stageName}失败：{DecisionText(decision)}";
            return decision;
        });
    }

    private static string DecisionText(string decision) => decision switch
    {
        "retry" => "重新执行",
        "continue" => "继续执行",
        _ => "放弃"
    };

    /// <summary>
    /// 分发前兜底下发主站默认目录：连接时已下发过则跳过，避免重复覆盖用户中途手动设置的目录。
    /// </summary>
    private async Task EnsureDefaultTargetsAsync(IReadOnlyList<SlaveConnection> targets)
    {
        var defaultTarget = _settings.DefaultSlaveTargetDirectory;
        if (string.IsNullOrWhiteSpace(defaultTarget))
        {
            return;
        }

        foreach (var session in targets)
        {
            // 主站目录优先；连接时已下发过就不再重复，防止覆盖用户中途手动设置的目录。
            if (_pushedDefaultTargets.Contains(session.Id))
            {
                continue;
            }

            _pushedDefaultTargets.Add(session.Id);
            _log.Info($"从站 {session.DisplayName} 分发前补发主站默认目录：{defaultTarget}");

            var (ok, message) = await session.SetTargetAsync(defaultTarget).ConfigureAwait(true);
            if (ok)
            {
                _log.Success($"已为从站 {session.DisplayName} 设置接收目录：{defaultTarget}");
            }
            else
            {
                _log.Warn($"为从站 {session.DisplayName} 下发默认目录失败：{message}");
                StatusMessage = $"为 {session.DisplayName} 下发默认目录失败：{message}";
            }
        }
    }

    /// <summary>手动设置某个从站的实际接收目录。</summary>
    private async Task SetTargetAsync(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            _dialogs.ShowError("操作失败", "未找到对应的从站，请重新右键点击从站卡片后再试。");
            return;
        }
        var initial = !string.IsNullOrWhiteSpace(session.RemoteTargetDirectory)
            ? session.RemoteTargetDirectory
            : _settings.DefaultSlaveTargetDirectory;

        var input = _dialogs.PromptText("设置从站接收目录",
            $"输入 {session.DisplayName} 的接收目录（从站上不存在时会自动创建）：", initial);

        if (input is null)
        {
            return;
        }

        var path = PathHelper.NormalizeDirectory(input);
        var error = DirectoryInstaller.ValidateTargetDirectory(path);
        if (error is not null)
        {
            _dialogs.ShowError("目录无效", error);
            return;
        }

        _log.Info($"正在把从站 {session.DisplayName} 的接收目录设置为：{path}");
        var (ok, message) = await session.SetTargetAsync(path).ConfigureAwait(true);

        if (ok)
        {
            StatusMessage = message;
            _log.Success(message);
        }
        else
        {
            StatusMessage = $"设置接收目录失败：{message}";
            _log.Warn($"设置 {session.DisplayName} 的接收目录失败：{message}");
            _dialogs.ShowError("设置失败", message);
        }
    }

    /// <summary>
    /// 为从站指定名称（设备名）：名称只能由主站修改，从站保存后即使升级也不会丢失。
    /// </summary>
    private async Task RenameSlaveAsync(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            _dialogs.ShowError("操作失败", "未找到对应的从站，请重新右键点击从站卡片后再试。");
            return;
        }

        var initial = session.HasSlaveName ? session.SlaveName : session.Name;
        var input = _dialogs.PromptText("修改从站名称",
            $"输入 {session.DisplayName} 的名称（由主站指定，从站会保存下来）：", initial);

        if (input is null)
        {
            return;
        }

        var name = input.Trim();
        if (name.Length == 0)
        {
            _dialogs.ShowError("名称无效", "名称不能为空。");
            return;
        }

        _log.Info($"正在把从站 {session.DisplayName} 的名称设置为：{name}");
        var (ok, message) = await session.SetSlaveNameAsync(name).ConfigureAwait(true);

        if (ok)
        {
            StatusMessage = message;
            _log.Success(message);
        }
        else
        {
            StatusMessage = $"设置名称失败：{message}";
            _log.Warn($"设置 {session.DisplayName} 的名称失败：{message}");
            _dialogs.ShowError("设置失败", message);
        }
    }

    private void BrowseSource()
    {
        var folder = _dialogs.PickFolder(_settings.SourceDirectory);
        if (folder is null)
        {
            return;
        }

        var normalized = PathHelper.NormalizeDirectory(folder);
        _settings.SourceDirectory = normalized;
        _settingsService.Save(_settings);
        OnPropertyChanged(nameof(SourceDirectory));
        OnPropertyChanged(nameof(HasSourceDirectory));

        // 若该目录已在列表中，顺带选中它，方便后续切换。
        var index = IndexOfSourceDirectory(normalized);
        if (index >= 0)
        {
            SelectedSourceDirectory = SourceDirectories[index];
        }

        _log.Info($"分发源目录已设置为：{normalized}");
    }

    /// <summary>从配置载入分发目录列表。</summary>
    private void LoadSourceDirectoriesFromSettings()
    {
        SourceDirectories.Clear();

        foreach (var setting in _settings.SourceDirectories)
        {
            var path = PathHelper.NormalizeDirectory(setting.Path);
            if (string.IsNullOrWhiteSpace(path) || IndexOfSourceDirectory(path) >= 0)
            {
                continue;
            }

            SourceDirectories.Add(CreateSourceDirectoryItem(setting.Name, path));
        }

        SelectedSourceDirectory =
            SourceDirectories.FirstOrDefault(item =>
                string.Equals(item.Path, _settings.SourceDirectory, StringComparison.OrdinalIgnoreCase))
            ?? SourceDirectories.FirstOrDefault();
        OnPropertyChanged(nameof(SourceDirectoryCountText));
    }

    private SourceDirectoryItem CreateSourceDirectoryItem(string name, string path) =>
        new()
        {
            Name = name,
            Path = path,
            Changed = OnSourceDirectoryItemChanged
        };

    /// <summary>列表项名称编辑落盘；批量修改内部字段时用 _suppressSourceDirectorySave 抑制重复保存。</summary>
    private void OnSourceDirectoryItemChanged()
    {
        if (_suppressSourceDirectorySave)
        {
            return;
        }

        PersistSourceDirectories();
    }

    private int IndexOfSourceDirectory(string path)
    {
        for (var i = 0; i < SourceDirectories.Count; i++)
        {
            if (string.Equals(SourceDirectories[i].Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string DescribeSourceDirectory(SourceDirectoryItem item) =>
        string.IsNullOrWhiteSpace(item.Name) ? item.Path : $"{item.Name}（{item.Path}）";

    private void AddSourceDirectory()
    {
        var initial = SelectedSourceDirectory?.Path ?? _settings.SourceDirectory;
        var folder = _dialogs.PickFolder(initial);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        var path = PathHelper.NormalizeDirectory(folder);
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _dialogs.ShowError("目录无效", $"目录不存在或不可访问：{folder}");
            return;
        }

        var existing = IndexOfSourceDirectory(path);
        if (existing >= 0)
        {
            SelectedSourceDirectory = SourceDirectories[existing];
            StatusMessage = "该目录已在列表中。";
            return;
        }

        var item = CreateSourceDirectoryItem(PathHelper.SuggestName(path), path);
        SourceDirectories.Add(item);
        SelectedSourceDirectory = item;
        PersistSourceDirectories();
        StatusMessage = $"已添加分发目录：{DescribeSourceDirectory(item)}";
        _log.Info($"分发目录列表新增：{path}");
    }

    /// <summary>把上方显示的当前源目录加入列表（已存在时只选中，不重复添加）。</summary>
    private void AddCurrentSourceDirectory()
    {
        var current = PathHelper.NormalizeDirectory(_settings.SourceDirectory);
        if (string.IsNullOrWhiteSpace(current))
        {
            _dialogs.ShowInfo("加入源目录", "当前还没有设置分发源目录，请先点「选择源目录」。");
            return;
        }

        var existing = IndexOfSourceDirectory(current);
        if (existing >= 0)
        {
            SelectedSourceDirectory = SourceDirectories[existing];
            StatusMessage = "当前源目录已在列表中。";
            return;
        }

        var item = CreateSourceDirectoryItem(PathHelper.SuggestName(current), current);
        SourceDirectories.Add(item);
        SelectedSourceDirectory = item;
        PersistSourceDirectories();
        StatusMessage = $"已将当前源目录加入列表：{DescribeSourceDirectory(item)}";
        _log.Info($"分发目录列表加入当前源目录：{current}");
    }

    private void EditSourceDirectory()
    {
        if (SelectedSourceDirectory is not { } current)
        {
            _dialogs.ShowInfo("修改目录", "请先在列表中选择要修改的目录。");
            return;
        }

        var index = IndexOfSourceDirectory(current.Path);
        if (index < 0)
        {
            return;
        }

        var folder = _dialogs.PickFolder(current.Path);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        var path = PathHelper.NormalizeDirectory(folder);
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _dialogs.ShowError("目录无效", $"目录不存在或不可访问：{folder}");
            return;
        }

        var oldPath = current.Path;
        if (string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var existing = IndexOfSourceDirectory(path);
        if (existing >= 0 && existing != index)
        {
            SelectedSourceDirectory = SourceDirectories[existing];
            _dialogs.ShowInfo("目录重复", "列表中已存在同一个目录。");
            return;
        }

        // 名称仍是“目录名”这种默认值时，跟着新路径一起更新；用户自定义的名称保持不变。
        var autoName = string.Equals(current.Name, PathHelper.SuggestName(oldPath),
            StringComparison.OrdinalIgnoreCase);

        _suppressSourceDirectorySave = true;
        try
        {
            current.Path = path;
            if (autoName)
            {
                current.Name = PathHelper.SuggestName(path);
            }
        }
        finally
        {
            _suppressSourceDirectorySave = false;
        }

        SelectedSourceDirectory = current;

        // 如果被修改的正是当前源目录，源目录跟着换成新路径，避免列表与实际配置不一致。
        if (string.Equals(_settings.SourceDirectory, oldPath, StringComparison.OrdinalIgnoreCase))
        {
            _settings.SourceDirectory = path;
            OnPropertyChanged(nameof(SourceDirectory));
            OnPropertyChanged(nameof(HasSourceDirectory));
        }

        PersistSourceDirectories();
        StatusMessage = $"已修改分发目录：{DescribeSourceDirectory(current)}";
        _log.Info($"分发目录列表修改：{oldPath} → {path}");
    }

    private void RemoveSourceDirectory()
    {
        if (SelectedSourceDirectory is not { } current)
        {
            _dialogs.ShowInfo("删除目录", "请先在列表中选择要删除的目录。");
            return;
        }

        var index = IndexOfSourceDirectory(current.Path);
        if (index < 0)
        {
            return;
        }

        SourceDirectories.RemoveAt(index);
        SelectedSourceDirectory = SourceDirectories.Count == 0
            ? null
            : SourceDirectories[Math.Min(index, SourceDirectories.Count - 1)];
        PersistSourceDirectories();
        StatusMessage = $"已从列表移除：{DescribeSourceDirectory(current)}";
        _log.Info($"分发目录列表移除：{current.Path}");
    }

    /// <summary>双击目录列表项：把该项设为分发源目录。</summary>
    public void UseSourceDirectory(SourceDirectoryItem? item)
    {
        if (item is null)
        {
            return;
        }

        var normalized = PathHelper.NormalizeDirectory(item.Path);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!Directory.Exists(normalized))
        {
            _dialogs.ShowError("目录不可用",
                $"目录不存在或不可访问：{normalized}\n可选中该项后点「修改」改用其他目录。");
            return;
        }

        _settings.SourceDirectory = normalized;
        _settingsService.Save(_settings);
        OnPropertyChanged(nameof(SourceDirectory));
        OnPropertyChanged(nameof(HasSourceDirectory));
        SelectedSourceDirectory = item;

        StatusMessage = $"分发源目录已切换为：{DescribeSourceDirectory(item)}";
        _log.Info($"分发源目录已通过目录列表切换为：{normalized}");
    }

    private void PersistSourceDirectories()
    {
        _settings.SourceDirectories = SourceDirectories
            .Select(item => new SourceDirectorySetting
            {
                Name = item.Name.Trim(),
                Path = item.Path
            })
            .ToList();
        _settingsService.Save(_settings);
        OnPropertyChanged(nameof(SourceDirectoryCountText));
    }

    private void OpenSourceFolder()
    {
        var path = _settings.SourceDirectory;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _dialogs.ShowError("目录不存在", "请先设置有效的分发源目录。");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("打开目录失败", ex.Message);
        }
    }

    private async Task DistributeAsync()
    {
        if (!IsRunning || _server is null)
        {
            _dialogs.ShowError("主站未运行", "请先到设置中确认主站已启动。");
            return;
        }

        var targets = Slaves.ToList();
        if (targets.Count == 0)
        {
            _dialogs.ShowError("没有可用的从站", "请等待从站连接后再执行分发。");
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.SourceDirectory) || !Directory.Exists(_settings.SourceDirectory))
        {
            _dialogs.ShowError("目录无效", "分发源目录不存在，请重新设置。");
            return;
        }

        try
        {
            // 每次分发都重新打包：不复用任何历史包，保证从站拿到的是源目录当前内容的精确镜像。
            var package = await BuildPackageAsync().ConfigureAwait(true);
            if (package is null)
            {
                return;
            }

            await EnsureDefaultTargetsAsync(targets).ConfigureAwait(true);

            StatusMessage = $"正在向 {targets.Count} 个从站分发…";
            await Task.WhenAll(targets.Select(s => DeployToSlaveAsync(s, package))).ConfigureAwait(true);

            var completed = targets.Count(s => s.Stage == SlaveStage.Completed);
            var failed = targets.Count(s => s.Stage == SlaveStage.Failed);
            StatusMessage = failed == 0
                ? $"分发完成：{completed}/{targets.Count} 个从站成功"
                : $"分发结束：成功 {completed} 个，失败 {failed} 个";

            if (failed == 0)
            {
                _log.Success(StatusMessage);
            }
            else
            {
                _log.Warn(StatusMessage);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"分发失败：{ex.Message}";
            _log.Error($"分发失败：{ex.Message}");
            _dialogs.ShowError("分发失败", ex.Message);
        }
        finally
        {
            IsPackaging = false;
        }
    }

    /// <summary>只分发到指定的单个从站：每次都重新打包源目录，不复用历史包。</summary>
    private async Task DeployOneAsync(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            return;
        }

        if (!session.CanAcceptJob)
        {
            _dialogs.ShowInfo("无法分发", "该从站正在执行任务或已断开连接。");
            return;
        }

        // 单从站分发同样每次重新打包：保证目标目录是源目录当前内容的精确镜像。
        var package = await BuildPackageAsync().ConfigureAwait(true);
        if (package is null)
        {
            return;
        }

        await EnsureDefaultTargetsAsync(new[] { session }).ConfigureAwait(true);

        StatusMessage = $"正在向从站 {session.DisplayName} 单独分发…";
        await DeployToSlaveAsync(session, package).ConfigureAwait(true);

        StatusMessage = session.Stage == SlaveStage.Completed
            ? $"已分发到从站 {session.DisplayName}"
            : $"向从站 {session.DisplayName} 单独分发失败";
    }

    /// <summary>
    /// 打包源目录生成新的分发包。每次调用都重新打包，绝不复用历史包——
    /// 无论源目录内容是否变化、有无临时文件，分发出去的始终是源目录当前内容的快照。
    /// 失败返回 null。
    /// </summary>
    private async Task<DeployPackage?> BuildPackageAsync()
    {
        if (!IsRunning || _server is null)
        {
            _dialogs.ShowError("主站未运行", "请先到设置中确认主站已启动。");
            return null;
        }

        if (string.IsNullOrWhiteSpace(_settings.SourceDirectory) || !Directory.Exists(_settings.SourceDirectory))
        {
            _dialogs.ShowError("目录无效", "分发源目录不存在，请重新设置。");
            return null;
        }

        IsPackaging = true;
        try
        {
            StatusMessage = "正在打包源目录…";
            _log.Info($"开始打包目录：{_settings.SourceDirectory}");

            var packageDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FileDistribution", "packages");

            var progress = new Progress<string>(text => StatusMessage = text);
            var package = await PackageBuilder.BuildAsync(_settings.SourceDirectory, packageDirectory, progress)
                .ConfigureAwait(true);

            PackageInfo = $"{package.FileName} · {package.SizeText} · SHA256 {package.Sha256[..12]}…";
            _log.Success($"打包完成：{package.FileName}（{package.SizeText}）");
            return package;
        }
        catch (Exception ex)
        {
            StatusMessage = $"打包失败：{ex.Message}";
            _log.Error($"打包失败：{ex.Message}");
            _dialogs.ShowError("打包失败", ex.Message);
            return null;
        }
        finally
        {
            IsPackaging = false;
        }
    }

    /// <summary>把脚本目标下拉框与当前在线从站保持同步。</summary>
    private void RefreshScriptTargets()
    {
        var previous = SelectedScriptTarget?.Slave;
        var previousQuick = SelectedQuickScriptTarget?.Slave;

        ScriptTargets.Clear();
        ScriptTargets.Add(new ScriptTargetOption("所有已连接从站", null));
        foreach (var slave in Slaves)
        {
            ScriptTargets.Add(new ScriptTargetOption(slave.DisplayName, slave));
        }

        SelectedScriptTarget = ScriptTargets.FirstOrDefault(t => t.Slave is not null && t.Slave == previous)
                               ?? ScriptTargets[0];

        QuickScriptTargets.Clear();
        QuickScriptTargets.Add(new ScriptTargetOption("所有已连接从站", null));
        foreach (var slave in Slaves)
        {
            QuickScriptTargets.Add(new ScriptTargetOption(slave.DisplayName, slave));
        }

        SelectedQuickScriptTarget = QuickScriptTargets.FirstOrDefault(t => t.Slave is not null && t.Slave == previousQuick)
                                    ?? QuickScriptTargets[0];
    }

    /// <summary>把单文件传送目标下拉框与当前在线从站保持同步。</summary>
    private void RefreshFileTargets()
    {
        var previous = SelectedFileTarget?.Slave;

        FileTargets.Clear();
        FileTargets.Add(new ScriptTargetOption("所有已连接从站", null));
        foreach (var slave in Slaves)
        {
            FileTargets.Add(new ScriptTargetOption(slave.DisplayName, slave));
        }

        SelectedFileTarget = FileTargets.FirstOrDefault(t => t.Slave is not null && t.Slave == previous)
                             ?? FileTargets[0];
    }

    private void BrowseSingleFileTarget()
    {
        var folder = _dialogs.PickFolder(_settings.SingleFileTargetDirectory);
        if (folder is null)
        {
            return;
        }

        SingleFileTargetDirectory = folder;
        _log.Info($"单文件传送目标目录已设置为：{folder}");
    }

    /// <summary>
    /// 选择一个本地文件并发送到指定从站或所有在线从站：仅传输文件本身，
    /// 不打包、不清空目录，也不执行任何前置/后置脚本或进程操作。
    /// </summary>
    private async Task SendSingleFileAsync()
    {
        if (!IsRunning || _server is null)
        {
            _dialogs.ShowError("主站未运行", "请先到设置中确认主站已启动。");
            return;
        }

        var initialDirectory = string.IsNullOrWhiteSpace(_lastSingleFilePath)
            ? null
            : Path.GetDirectoryName(_lastSingleFilePath);
        var path = _dialogs.PickFile(initialDirectory);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var targetDirectory = _settings.SingleFileTargetDirectory;
        string? resolvedTarget = null;
        if (!string.IsNullOrWhiteSpace(targetDirectory))
        {
            var error = DirectoryInstaller.ValidateTargetDirectory(targetDirectory);
            if (error is not null)
            {
                _dialogs.ShowError("目标目录无效", error);
                return;
            }

            resolvedTarget = PathHelper.NormalizeDirectory(targetDirectory);
        }

        var request = await TryCreateSingleFileRequestAsync(path, resolvedTarget).ConfigureAwait(true);
        if (request is null)
        {
            return;
        }

        _lastSingleFilePath = request.SourcePath;

        List<SlaveConnection> targets;
        if (SelectedFileTarget?.Slave is null)
        {
            targets = Slaves.Where(s => s.CanAcceptJob).ToList();
        }
        else
        {
            var selected = SelectedFileTarget.Slave;
            if (!selected.CanAcceptJob)
            {
                _dialogs.ShowInfo("无法传送", "该从站正在执行任务或已断开连接。");
                return;
            }

            targets = new List<SlaveConnection> { selected };
        }

        if (targets.Count == 0)
        {
            _dialogs.ShowInfo("没有可用的从站", "没有在线且空闲的从站，请等待从站连接或任务结束后再试。");
            return;
        }

        var targetText = resolvedTarget ?? "从站接收目录";
        StatusMessage = $"正在传送单文件 {request.FileName} 到 {targets.Count} 个从站…";
        _log.Info($"开始传送单文件 {request.FileName}（{DeployPackage.FormatSize(request.TotalBytes)}）到 " +
                  $"{targets.Count} 个从站，目标目录：{targetText}");

        await Task.WhenAll(targets.Select(s => SendSingleFileToSlaveAsync(s, request))).ConfigureAwait(true);

        var completed = targets.Count(s => s.Stage == SlaveStage.Completed);
        var failed = targets.Count(s => s.Stage == SlaveStage.Failed);
        StatusMessage = failed == 0
            ? $"单文件传送完成：{completed}/{targets.Count} 个从站成功"
            : $"单文件传送结束：成功 {completed} 个，失败 {failed} 个";

        if (failed == 0)
        {
            _log.Success(StatusMessage);
        }
        else
        {
            _log.Warn(StatusMessage);
        }
    }

    private async Task SendSingleFileToSlaveAsync(SlaveConnection session, SingleFileRequest request)
    {
        // 记住每个从站最近一次任务类型与请求，供列表上的“重试”复用。
        _lastFileRequests[session.Id] = request;
        _lastJobIsSingleFile[session.Id] = true;
        await session.SendSingleFileAsync(request).ConfigureAwait(true);
    }

    /// <summary>校验并读取本地文件，生成带 SHA256 的单文件请求；失败返回 null。</summary>
    private async Task<SingleFileRequest?> TryCreateSingleFileRequestAsync(string path, string? targetDirectory,
        string? jobId = null)
    {
        if (!File.Exists(path))
        {
            _dialogs.ShowError("文件无效", $"文件不存在或不是有效文件：{path}");
            return null;
        }

        long totalBytes;
        string sha256;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            totalBytes = stream.Length;
            var hash = await SHA256.HashDataAsync(stream).ConfigureAwait(true);
            sha256 = Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("文件不可读", ex.Message);
            return null;
        }

        return new SingleFileRequest(Path.GetFullPath(path), Path.GetFileName(path), targetDirectory, totalBytes,
            sha256)
        {
            JobId = jobId ?? Guid.NewGuid().ToString("N")
        };
    }

    /// <summary>启动时从配置载入 CMD 脚本列表。</summary>
    private void LoadScriptsFromSettings()
    {
        foreach (var saved in _settings.CommandScripts)
        {
            if (saved is null || string.IsNullOrWhiteSpace(saved.Text))
            {
                continue;
            }

            var item = new ScriptItem(saved.Text);
            if (int.TryParse(saved.IntervalText, out _) && saved.IntervalText.Trim().Length > 0)
            {
                item.IntervalText = saved.IntervalText;
            }

            HookScriptItem(item);
            CommandScripts.Add(item);
        }
    }

    private void HookScriptItem(ScriptItem item)
        => item.PropertyChanged += OnScriptItemChanged;

    private void OnScriptItemChanged(object? sender, PropertyChangedEventArgs e)
        => ScheduleScriptsSave();

    /// <summary>脚本内容/间隔变化后延迟 600ms 防抖写回配置，避免每个按键都写文件。</summary>
    private void ScheduleScriptsSave()
    {
        _scriptsSaveCts?.Cancel();
        // 注意：不能立即 Dispose——上一次的 Task.Delay(600, token) 可能仍持有该 token，
        // 提前 Dispose 会抛 ObjectDisposedException；旧 CTS 交由 GC 回收。
        var cts = new CancellationTokenSource();
        _scriptsSaveCts = cts;

        // 先在 UI 线程做快照，避免防抖到期时后台线程枚举 ObservableCollection 与用户增删/编辑冲突。
        var snapshot = CommandScripts
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new CommandScriptSetting { Text = s.Text, IntervalText = s.IntervalText })
            .ToList();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600, cts.Token).ConfigureAwait(false);
                PersistScripts(snapshot);
            }
            catch (OperationCanceledException)
            {
                // 已被更新的修改取代。
            }
            catch (Exception ex)
            {
                _log.Error($"保存脚本配置失败：{ex.Message}");
            }
        });
    }

    /// <summary>强制升级从站：GUI 从站打包主站程序目录，控制台从站打包主站目录下 Console\ 内的控制台版本；
    /// 均排除参数文件与临时目录，从站自行替换重启。仅当从站版本低于对应升级包版本时可执行。</summary>
    private async Task UpgradeSlaveAsync(object? parameter)
    {
        if (parameter is not SlaveConnection slave)
        {
            return;
        }

        if (!IsRunning)
        {
            _dialogs.ShowError("主站未运行", "请先启动主站再执行升级。");
            return;
        }

        string appDir;
        string targetVersionText;

        if (slave.IsConsoleClient)
        {
            // 控制台从站：升级源为主站目录下 Console\ 内的完整控制台版本。
            SlaveConnection.ConsoleTargetVersion = DetectConsolePackageVersion();
            if (SlaveConnection.ConsoleTargetVersion is null)
            {
                _dialogs.ShowError("无控制台升级包",
                    "主站目录下未找到 Console\\FileDistribution.SlaveConsole.exe，无法升级控制台从站。");
                return;
            }

            appDir = Path.Combine(AppContext.BaseDirectory, "Console");
            targetVersionText = SlaveConnection.ConsoleTargetVersion.ToString()!;
        }
        else
        {
            appDir = AppContext.BaseDirectory;
            targetVersionText = BuildInfo.Version;
        }

        if (!slave.NeedsUpgrade)
        {
            _dialogs.ShowError("无需升级",
                $"{slave.DisplayName} 的版本（{slave.AppVersion}）不低于升级包版本（{targetVersionText}），无需升级。");
            return;
        }

        if (!Directory.Exists(appDir))
        {
            _dialogs.ShowError("升级源目录无效", $"升级源目录不存在：{appDir}");
            return;
        }

        var packageDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FileDistribution", "packages");

        IsPackaging = true;
        try
        {
            StatusMessage = $"正在打包升级源目录（{targetVersionText}）用于升级 {slave.DisplayName}…";
            _log.Info($"开始打包 {appDir} 用于升级：{slave.DisplayName}（当前版本 {slave.AppVersion} → {targetVersionText}）");

            var progress = new Progress<string>(text => StatusMessage = text);
            var filter = CreateUpgradeFilter(appDir, excludeConsoleDirs: !slave.IsConsoleClient);
            var package = await PackageBuilder.BuildAsync(
                    appDir, packageDirectory, progress, CancellationToken.None,
                    filter, "upgrade")
                .ConfigureAwait(true);

            _log.Info($"升级包已生成：{package.FileName}（{package.SizeText}）");

            StatusMessage = $"正在向 {slave.DisplayName} 发送升级包…";
            await slave.SendUpgradeAsync(package).ConfigureAwait(true);

            if (slave.Stage == SlaveStage.Completed)
            {
                _log.Success($"升级指令已下发给 {slave.DisplayName}：从站将自动退出、替换程序并重启上线。");
                StatusMessage = $"已向 {slave.DisplayName} 下发升级指令，等待其重启上线";
            }
            else
            {
                _log.Error($"升级 {slave.DisplayName} 失败：{slave.ErrorMessage}");
                StatusMessage = $"升级 {slave.DisplayName} 失败：{slave.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            _log.Error($"升级 {slave.DisplayName} 失败：{ex.Message}");
            StatusMessage = $"升级 {slave.DisplayName} 失败：{ex.Message}";
        }
        finally
        {
            IsPackaging = false;
        }
    }

    /// <summary>
    /// 忽略版本号，把所有已连接从站强制更新到主站当前版本：
    /// GUI 从站使用主站程序目录，控制台从站使用主站目录下 Console\ 的版本。
    /// </summary>
    private async Task ForceUpgradeAllAsync()
    {
        if (!IsRunning || _server is null)
        {
            _dialogs.ShowError("主站未运行", "请先启动主站再执行强制更新。");
            return;
        }

        var targets = Slaves.ToList();
        if (targets.Count == 0)
        {
            _dialogs.ShowInfo("没有可更新的从站", "当前没有已连接的从站。");
            return;
        }

        var busy = targets.Where(s => !s.CanAcceptJob).ToList();
        var ready = targets.Where(s => s.CanAcceptJob).ToList();
        if (ready.Count == 0)
        {
            _dialogs.ShowInfo("无法更新", "所有从站都在执行任务，请稍后再试。");
            return;
        }

        if (busy.Count > 0)
        {
            _log.Warn($"以下从站正在执行任务，本次强制更新将跳过：{string.Join("、", busy.Select(s => s.Name))}");
        }

        SlaveConnection.ConsoleTargetVersion = DetectConsolePackageVersion();
        var consoleVersionText = SlaveConnection.ConsoleTargetVersion?.ToString() ?? "无";
        var consoleAppDir = Path.Combine(AppContext.BaseDirectory, "Console");
        var consoleAvailable = SlaveConnection.ConsoleTargetVersion is not null && Directory.Exists(consoleAppDir);

        var guiTargets = ready.Where(s => !s.IsConsoleClient).ToList();
        var consoleTargets = ready.Where(s => s.IsConsoleClient).ToList();
        if (consoleTargets.Count > 0 && !consoleAvailable)
        {
            _log.Warn("主站目录下没有可用的控制台从站升级包（Console\\FileDistribution.SlaveConsole.exe），本次跳过控制台从站。");
            consoleTargets.Clear();
        }

        if (guiTargets.Count == 0 && consoleTargets.Count == 0)
        {
            _dialogs.ShowInfo("没有可更新的从站", "没有可用的从站升级源，无法执行强制更新。");
            return;
        }

        var versionText = consoleTargets.Count > 0
            ? $"GUI {BuildInfo.Version} / 控制台 {consoleVersionText}"
            : BuildInfo.Version;
        var count = guiTargets.Count + consoleTargets.Count;

        if (!_dialogs.Confirm("强制更新全部从站",
                $"将忽略版本号，把 {count} 个已连接从站强制更新到主站版本（{versionText}），从站会自行重启。是否继续？"))
        {
            return;
        }

        var packageDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FileDistribution", "packages");
        var progress = new Progress<string>(text => StatusMessage = text);

        IsPackaging = true;
        try
        {
            DeployPackage? guiPackage = null;
            DeployPackage? consolePackage = null;

            if (guiTargets.Count > 0)
            {
                StatusMessage = $"正在打包主站程序（{BuildInfo.Version}）…";
                _log.Info($"开始打包主站程序目录用于强制更新：{AppContext.BaseDirectory}");
                guiPackage = await PackageBuilder.BuildAsync(
                        AppContext.BaseDirectory, packageDirectory, progress, CancellationToken.None,
                        CreateUpgradeFilter(AppContext.BaseDirectory, excludeConsoleDirs: true), "upgrade")
                    .ConfigureAwait(true);
                _log.Info($"GUI 升级包已生成：{guiPackage.FileName}（{guiPackage.SizeText}）");
            }

            if (consoleTargets.Count > 0)
            {
                StatusMessage = $"正在打包控制台从站（{consoleVersionText}）…";
                _log.Info($"开始打包控制台从站目录用于强制更新：{consoleAppDir}");
                consolePackage = await PackageBuilder.BuildAsync(
                        consoleAppDir, packageDirectory, progress, CancellationToken.None,
                        CreateUpgradeFilter(consoleAppDir, excludeConsoleDirs: false), "upgrade")
                    .ConfigureAwait(true);
                _log.Info($"控制台升级包已生成：{consolePackage.FileName}（{consolePackage.SizeText}）");
            }

            StatusMessage = $"正在向 {count} 个从站强制下发主站版本…";

            var sends = new List<Task<bool>>();
            if (guiPackage is not null)
            {
                sends.AddRange(guiTargets.Select(s => SendForcedUpgradeAsync(s, guiPackage)));
            }

            if (consolePackage is not null)
            {
                sends.AddRange(consoleTargets.Select(s => SendForcedUpgradeAsync(s, consolePackage)));
            }

            var results = await Task.WhenAll(sends).ConfigureAwait(true);
            var completed = results.Count(ok => ok);
            var failed = results.Length - completed;
            StatusMessage = failed == 0
                ? $"强制更新完成：{completed} 个从站已下发升级包，等待重启上线"
                : $"强制更新结束：成功 {completed} 个，失败 {failed} 个";

            if (failed == 0)
            {
                _log.Success(StatusMessage);
            }
            else
            {
                _log.Warn(StatusMessage);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"强制更新失败：{ex.Message}";
            _log.Error($"强制更新失败：{ex.Message}");
            _dialogs.ShowError("强制更新失败", ex.Message);
        }
        finally
        {
            IsPackaging = false;
        }
    }

    private async Task<bool> SendForcedUpgradeAsync(SlaveConnection slave, DeployPackage package)
    {
        _log.Info($"正在向 {slave.DisplayName}（当前版本 {slave.AppVersion}）强制下发主站版本…");
        await slave.SendUpgradeAsync(package).ConfigureAwait(true);

        // 升级成功后从站会自行退出，连接可能已经断开，按“已完成/已断开且无错误”视为成功。
        var ok = string.IsNullOrEmpty(slave.ErrorMessage) &&
                 slave.Stage is (SlaveStage.Completed or SlaveStage.Offline);

        if (ok)
        {
            _log.Success($"已向 {slave.DisplayName} 强制下发升级包，等待其重启上线。");
        }
        else
        {
            _log.Error($"向 {slave.DisplayName} 强制下发升级包失败：{slave.ErrorMessage ?? slave.Detail}");
        }

        return ok;
    }

    /// <summary>升级包文件过滤：排除参数文件与临时目录；打包主站目录时再排除控制台从站部署目录（Console），
    /// 打包 Console 目录本身时不排除。相对路径按打包根目录计算。</summary>
    private static Func<string, bool> CreateUpgradeFilter(string root, bool excludeConsoleDirs)
    {
        return path =>
        {
            var name = Path.GetFileName(path);
            if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("settings.json.tmp", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var relative = Path.GetRelativePath(root, path);
            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

            if (first.Equals("tmp", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 仅在打包主站目录（GUI 从站升级）时排除控制台从站部署目录。
            if (excludeConsoleDirs &&
                (first.Equals("console", StringComparison.OrdinalIgnoreCase) ||
                 first.Equals("slaveconsole", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        };
    }

    /// <summary>扫描主站目录下 Console\FileDistribution.SlaveConsole.exe 的版本号，作为控制台从站的升级目标版本。</summary>
    private static Version? DetectConsolePackageVersion()
    {
        try
        {
            var consoleExe = Path.Combine(
                AppContext.BaseDirectory, "Console", "FileDistribution.SlaveConsole.exe");
            if (!File.Exists(consoleExe))
            {
                return null;
            }

            var info = FileVersionInfo.GetVersionInfo(consoleExe);
            // FileVersion 为纯版本号；ProductVersion 可能带 SDK 附加的 "+提交哈希"，解析不出时回退使用。
            var version = info.FileVersion ?? info.ProductVersion;
            return Version.TryParse(version, out var parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把脚本列表同步进配置并写盘（UI 线程直接调用时现做快照）。</summary>
    private void PersistScripts()
        => PersistScripts(CommandScripts
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new CommandScriptSetting { Text = s.Text, IntervalText = s.IntervalText })
            .ToList());

    private void PersistScripts(IReadOnlyList<CommandScriptSetting> snapshot)
    {
        _settings.CommandScripts = snapshot.ToList();
        _settingsService.Save(_settings);
    }

    private void AddScript()
    {
        var item = new ScriptItem();
        HookScriptItem(item);
        CommandScripts.Add(item);
        PersistScripts();
    }

    private void RemoveScript(object? parameter)
    {
        if (parameter is ScriptItem item)
        {
            item.PropertyChanged -= OnScriptItemChanged;
            CommandScripts.Remove(item);
            PersistScripts();
        }
    }

    private List<SlaveConnection> ResolveScriptTargets()
    {
        if (SelectedScriptTarget?.Slave is { } single)
        {
            return new List<SlaveConnection> { single };
        }

        return Slaves.ToList();
    }

    /// <summary>把列表中选中的一条脚本下发给目标从站执行。</summary>
    private async Task SendScriptAsync(object? parameter)
    {
        if (IsSendingScripts)
        {
            return;
        }

        if (parameter is not ScriptItem item || string.IsNullOrWhiteSpace(item.Text))
        {
            _dialogs.ShowError("无法发送", "脚本内容为空，请先填写一行 CMD 脚本。");
            return;
        }

        var targets = ResolveScriptTargets();
        if (targets.Count == 0)
        {
            _dialogs.ShowError("没有可用的从站", "请等待从站连接后再执行。");
            return;
        }

        IsSendingScripts = true;
        try
        {
            StatusMessage = $"正在向 {targets.Count} 个从站下发脚本：{item.Text}";
            var failed = 0;

            foreach (var slave in targets)
            {
                var (ok, output) = await slave.RunCommandAsync(item.Text).ConfigureAwait(true);
                item.SetResult(slave.DisplayName, ok, output);

                if (ok)
                {
                    _log.Success($"[{slave.DisplayName}] CMD 脚本执行成功：{output}");
                }
                else
                {
                    failed++;
                    _log.Error($"[{slave.DisplayName}] CMD 脚本执行失败：{output}");
                }
            }

            StatusMessage = failed == 0
                ? "CMD 脚本下发完成，全部成功"
                : $"CMD 脚本下发完成，{failed} 个从站执行失败";
        }
        finally
        {
            IsSendingScripts = false;
        }
    }

    /// <summary>把列表中全部脚本按顺序批量下发给目标从站，每条执行完成后等待设定间隔再执行下一条。</summary>
    private async Task RunBatchAsync()
    {
        if (IsSendingScripts)
        {
            return;
        }

        var targets = ResolveScriptTargets();
        if (targets.Count == 0)
        {
            _dialogs.ShowError("没有可用的从站", "请等待从站连接后再执行。");
            return;
        }

        var scripts = CommandScripts.Where(s => !string.IsNullOrWhiteSpace(s.Text)).ToList();
        if (scripts.Count == 0)
        {
            _dialogs.ShowError("脚本列表为空", "请先添加脚本内容。");
            return;
        }

        foreach (var script in scripts)
        {
            if (!script.TryGetIntervalSeconds(out _))
            {
                _dialogs.ShowError("间隔无效",
                    $"脚本“{TruncateForDialog(script.Text)}”的间隔必须是大于等于 0 的整数（秒）。");
                return;
            }
        }

        IsSendingScripts = true;
        try
        {
            StatusMessage = $"开始批量下发 {scripts.Count} 条脚本到 {targets.Count} 个从站（按各条间隔依次执行）…";
            await Task.WhenAll(targets.Select(t => RunBatchOnSlaveAsync(t, scripts)))
                .ConfigureAwait(true);
            StatusMessage = "批量脚本下发完成";
        }
        finally
        {
            IsSendingScripts = false;
        }
    }

    /// <summary>批量下发：一发即忘，不等执行结果；按每条自己的间隔依次发出。</summary>
    private async Task RunBatchOnSlaveAsync(SlaveConnection slave, IReadOnlyList<ScriptItem> scripts)
    {
        for (var i = 0; i < scripts.Count; i++)
        {
            var item = scripts[i];
            _ = item.TryGetIntervalSeconds(out var intervalSeconds);
            _log.Info($"向 {slave.DisplayName} 下发脚本 [{i + 1}/{scripts.Count}]：{item.Text}");

            await slave.SendCommandAsync(item.Text).ConfigureAwait(true);

            // 本条发出后等待它自己的间隔再发下一条（最后一条不等待）；执行结果经 CommandFinished 异步回报。
            if (i < scripts.Count - 1 && intervalSeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds)).ConfigureAwait(true);
            }
        }
    }

    /// <summary>
    /// 执行「快速脚本」输入框里的多行 CMD 脚本：逐个下发给目标从站并等待执行结果，
    /// 结果（含标准输出、错误输出、退出码与执行身份）回显在结果面板，同时写入日志。
    /// </summary>
    private async Task RunQuickScriptAsync()
    {
        if (IsRunningQuickScript)
        {
            return;
        }

        var script = QuickScriptText;
        if (string.IsNullOrWhiteSpace(script))
        {
            _dialogs.ShowError("无法执行", "请先填写要执行的 CMD 脚本内容。");
            return;
        }

        var targets = SelectedQuickScriptTarget?.Slave is { } single
            ? new List<SlaveConnection> { single }
            : Slaves.ToList();

        if (targets.Count == 0)
        {
            _dialogs.ShowError("没有可用的从站", "请等待从站连接后再执行。");
            return;
        }

        IsRunningQuickScript = true;
        QuickScriptResults.Clear();
        NotifyQuickScriptResultChanged();

        try
        {
            StatusMessage = $"正在向 {targets.Count} 个从站下发脚本…";
            var failed = 0;

            foreach (var slave in targets)
            {
                var started = DateTime.UtcNow;
                var (ok, output) = await slave.RunCommandAsync(script).ConfigureAwait(true);
                var elapsed = DateTime.UtcNow - started;

                AddQuickScriptResult(new QuickScriptResult(slave.DisplayName, ok, output, elapsed));

                if (ok)
                {
                    _log.Success($"[{slave.DisplayName}] CMD 脚本执行成功（{elapsed.TotalSeconds:0.0} 秒）：{output}");
                }
                else
                {
                    failed++;
                    _log.Error($"[{slave.DisplayName}] CMD 脚本执行失败（{elapsed.TotalSeconds:0.0} 秒）：{output}");
                }
            }

            StatusMessage = failed == 0
                ? "脚本执行完成，全部成功"
                : $"脚本执行完成，{failed} 个从站执行失败";
        }
        finally
        {
            IsRunningQuickScript = false;
        }
    }

    private void AddQuickScriptResult(QuickScriptResult result)
    {
        UiDispatcher.Post(() =>
        {
            QuickScriptResults.Add(result);
            NotifyQuickScriptResultChanged();
        });
    }

    private void NotifyQuickScriptResultChanged()
    {
        OnPropertyChanged(nameof(QuickScriptResultText));
        OnPropertyChanged(nameof(HasQuickScriptResults));
    }

    private void ClearQuickScriptResults()
    {
        QuickScriptResults.Clear();
        NotifyQuickScriptResultChanged();
    }

    private static string TruncateForDialog(string text)
        => text.Length > 30 ? text[..30] + "…" : text;

    private async Task RetryAsync(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            return;
        }

        if (!session.CanAcceptJob)
        {
            _dialogs.ShowInfo("无法重试", "该从站正在执行任务或已断开连接。");
            return;
        }

        // 该从站最近一次是单文件传送时，重试只重发这个文件，不走打包与前后置脚本。
        if (_lastJobIsSingleFile.TryGetValue(session.Id, out var lastWasFile) && lastWasFile &&
            _lastFileRequests.TryGetValue(session.Id, out var fileRequest))
        {
            if (!File.Exists(fileRequest.SourcePath))
            {
                _dialogs.ShowError("源文件不存在", $"单文件源文件已不存在：{fileRequest.SourcePath}");
                return;
            }

            // 重新读取源文件：内容未变化时沿用原 JobId 和从站已收分片，内容变化则换新 JobId 从头传。
            var refreshed = await TryCreateSingleFileRequestAsync(
                fileRequest.SourcePath, fileRequest.TargetDirectory).ConfigureAwait(true);
            if (refreshed is null)
            {
                return;
            }

            var canResume = refreshed.TotalBytes == fileRequest.TotalBytes &&
                            string.Equals(refreshed.Sha256, fileRequest.Sha256, StringComparison.OrdinalIgnoreCase);
            var retryRequest = refreshed with
            {
                JobId = canResume ? fileRequest.JobId : Guid.NewGuid().ToString("N"),
                AttemptResume = canResume
            };

            _log.Info(canResume
                ? $"正在从断点重试向 {session.DisplayName} 传送单文件：{fileRequest.FileName}"
                : $"源文件已变化，改为完整重传：{fileRequest.FileName} → {session.DisplayName}");
            StatusMessage = canResume
                ? $"正在从断点重试向 {session.DisplayName} 传送单文件…"
                : $"正在重新向 {session.DisplayName} 传送单文件…";
            await SendSingleFileToSlaveAsync(session, retryRequest).ConfigureAwait(true);

            StatusMessage = session.Stage == SlaveStage.Completed
                ? $"单文件重试成功：{session.DisplayName}"
                : $"单文件重试失败：{session.DisplayName}";
            return;
        }

        // 整包重试同样重新打包：重试分发的必须是源目录当前内容，
        // 否则源目录改动后重试仍会写入旧快照，目标目录无法成为精确镜像。
        var package = await BuildPackageAsync().ConfigureAwait(true);
        if (package is null)
        {
            return;
        }

        _log.Info($"正在重试从站 {session.DisplayName}…");
        StatusMessage = $"正在重试从站 {session.DisplayName}…";
        await DeployToSlaveAsync(session, package).ConfigureAwait(true);

        StatusMessage = session.Stage == SlaveStage.Completed
            ? $"从站 {session.DisplayName} 重试成功"
            : $"从站 {session.DisplayName} 重试失败";
    }

    private async Task KickAsync(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            _dialogs.ShowError("操作失败", "未找到对应的从站，请重新右键点击从站卡片后再试。");
            return;
        }

        if (_server is null)
        {
            _dialogs.ShowError("操作失败", "主站服务尚未启动，无法剔除从站。");
            return;
        }

        if (!_dialogs.Confirm("移出从站", $"确定要把 {session.DisplayName}（{session.RemoteAddress}）从分发列表中移除吗？"))
        {
            return;
        }

        _log.Warn($"正在移除从站：{session.DisplayName}（{session.RemoteAddress}）");
        await _server.KickAsync(session).ConfigureAwait(true);
        Slaves.Remove(session);
        OnPropertyChanged(nameof(SlaveCount));
        OnPropertyChanged(nameof(SlaveCountText));
    }

    /// <summary>打开指定从站的文件传输窗口；从站忙或断线时不打开，避免影响正在执行的任务。</summary>
    private void OpenFileTransfer(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            return;
        }

        if (!session.CanAcceptJob)
        {
            _dialogs.ShowInfo("无法传输文件", "该从站正在执行任务或已断开连接，请稍后再试。");
            return;
        }

        try
        {
            _dialogs.ShowFileTransfer(session);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("打开文件传输失败", ex.Message);
        }
    }

    private void OpenRemoteDesktop(object? parameter)
    {
        if (parameter is not SlaveConnection session)
        {
            return;
        }

        var server = _server;
        if (server is null || !server.RemoteDesktopEnabled)
        {
            _dialogs.ShowInfo("无法开启远程桌面",
                server is null
                    ? "主站尚未启动，请先启动主站。"
                    : "远程桌面画面通道未启用。请在设置中把「远程桌面端口」设为自动协商或指定一个空闲端口。");
            return;
        }

        try
        {
            _dialogs.ShowRemoteDesktop(server, session, _log);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("打开远程桌面失败", ex.Message);
        }
    }

    private void ClearFinished()
    {
        foreach (var session in Slaves.Where(s => s.Stage is SlaveStage.Completed or SlaveStage.Failed).ToList())
        {
            Slaves.Remove(session);
        }
    }
}
