using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Identity;
using FileDistribution.Core.Master;
using FileDistribution.Core.Slave;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

public sealed class SlaveViewModel : ObservableObject
{
    private static readonly Brush NeutralBrush = MakeBrush("#6B7280");
    private static readonly Brush OkBrush = MakeBrush("#16A34A");
    private static readonly Brush ErrorBrush = MakeBrush("#DC2626");

    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly LogService _log;
    private readonly IDialogService _dialogs;
    private readonly SlaveDiscoveryService _discovery = new();
    private SlaveListener? _listener;
    private SlaveAgent? _agent;
    private CancellationTokenSource? _autoCts;
    private readonly object _sessionGate = new();
    private CancellationTokenSource? _connectAttemptCts;
    private bool _incomingBusy;
    private bool _choiceShown;
    private int _lastCandidateCount;
    private int _emptyScanRounds;
    private DateTime _nextDirectAttemptUtc = DateTime.MinValue;
    private DateTime _nextManualAttemptUtc = DateTime.MinValue;
    private bool _isConnected;
    private bool _isConnecting;
    private bool _isScanning;
    private bool _isAutoConnect = true;
    private string _statusText = "尚未开始扫描";
    private string _statusDetail = string.Empty;
    private string _dropStatus = "尚未拖放任何内容。";
    private SlaveStage _stage = SlaveStage.Waiting;
    private double _progress;
    private string _detail = "未连接";
    private string _lastResultText = "—";
    private bool? _lastResultSuccess;
    private string _targetWarningText = string.Empty;
    private string _slaveDeviceName = SlaveNameStore.Load();

    public SlaveViewModel(AppSettings settings, SettingsService settingsService, LogService log, IDialogService dialogs)
    {
        _settings = settings;
        _settingsService = settingsService;
        _log = log;
        _dialogs = dialogs;

        ToggleAutoConnectCommand = new RelayCommand(ToggleAutoConnect);
        ScanNowCommand = new AsyncRelayCommand(ScanNowAsync);
        ConnectCommand = new AsyncRelayCommand(ConnectToAsync);
        DisconnectCommand = new RelayCommand(Disconnect);
        BrowseTargetCommand = new RelayCommand(BrowseTarget);
        OpenTargetFolderCommand = new RelayCommand(OpenTargetFolder);
        AddManualMasterCommand = new AsyncRelayCommand(AddManualMasterAsync);
        RemoveManualMasterCommand = new RelayCommand(RemoveManualMaster);
        ConnectManualMasterCommand = new AsyncRelayCommand(ConnectManualMasterAsync);

        RefreshManualMasters();
    }

    public ObservableCollection<MasterBeacon> Masters { get; } = new();

    /// <summary>手动添加的主站地址，扫描到主站响应后标记"已发现"。</summary>
    public ObservableCollection<ManualMasterItem> ManualMasters { get; } = new();

    public bool HasManualMasters => ManualMasters.Count > 0;

    public RelayCommand ToggleAutoConnectCommand { get; }

    public AsyncRelayCommand ScanNowCommand { get; }

    public AsyncRelayCommand ConnectCommand { get; }

    public RelayCommand DisconnectCommand { get; }

    public RelayCommand BrowseTargetCommand { get; }

    public RelayCommand OpenTargetFolderCommand { get; }

    public AsyncRelayCommand AddManualMasterCommand { get; }

    public RelayCommand RemoveManualMasterCommand { get; }

    public AsyncRelayCommand ConnectManualMasterCommand { get; }

    public bool IsNotConnecting => !IsConnecting;

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionBrush));
                OnPropertyChanged(nameof(IsNotConnected));
            }
        }
    }

    public bool IsNotConnected => !IsConnected;

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                OnPropertyChanged(nameof(IsNotConnecting));
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set => SetProperty(ref _isScanning, value);
    }

    public bool IsAutoConnect
    {
        get => _isAutoConnect;
        private set
        {
            if (SetProperty(ref _isAutoConnect, value))
            {
                OnPropertyChanged(nameof(AutoConnectButtonText));
            }
        }
    }

    public string AutoConnectButtonText => IsAutoConnect ? "暂停自动连接" : "开始自动扫描";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set => SetProperty(ref _statusDetail, value);
    }

    /// <summary>
    /// 拖放上传的最近一次结果。
    ///
    /// 单独一个属性，不复用 <see cref="StatusDetail"/>——那个字段同时承载扫描与连接状态，
    /// 会被下一轮扫描覆盖，拖放结果就看不到了。
    /// </summary>
    public string DropStatus
    {
        get => _dropStatus;
        private set => SetProperty(ref _dropStatus, value);
    }

    public Brush ConnectionBrush => IsConnected ? OkBrush : NeutralBrush;

    public SlaveStage Stage
    {
        get => _stage;
        private set
        {
            if (SetProperty(ref _stage, value))
            {
                OnPropertyChanged(nameof(StageText));
                OnPropertyChanged(nameof(StageBrush));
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
        private set => SetProperty(ref _detail, value);
    }

    public string LastResultText
    {
        get => _lastResultText;
        private set => SetProperty(ref _lastResultText, value);
    }

    public bool? LastResultSuccess
    {
        get => _lastResultSuccess;
        private set
        {
            if (SetProperty(ref _lastResultSuccess, value))
            {
                OnPropertyChanged(nameof(LastResultBrush));
            }
        }
    }

    public Brush LastResultBrush => LastResultSuccess switch
    {
        true => OkBrush,
        false => ErrorBrush,
        _ => NeutralBrush
    };

    public string StageText => StageVisuals.GetText(Stage);

    public Brush StageBrush => StageVisuals.GetBrush(Stage);

    public string ProgressText => $"{Progress:0}%";

    public string TargetDirectory => _settings.TargetDirectory;

    public bool HasTargetDirectory => !string.IsNullOrWhiteSpace(_settings.TargetDirectory);

    /// <summary>接收目录缺失或非法时的提示，空字符串表示正常。</summary>
    public string TargetWarningText
    {
        get => _targetWarningText;
        private set
        {
            if (SetProperty(ref _targetWarningText, value))
            {
                OnPropertyChanged(nameof(HasTargetWarning));
            }
        }
    }

    public bool HasTargetWarning => !string.IsNullOrWhiteSpace(TargetWarningText);

    public string ScanSummary => Masters.Count switch
    {
        0 => "暂未发现主站",
        1 => "发现 1 个主站",
        _ => $"发现 {Masters.Count} 个主站"
    };

    public bool HasMasters => Masters.Count > 0;

    public bool ShowNoMasterHint => Masters.Count == 0;

    public string ScanHint
    {
        get
        {
            var manual = NetworkHelper.ParseMasterAddresses(_settings.ExtraMasterEndpoints, _settings.TcpPort, out _);
            var manualText = manual.Count > 0
                ? $"；另有 {manual.Count} 个手动主站按填写端口 TCP 直连"
                : string.Empty;
            return $"每 {_settings.ScanIntervalSeconds} 秒扫描本机所有可用网络 · UDP {_settings.DiscoveryPort}（广播 + 网段单播兜底）{manualText}";
        }
    }

    public string ClientName => _settings.ClientName;

    /// <summary>
    /// 本机名称（设备名）的显示文本。
    /// 该名称只能由主站修改，从站这边只读展示。
    /// </summary>
    public string SlaveDeviceName => string.IsNullOrWhiteSpace(_slaveDeviceName)
        ? "本机名称：尚未被主站命名"
        : $"本机名称：{_slaveDeviceName}（由主站指定）";

    /// <summary>刷新本机名称显示。</summary>
    private void RefreshSlaveName(string name)
    {
        var value = (name ?? string.Empty).Trim();
        if (string.Equals(_slaveDeviceName, value, StringComparison.Ordinal))
        {
            return;
        }

        _slaveDeviceName = value;
        OnPropertyChanged(nameof(SlaveDeviceName));
    }

    /// <summary>主站指定了新名称：刷新显示并记入日志。</summary>
    private void OnSlaveNameChanged(string name)
    {
        RefreshSlaveName(name);
        _log.Success($"主站已为本机指定名称：{name}");
    }

    public async Task StartAsync()
    {
        if (_discovery.IsRunning)
        {
            return;
        }

        var manualAddresses = NetworkHelper.ParseMasterAddresses(_settings.ExtraMasterEndpoints, _settings.TcpPort,
            out var invalidAddresses);

        // 手动主站不参与 UDP 发现：它们由自动连接循环按填写的主机和端口直接 TCP 连接。
        _discovery.MastersChanged += OnMastersChanged;
        _discovery.Start(_settings.DiscoveryPort, _settings.ScanIntervalSeconds);
        IsScanning = true;
        IsAutoConnect = true;
        _nextDirectAttemptUtc = DateTime.MinValue;
        _nextManualAttemptUtc = DateTime.MinValue;
        StatusText = "正在扫描局域网主站…";
        StatusDetail = $"UDP 探测端口 {_settings.DiscoveryPort}";
        Detail = "未连接";
        RefreshTargetWarning();

        _autoCts = new CancellationTokenSource();
        _ = AutoConnectLoopAsync(_autoCts.Token);

        _log.Info(manualAddresses.Count == 0
            ? $"从站已启动，扫描本机所有可用网络的广播地址（UDP {_settings.DiscoveryPort}，间隔 {_settings.ScanIntervalSeconds} 秒，广播无应答时自动网段单播兜底）"
            : $"从站已启动，扫描本机所有可用网络（UDP {_settings.DiscoveryPort}），并对 {manualAddresses.Count} 个手动主站按填写端口直接 TCP 连接");

        if (invalidAddresses > 0)
        {
            _log.Warn($"有 {invalidAddresses} 个手动主站地址格式不正确，已忽略（应形如 192.168.1.10 或 master.local:{_settings.TcpPort}）。");
        }

        if (TryGetRememberedBeacon(out var remembered))
        {
            _log.Info($"将优先自动连接上次的主站：{remembered.EndpointText}");
        }

        StartIncomingListener();

        await Task.CompletedTask.ConfigureAwait(true);
    }

    /// <summary>启动从站监听端口，供主站主动连接；端口为 0 时禁用。</summary>
    private void StartIncomingListener()
    {
        var port = _settings.SlaveListenPort;
        if (port <= 0)
        {
            return;
        }

        var listener = new SlaveListener(_log);
        listener.ClientAccepted += HandleIncomingMasterAsync;
        try
        {
            listener.Start(port);
            _listener = listener;
        }
        catch (Exception ex)
        {
            listener.ClientAccepted -= HandleIncomingMasterAsync;
            _log.Warn($"从站监听端口未能启用：{ex.Message}");
        }
    }

    /// <summary>
    /// 处理主站主动发起的入站连接。
    /// 只要本机尚未处于「已连接」状态，就打断当前扫描/主动连接尝试并立即响应主站；
    /// 仅当已经存在活跃会话时拒绝新的入站连接，避免主动/被动连接互相抢占。
    /// </summary>
    private async Task HandleIncomingMasterAsync(TcpClient client)
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SlaveAgent? agent = null;

        void Accept()
        {
            lock (_sessionGate)
            {
                if (IsConnected || _incomingBusy)
                {
                    gate.TrySetResult(false);
                    return;
                }

                var pendingConnect = _connectAttemptCts;
                if (IsConnecting || pendingConnect is not null)
                {
                    _log.Info($"收到主站主动连接（{client.Client.RemoteEndPoint}），打断当前扫描/连接尝试并响应主站。");
                    try
                    {
                        pendingConnect?.Cancel();
                    }
                    catch
                    {
                        // 忽略。
                    }
                }

                agent = AttachNewAgent();
                // 提前登记会话：握手成功后接收循环可能立即触发 Disconnected，
                // OnAgentDisconnectedAsync 依赖 ReferenceEquals(_agent, agent) 才能正确清理。
                _agent = agent;
                _incomingBusy = true;
                IsConnected = false;
                IsConnecting = true;
                StatusText = "正在接受主站主动连接…";
                StatusDetail = client.Client.RemoteEndPoint?.ToString() ?? string.Empty;
                gate.TrySetResult(true);
            }
        }

        if (UiDispatcher.PostAction is null)
        {
            Accept();
        }
        else
        {
            UiDispatcher.Post(Accept);
        }

        if (!await gate.Task.ConfigureAwait(true) || agent is null)
        {
            _log.Warn($"拒绝主站主动连接（{client.Client.RemoteEndPoint}）：本机已有活跃会话。");
            client.Close();
            return;
        }

        var incoming = agent;
        try
        {
            await incoming.AcceptAsync(client, _settings.ClientName, _settings.TargetDirectory)
                .ConfigureAwait(true);
            if (!ReferenceEquals(_agent, incoming))
            {
                await incoming.DisposeAsync().ConfigureAwait(true);
                return;
            }

            IsConnecting = false;
            IsConnected = true;
            Stage = SlaveStage.Waiting;
            Progress = 0;
            Detail = "等待主站指令";
            StatusText = $"已接受主站 {incoming.MasterName} 的主动连接";
            StatusDetail = client.Client.RemoteEndPoint?.ToString() ?? string.Empty;
            RefreshTargetWarning();
            RefreshSlaveName(incoming.SlaveName);
            _log.Success($"已接受主站 {incoming.MasterName} 的主动连接（{StatusDetail}）");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_agent, incoming))
            {
                _agent = null;
                IsConnected = false;
            }

            _log.Warn($"主站主动连接握手失败：{ex.Message}");
            await incoming.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            lock (_sessionGate)
            {
                _incomingBusy = false;
            }

            if (ReferenceEquals(_agent, incoming))
            {
                IsConnecting = false;
            }
        }
    }

    public async Task StopAsync()
    {
        try
        {
            _autoCts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        _autoCts?.Dispose();
        _autoCts = null;

        _discovery.MastersChanged -= OnMastersChanged;
        _discovery.Stop();

        var listener = _listener;
        _listener = null;
        if (listener is not null)
        {
            listener.ClientAccepted -= HandleIncomingMasterAsync;
            await listener.StopAsync().ConfigureAwait(true);
        }

        DisconnectCore("已停止扫描");
        Masters.Clear();
        NotifyMasterCollectionChanged();
        IsScanning = false;
        IsAutoConnect = false;
        StatusDetail = string.Empty;
        _log.Info("从站已停止。");
        await Task.CompletedTask.ConfigureAwait(true);
    }

    /// <summary>
    /// 处理拖入本机窗口的文件/文件夹：上传给主站。
    ///
    /// 落点目录由主站侧决定：主站用它当前鼠标位置所在窗口打开的目录
    /// （资源管理器当前目录，或该程序所在目录），探测不到时主站回退到自己的接收目录。
    /// 因此这里不需要传落点坐标。
    /// </summary>
    public async Task HandleDropAsync(IEnumerable<string> paths)
    {
        var agent = _agent;
        if (agent is null || !agent.IsConnected)
        {
            DropStatus = "尚未连接到主站，无法传送拖入的内容。";
            return;
        }

        var items = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            DropStatus = $"正在向主站传送 {items.Count} 个项目…";

            // 落点：主站按自身鼠标位置解析，坐标传 -1 表示"由主站自行决定"。
            var (accepted, message) = await agent.UploadDroppedFilesAsync(items, -1, -1).ConfigureAwait(true);
            DropStatus = message;
            if (accepted)
            {
                _log.Success(message);
            }
            else
            {
                _log.Warn(message);
            }
        }
        catch (Exception ex)
        {
            DropStatus = $"传送失败：{ex.Message}";
            _log.Warn($"向主站传送拖入内容失败：{ex.Message}");
        }
    }

    /// <summary>退出时同步停止扫描与连接。</summary>
    public void ShutdownImmediate()
    {
        try
        {
            _autoCts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        _discovery.Stop();

        var agent = _agent;
        _agent = null;
        if (agent is null)
        {
            return;
        }

        try
        {
            agent.Disconnect();
            agent.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // 忽略退出异常。
        }
    }

    public void NotifySettingsChanged()
    {
        OnPropertyChanged(nameof(TargetDirectory));
        OnPropertyChanged(nameof(HasTargetDirectory));
        OnPropertyChanged(nameof(ScanHint));
        OnPropertyChanged(nameof(ClientName));
        RefreshTargetWarning();
        RefreshManualMasters();

        if (_agent is not null)
        {
            _agent.TargetDirectory = _settings.TargetDirectory;
            _ = _agent.SendNoticeAsync();
        }
    }

    private void OnTargetDirectoryChangedByMaster(SlaveAgent agent, string path)
    {
        if (!ReferenceEquals(_agent, agent))
        {
            return;
        }

        _settings.TargetDirectory = path;
        _settingsService.Save(_settings);
        NotifySettingsChanged();
        _log.Success($"接收目录已切换为：{path}");
    }

    /// <summary>升级文件已替换、新版本进程已拉起：记录日志并退出旧进程（settings.json 保留）。</summary>
    private async Task OnUpgradeReadyAsync(string newExe)
    {
        _log.Success($"升级完成，即将退出旧进程以切换到新版本：{newExe}");
        StatusText = "升级完成，程序即将重启…";
        StatusDetail = "新版本已启动，将自动重连主站";

        // 留出结果报文与日志输出时间，再退出旧进程。
        await Task.Delay(600).ConfigureAwait(true);
        Application.Current?.Shutdown();
    }

    private void RefreshTargetWarning()
    {
        var path = _settings.TargetDirectory;

        if (string.IsNullOrWhiteSpace(path))
        {
            TargetWarningText = "尚未设置接收目录，请在下方更改，或等待主站下发目录。";
            return;
        }

        var error = DirectoryInstaller.ValidateTargetDirectory(path);
        if (error is not null)
        {
            TargetWarningText = error;
            return;
        }

        TargetWarningText = Directory.Exists(path)
            ? string.Empty
            : $"接收目录不存在：{path}（分发时会自动创建；如需更换可点击“更改目录”或由主站下发）。";
    }

    #region 手动主站列表

    private List<NetworkHelper.MasterAddress> ParseManualAddresses() =>
        new(NetworkHelper.ParseMasterAddresses(_settings.ExtraMasterEndpoints, _settings.TcpPort, out _));

    /// <summary>从配置重建手动主站列表；手动地址只用于 TCP 直连，不参与 UDP 发现。</summary>
    private void RefreshManualMasters(IReadOnlyList<MasterBeacon>? masters = null)
    {
        var addresses = ParseManualAddresses();

        ManualMasters.Clear();
        foreach (var address in addresses)
        {
            ManualMasters.Add(new ManualMasterItem(address.Text));
        }

        OnPropertyChanged(nameof(HasManualMasters));
        UpdateManualOnlineStates(masters ?? Masters.ToList());
    }

    private void UpdateManualOnlineStates(IReadOnlyList<MasterBeacon> masters)
    {
        var agent = _agent;
        foreach (var item in ManualMasters)
        {
            item.IsOnline =
                masters.Any(master => SameHost(master.Host, item.Host) && SamePort(master.Port, item.Port)) ||
                (agent is { IsConnected: true } &&
                 SameHost(agent.MasterHost, item.Host) && SamePort(agent.MasterPort, item.Port));
        }
    }

    private static bool SameHost(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
           (IPAddress.TryParse(left, out var leftIp) &&
            IPAddress.TryParse(right, out var rightIp) &&
            leftIp.Equals(rightIp));

    private static bool SamePort(int left, int right)
        => left <= 0 || right <= 0 || left == right;

    /// <summary>手动主站直接按填写的主机和端口构造连接目标，不经过 UDP 发现。</summary>
    private static MasterBeacon CreateDirectBeacon(NetworkHelper.MasterAddress address) => new()
    {
        Host = address.Host,
        Port = address.Port,
        Name = address.Text,
        LastSeen = DateTime.Now
    };

    /// <summary>
    /// 手动添加主站地址。当前已连接主站时：先断开并优先连接新地址；
    /// 连接失败则回退到原主站，并弹出对话框提示错误信息。
    /// </summary>
    private async Task AddManualMasterAsync()
    {
        var input = _dialogs.PromptText("添加主站",
            $"输入主站地址（IPv4 或域名，可带连接端口，默认端口 {_settings.TcpPort}）：", string.Empty);

        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var addresses = NetworkHelper.ParseMasterAddresses(input, _settings.TcpPort, out var invalid);
        if (invalid > 0 || addresses.Count == 0)
        {
            _dialogs.ShowError("地址无效",
                $"请输入有效的 IPv4 或域名，例如 192.168.1.10、master.local:{_settings.TcpPort}。");
            return;
        }

        var existing = ParseManualAddresses();
        var added = addresses.Where(address => !existing.Any(e =>
            string.Equals(e.Text, address.Text, StringComparison.OrdinalIgnoreCase))).ToList();
        if (added.Count == 0)
        {
            return;
        }

        // 已连接时先记住原主站，便于连接失败时回退。
        var agent = _agent;
        MasterBeacon? previous = null;
        if (agent is not null && agent.IsConnected)
        {
            previous = new MasterBeacon
            {
                Host = agent.MasterHost,
                Port = agent.MasterPort,
                Name = agent.MasterName,
                LastSeen = DateTime.Now
            };
        }

        existing.AddRange(added);
        SaveManualEndpoints(existing,
            $"已添加主站扫描地址：{string.Join("、", added.Select(e => e.Text))}，探测到主站后会自动加入列表。");

        if (previous is null)
        {
            return;
        }

        // 暂停自动连接，避免扫描循环抢先重连其它主站。
        IsAutoConnect = false;
        try
        {
            DisconnectCore("已断开，准备连接手动添加的主站");
            _choiceShown = false;
            await Task.Delay(300).ConfigureAwait(true);

            var target = added[^1];
            var targetText = target.Text;
            StatusText = $"正在连接手动添加的主站 {targetText}…";

            // 手动地址按填写的域名/IP 与端口直接 TCP 连接，不经过 UDP 发现。
            var beacon = CreateDirectBeacon(target);

            await ConnectAsync(beacon, automatic: false).ConfigureAwait(true);

            if (_incomingBusy)
            {
                return;
            }

            if (IsConnected)
            {
                _log.Success($"已切换到手动添加的主站：{_agent?.MasterName ?? beacon.Name}");
                return;
            }

            // 连接失败：回退到原主站。
            _log.Warn($"无法连接手动添加的主站 {targetText}，正在回退到原主站 {previous.Name}…");
            await ConnectAsync(previous, automatic: false).ConfigureAwait(true);

            var restored = IsConnected
                ? $"已恢复连接到原主站：{previous.Name}（{previous.EndpointText}）。"
                : "原主站暂不可达，已恢复自动扫描。";
            _dialogs.ShowError("连接失败", $"无法连接到 {targetText}。{restored}");
        }
        finally
        {
            IsAutoConnect = true;
        }
    }

    private void RemoveManualMaster(object? parameter)
    {
        if (parameter is not ManualMasterItem item)
        {
            return;
        }

        var existing = ParseManualAddresses()
            .Where(e => !string.Equals(e.Text, item.Address, StringComparison.OrdinalIgnoreCase))
            .ToList();

        SaveManualEndpoints(existing, $"已删除主站扫描地址：{item.Address}");
    }

    private void SaveManualEndpoints(List<NetworkHelper.MasterAddress> addresses, string message)
    {
        _settings.ExtraMasterEndpoints = string.Join(Environment.NewLine,
            addresses.Select(e => e.Text));
        _settingsService.Save(_settings);
        RefreshManualMasters();
        OnPropertyChanged(nameof(ScanHint));
        _log.Info(message);

        // 手动列表变化后立即触发一轮直连尝试。
        _nextManualAttemptUtc = DateTime.MinValue;
    }

    #endregion

    private void OnMastersChanged(IReadOnlyList<MasterBeacon> masters) => UiDispatcher.Post(() => ApplyMasters(masters));

    private void ApplyMasters(IReadOnlyList<MasterBeacon> masters)
    {
        Masters.Clear();
        foreach (var master in masters)
        {
            Masters.Add(master);
        }

        UpdateManualOnlineStates(masters);

        if (masters.Count != _lastCandidateCount)
        {
            _lastCandidateCount = masters.Count;
            _choiceShown = false;
        }

        NotifyMasterCollectionChanged();

        if (!IsConnected && !IsConnecting)
        {
            if (masters.Count == 0)
            {
                _emptyScanRounds++;
                // 长时间扫不到时提示最常见的环境原因：防火墙拦掉了主站的单播应答。
                StatusDetail = _emptyScanRounds >= 5
                    ? "未发现主站，持续扫描中…（若主站与本机不在同一台机器，通常是防火墙拦截了发现应答，请在两台机器上都放行本程序的入站通信）"
                    : "未发现主站，持续扫描中…";
            }
            else
            {
                _emptyScanRounds = 0;
                StatusDetail = $"发现 {masters.Count} 个主站，正在选择…";
            }
        }
    }

    private void NotifyMasterCollectionChanged()
    {
        OnPropertyChanged(nameof(ScanSummary));
        OnPropertyChanged(nameof(HasMasters));
        OnPropertyChanged(nameof(ShowNoMasterHint));
    }

    private async Task AutoConnectLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (IsAutoConnect && !IsConnected && !IsConnecting && !_incomingBusy)
                {
                    // 手动添加的主站优先：直连尝试并以结果为准，而不是只依赖 UDP 扫描被动发现。
                    if (DateTime.UtcNow >= _nextManualAttemptUtc)
                    {
                        await TryConnectManualMastersAsync(Masters.ToList()).ConfigureAwait(true);
                    }

                    if (!IsConnected && !IsConnecting && !_incomingBusy)
                    {
                        var candidates = Masters.ToList();
                        if (candidates.Count > 0)
                        {
                            var remembered = FindRemembered(candidates);
                            if (remembered is not null)
                            {
                                await ConnectAsync(remembered, automatic: true).ConfigureAwait(true);
                            }
                            else if (candidates.Count == 1)
                            {
                                await ConnectAsync(candidates[0], automatic: true).ConfigureAwait(true);
                            }
                            else if (!_choiceShown)
                            {
                                _choiceShown = true;
                                StatusText = "发现多个主站，请选择要连接的主站";
                                var pick = _dialogs.PickMaster(candidates);
                                if (pick is not null)
                                {
                                    await ConnectAsync(pick, automatic: false).ConfigureAwait(true);
                                }
                            }
                        }
                        else if (TryGetRememberedBeacon(out var rememberedBeacon) &&
                                 DateTime.UtcNow >= _nextDirectAttemptUtc)
                        {
                            // 尚未扫描到主站时，先直连上次成功连接过的主站。
                            _nextDirectAttemptUtc = DateTime.UtcNow.AddSeconds(15);
                            await ConnectAsync(rememberedBeacon, automatic: true).ConfigureAwait(true);

                            if (!IsConnected && !IsConnecting)
                            {
                                StatusText = "上次的主站暂不可达，继续扫描局域网…";
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"自动连接出现问题：{ex.Message}");
            }

            try
            {
                await Task.Delay(1500, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>构造"上次成功连接的主站"，用于未扫描到主站时直接连接。</summary>
    private bool TryGetRememberedBeacon(out MasterBeacon beacon)
    {
        beacon = null!;
        var host = _settings.RememberedMasterHost;
        var port = _settings.RememberedMasterPort;

        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
        {
            return false;
        }

        beacon = new MasterBeacon
        {
            Host = host,
            Port = port,
            MasterId = _settings.RememberedMasterId,
            Name = host,
            LastSeen = DateTime.Now
        };

        return true;
    }

    /// <summary>
    /// 主动直连手动添加的主站（不依赖 UDP 扫描被动发现）：
    /// 逐个尝试，连通即接入；全部失败则稍后随扫描周期再试。
    /// 已出现在扫描结果中的手动地址交给常规自动连接流程，避免重复探测。
    /// </summary>
    private async Task TryConnectManualMastersAsync(IReadOnlyList<MasterBeacon> candidates)
    {
        _nextManualAttemptUtc = DateTime.UtcNow.AddSeconds(15);

        var manual = ParseManualAddresses();
        if (manual.Count == 0)
        {
            return;
        }

        foreach (var address in manual)
        {
            var endpointText = address.Text;

            // 已被扫描发现的手动地址由常规流程连接，无需重复直连。
            if (candidates.Any(c => SameHost(c.Host, address.Host) && SamePort(c.Port, address.Port)))
            {
                continue;
            }

            if (_incomingBusy || IsConnected || IsConnecting)
            {
                return;
            }

            StatusText = $"正在尝试连接手动添加的主站 {endpointText}…";
            _log.Info($"正在直连手动添加的主站 {endpointText}…");

            // 手动地址按填写的主机和端口直接 TCP 连接，不使用发现端口探测。
            var beacon = CreateDirectBeacon(address);

            await ConnectAsync(beacon, automatic: true).ConfigureAwait(true);

            if (_incomingBusy)
            {
                return;
            }

            if (IsConnected)
            {
                _log.Success($"已连接手动添加的主站：{beacon.Name}（{beacon.Host}:{beacon.Port}）");
                UpdateManualOnlineStates(Masters.ToList());
                return;
            }

            _log.Warn($"手动添加的主站 {endpointText} 暂不可达，继续扫描局域网…");
        }
    }

    /// <summary>
    /// 强制连接指定手动主站：先尝试新地址，成功后才断开原连接只保留这一条；失败则保留原连接。
    /// </summary>
    private async Task ConnectManualMasterAsync(object? parameter)
    {
        if (parameter is not ManualMasterItem item)
        {
            return;
        }

        var address = ParseManualAddresses()
            .FirstOrDefault(a => string.Equals(a.Text, item.Address, StringComparison.OrdinalIgnoreCase));
        if (address is null)
        {
            _dialogs.ShowError("连接失败", $"手动主站 {item.Address} 已不存在，请刷新后重试。");
            RefreshManualMasters();
            return;
        }

        if (IsConnecting)
        {
            return;
        }

        var hadConnection = IsConnected;
        var beacon = CreateDirectBeacon(address);
        StatusText = $"正在强制连接手动主站 {item.Address}…";
        StatusDetail = beacon.EndpointText;
        _log.Info($"正在强制连接手动主站 {item.Address}…");

        await ConnectAsync(beacon, automatic: false, forceSwitch: true).ConfigureAwait(true);

        var connectedToTarget = IsConnected && _agent is not null &&
                                SameHost(_agent.MasterHost, beacon.Host) &&
                                SamePort(_agent.MasterPort, beacon.Port);
        if (!connectedToTarget)
        {
            var hint = hadConnection
                ? "已保留原主站连接。"
                : "请检查地址、端口、访问密钥与防火墙设置。";
            _dialogs.ShowError("连接失败", $"无法连接手动主站 {item.Address}。{hint}");
        }
        else
        {
            _log.Success($"已强制切换到手动主站 {item.Address}，其它连接已断开。");
        }

        UpdateManualOnlineStates(Masters.ToList());
    }

    private MasterBeacon? FindRemembered(IReadOnlyList<MasterBeacon> candidates)
    {
        if (!string.IsNullOrWhiteSpace(_settings.RememberedMasterHost))
        {
            var byEndpoint = candidates.FirstOrDefault(m =>
                string.Equals(m.Host, _settings.RememberedMasterHost, StringComparison.OrdinalIgnoreCase) &&
                m.Port == _settings.RememberedMasterPort);

            if (byEndpoint is not null)
            {
                return byEndpoint;
            }
        }

        if (!string.IsNullOrWhiteSpace(_settings.RememberedMasterId))
        {
            return candidates.FirstOrDefault(m => string.Equals(m.MasterId, _settings.RememberedMasterId,
                StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private async Task ConnectToAsync(object? parameter)
    {
        if (parameter is not MasterBeacon beacon)
        {
            return;
        }

        if (IsConnected)
        {
            DisconnectCore("已断开，准备切换到新的主站");
        }

        await ConnectAsync(beacon, automatic: false).ConfigureAwait(true);
    }

    /// <summary>创建从站会话并绑定全部界面/业务事件；主动连接与接受主站主动连接共用。</summary>
    private SlaveAgent AttachNewAgent()
    {
        var agent = new SlaveAgent(_log)
        {
            TargetDirectory = _settings.TargetDirectory,
            AccessKey = _settings.AccessKey
        };
        agent.StageChanged += (stage, percent, detail) =>
            UiDispatcher.Post(() => OnAgentStageChanged(agent, stage, percent, detail));
        agent.JobCompleted += (success, message) =>
            UiDispatcher.Post(() => OnAgentJobCompleted(agent, success, message));
        agent.Disconnected += reason =>
            UiDispatcher.Post(() => _ = OnAgentDisconnectedAsync(agent, reason));
        agent.TargetDirectoryChanged += path =>
            UiDispatcher.Post(() => OnTargetDirectoryChangedByMaster(agent, path));
        agent.UpgradeReady += script =>
            UiDispatcher.Post(() => _ = OnUpgradeReadyAsync(script));
        agent.DropUploadRejected += reason =>
            UiDispatcher.Post(() => OnDropUploadRejected(reason));
        agent.DropTargetResolved += directory =>
            UiDispatcher.Post(() => OnDropTargetResolved(directory));
        agent.SlaveNameChanged += name =>
            UiDispatcher.Post(() => OnSlaveNameChanged(name));
        return agent;
    }

    private async Task ConnectAsync(MasterBeacon beacon, bool automatic, bool forceSwitch = false)
    {
        if (IsConnecting || (IsConnected && !forceSwitch))
        {
            return;
        }

        SlaveAgent? previous = null;
        var previousAutoConnect = IsAutoConnect;
        if (forceSwitch && IsConnected)
        {
            // 先摘掉旧会话的事件订阅，但保持 TCP 连接不断；新连接成功后才真正断开它。
            previous = _agent;
            _agent = null;
            IsAutoConnect = false;
            _choiceShown = false;
        }

        IsConnecting = true;
        StatusText = automatic ? $"正在自动连接 {beacon.Name}…" : $"正在连接 {beacon.Name}…";
        StatusDetail = beacon.EndpointText;

        var agent = AttachNewAgent();
        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(_autoCts?.Token ?? CancellationToken.None);
        lock (_sessionGate)
        {
            _connectAttemptCts = attemptCts;
        }

        try
        {
            await agent.ConnectAsync(beacon, _settings.ClientName, _settings.TargetDirectory, attemptCts.Token)
                .ConfigureAwait(true);

            // 握手刚完成但主站主动连接已抢先接入：放弃本次结果，保持单会话。
            if (_incomingBusy)
            {
                await agent.DisposeAsync().ConfigureAwait(true);
                return;
            }

            _agent = agent;
            IsConnected = true;
            Stage = SlaveStage.Waiting;
            Progress = 0;
            Detail = "等待主站指令";
            StatusText = $"已连接到主站 {agent.MasterName}";
            StatusDetail = beacon.EndpointText;
            RefreshTargetWarning();
            RefreshSlaveName(agent.SlaveName);

            _settings.RememberedMasterHost = beacon.Host;
            _settings.RememberedMasterPort = beacon.Port;
            _settings.RememberedMasterId = beacon.MasterId;
            _settingsService.Save(_settings);

            _log.Success($"已连接主站 {agent.MasterName}（{beacon.EndpointText}）");

            if (previous is not null)
            {
                _log.Info($"已断开原主站 {previous.MasterHost}:{previous.MasterPort}，仅保留当前连接。");
                previous.Disconnect();
                _ = previous.DisposeAsync().AsTask();
            }
        }
        catch (Exception ex)
        {
            if (_incomingBusy || attemptCts.IsCancellationRequested)
            {
                _log.Info($"主动连接 {beacon.Name} 已被主站主动连接打断。");
                await agent.DisposeAsync().ConfigureAwait(true);
                return;
            }

            _log.Warn($"连接主站 {beacon.Name} 失败：{ex.Message}");
            if (previous is not null)
            {
                // 强制切换失败：恢复原会话，界面继续显示已连接，不让它被当作断开处理。
                _agent = previous;
                IsConnected = true;
                Stage = SlaveStage.Waiting;
                Progress = 0;
                Detail = "等待主站指令";
                StatusText = $"已连接主站 {previous.MasterName}";
                StatusDetail = $"{previous.MasterHost}:{previous.MasterPort}";
                IsAutoConnect = previousAutoConnect;
                _log.Info("强制连接失败，已保留原主站连接。");
            }
            else
            {
                StatusText = "连接失败，稍后自动重试";
                StatusDetail = ex.Message;
            }

            await agent.DisposeAsync().ConfigureAwait(true);
            await Task.Delay(2000).ConfigureAwait(true);
        }
        finally
        {
            lock (_sessionGate)
            {
                if (ReferenceEquals(_connectAttemptCts, attemptCts))
                {
                    _connectAttemptCts = null;
                }
            }

            attemptCts.Dispose();
            if (!_incomingBusy)
            {
                IsConnecting = false;
            }
        }
    }

    /// <summary>主站拒绝了本机的拖放上传：提示原因。</summary>
    private void OnDropUploadRejected(string reason)
    {
        DropStatus = $"主站未接收拖入的内容：{reason}";
        _log.Warn($"主站未接收拖入的内容：{reason}");
    }

    /// <summary>主站请求解析落点目录并已得到结果：记录落点位置。</summary>
    private void OnDropTargetResolved(string directory)
    {
        _log.Info($"落点目录已解析：{directory}");
    }

    private void OnAgentStageChanged(SlaveAgent agent, SlaveStage stage, double percent, string? detail)
    {
        if (!ReferenceEquals(_agent, agent))
        {
            return;
        }

        Stage = stage;
        Progress = percent;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            Detail = detail!;
        }
    }

    private void OnAgentJobCompleted(SlaveAgent agent, bool success, string message)
    {
        if (!ReferenceEquals(_agent, agent))
        {
            return;
        }

        LastResultSuccess = success;
        LastResultText = $"{DateTime.Now:HH:mm:ss}  {message}";
        RefreshTargetWarning();

        if (!success)
        {
            _ = agent.SendNoticeAsync();
        }
    }

    private async Task OnAgentDisconnectedAsync(SlaveAgent agent, string reason)
    {
        if (!ReferenceEquals(_agent, agent))
        {
            return;
        }

        _agent = null;
        IsConnected = false;
        IsConnecting = false;
        Stage = SlaveStage.Waiting;
        Progress = 0;
        _choiceShown = false;

        if (agent.WasKicked)
        {
            IsAutoConnect = false;
            Detail = "主站已剔除本机";
            StatusText = "已被主站移出分发列表";
            StatusDetail = "自动连接已暂停；如需重新连接，请点击“开始自动扫描”或直接从列表中连接。";
        }
        else
        {
            Detail = "连接已断开";
            StatusText = "与主站断开，正在重新扫描…";
            StatusDetail = reason;
            _log.Warn($"与主站断开连接：{reason}");
        }

        await agent.DisposeAsync().ConfigureAwait(true);
    }

    private void Disconnect()
    {
        IsAutoConnect = false;
        DisconnectCore("已断开连接（自动连接已暂停）");
        _choiceShown = false;
    }

    private void DisconnectCore(string status)
    {
        var agent = _agent;
        _agent = null;

        if (agent is not null)
        {
            agent.Disconnect();
            _ = agent.DisposeAsync().AsTask();
        }

        IsConnected = false;
        IsConnecting = false;
        Stage = SlaveStage.Waiting;
        Progress = 0;
        Detail = "未连接";
        StatusText = status;
    }

    private void ToggleAutoConnect()
    {
        IsAutoConnect = !IsAutoConnect;
        _choiceShown = false;

        if (IsAutoConnect)
        {
            _nextDirectAttemptUtc = DateTime.MinValue;
            StatusText = IsConnected ? StatusText : "正在扫描局域网主站…";
            _log.Info("已恢复自动连接。");
        }
        else
        {
            StatusText = IsConnected ? StatusText : "自动连接已暂停";
            _log.Info("已暂停自动连接。");
        }
    }

    private async Task ScanNowAsync()
    {
        try
        {
            await _discovery.ScanOnceAsync(_settings.DiscoveryPort, CancellationToken.None).ConfigureAwait(true);
            StatusDetail = $"上次扫描：{DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            _log.Warn($"手动扫描失败：{ex.Message}");
        }
    }

    private void BrowseTarget()
    {
        var folder = _dialogs.PickFolder(_settings.TargetDirectory);
        if (folder is null)
        {
            return;
        }

        _settings.TargetDirectory = folder;
        _settingsService.Save(_settings);
        NotifySettingsChanged();
        _log.Info($"接收目录已设置为：{folder}");
    }

    private void OpenTargetFolder()
    {
        var path = _settings.TargetDirectory;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _dialogs.ShowError("目录不存在", "请先设置有效的接收目录。");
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

    private static Brush MakeBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
