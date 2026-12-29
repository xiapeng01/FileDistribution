using System.IO;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly IDialogService _dialogs;
    private readonly LogService _log;
    private AppSettings _draft;

    /// <summary>本次保存流程是否已经安排提权重启（避免重复拉起两个实例）。</summary>
    private bool _elevateRelaunchScheduled;

    public SettingsViewModel(AppSettings settings, SettingsService settingsService, IDialogService dialogs,
        LogService log)
    {
        _settings = settings;
        _settingsService = settingsService;
        _dialogs = dialogs;
        _log = log;
        _draft = settings.Clone();

        SaveCommand = new RelayCommand(() => Save());
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke());
        BrowseSourceCommand = new RelayCommand(BrowseSource);
        BrowseTargetCommand = new RelayCommand(BrowseTarget);
        BrowseSingleFileTargetCommand = new RelayCommand(BrowseSingleFileTarget);
        CheckForUpdateCommand = new RelayCommand(() => CheckForUpdateRequested?.Invoke());
    }

    public event Action? Applied;

    public event Action? CloseRequested;

    /// <summary>主站「立即检查更新」按钮：由 MainViewModel 订阅并执行真正的检测。</summary>
    public event Action? CheckForUpdateRequested;

    public RelayCommand SaveCommand { get; }

    public RelayCommand CancelCommand { get; }

    public RelayCommand BrowseSourceCommand { get; }

    public RelayCommand BrowseTargetCommand { get; }

    public RelayCommand BrowseSingleFileTargetCommand { get; }

    /// <summary>主站：立即检查更新（仅主站角色可见/可用）。</summary>
    public RelayCommand CheckForUpdateCommand { get; }

    public bool IsMasterRole
    {
        get => _draft.Role == RunRole.Master;
        set
        {
            if (value)
            {
                _draft.Role = RunRole.Master;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSlaveRole));
                OnPropertyChanged(nameof(ShowMasterSettings));
                OnPropertyChanged(nameof(ShowSlaveSettings));
                OnPropertyChanged(nameof(ShowMasterDiscoverySettings));
            }
        }
    }

    public bool IsSlaveRole
    {
        get => _draft.Role == RunRole.Slave;
        set
        {
            if (value)
            {
                _draft.Role = RunRole.Slave;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsMasterRole));
                OnPropertyChanged(nameof(ShowMasterSettings));
                OnPropertyChanged(nameof(ShowSlaveSettings));
                OnPropertyChanged(nameof(ShowMasterDiscoverySettings));
            }
        }
    }

    /// <summary>主站关心的参数：TCP 端口、发现开关、对外域名、源目录、默认从站目录。</summary>
    public bool ShowMasterSettings => _draft.Role == RunRole.Master;

    /// <summary>主站启用发现时才显示的相关参数。</summary>
    public bool ShowMasterDiscoverySettings => ShowMasterSettings && _draft.EnableDiscovery;

    /// <summary>从站关心的参数：扫描间隔、目标目录、手动主站地址。</summary>
    public bool ShowSlaveSettings => _draft.Role == RunRole.Slave;

    public string ClientName
    {
        get => _draft.ClientName;
        set
        {
            if (_draft.ClientName != value)
            {
                _draft.ClientName = value;
                OnPropertyChanged();
            }
        }
    }

    public string TcpPortText
    {
        get => _draft.TcpPort.ToString();
        set
        {
            if (int.TryParse(value, out var port))
            {
                _draft.TcpPort = port;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>主站在发现应答中对外公布的域名或主机名，留空则只公布本机 IPv4。</summary>
    public string AdvertisedHost
    {
        get => _draft.AdvertisedHost;
        set
        {
            if (_draft.AdvertisedHost != value)
            {
                _draft.AdvertisedHost = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站是否响应从站的 UDP 发现扫描。</summary>
    public bool EnableDiscovery
    {
        get => _draft.EnableDiscovery;
        set
        {
            if (_draft.EnableDiscovery != value)
            {
                _draft.EnableDiscovery = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowMasterDiscoverySettings));
            }
        }
    }

    public string DiscoveryPortText
    {
        get => _draft.DiscoveryPort.ToString();
        set
        {
            if (int.TryParse(value, out var port))
            {
                _draft.DiscoveryPort = port;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>从站监听端口：主站可主动连入；0 表示不启用。</summary>
    public string SlaveListenPortText
    {
        get => _draft.SlaveListenPort.ToString();
        set
        {
            if (int.TryParse(value, out var port))
            {
                _draft.SlaveListenPort = port;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>访问密钥：主站要求从站出示的密钥；为空表示不校验。</summary>
    public string AccessKeyText
    {
        get => _draft.AccessKey;
        set
        {
            _draft.AccessKey = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 主站：远程桌面的独立 UDP 端口。
    /// 0 = 禁用；-1 = 自动协商（从 5179 起扫描空闲端口）；&gt; 0 = 固定端口。
    /// </summary>
    public string RemoteDesktopPortText
    {
        get => _draft.RemoteDesktopPort.ToString();
        set
        {
            if (int.TryParse(value, out var port))
            {
                _draft.RemoteDesktopPort = port;
            }

            OnPropertyChanged();
        }
    }

    public string ScanIntervalText
    {
        get => _draft.ScanIntervalSeconds.ToString();
        set
        {
            if (int.TryParse(value, out var seconds))
            {
                _draft.ScanIntervalSeconds = seconds;
            }

            OnPropertyChanged();
        }
    }

    public string SourceDirectory
    {
        get => _draft.SourceDirectory;
        set
        {
            if (_draft.SourceDirectory != value)
            {
                _draft.SourceDirectory = value;
                OnPropertyChanged();
            }
        }
    }

    public string TargetDirectory
    {
        get => _draft.TargetDirectory;
        set
        {
            if (_draft.TargetDirectory != value)
            {
                _draft.TargetDirectory = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：下发给从站的默认接收目录（不校验是否存在）。</summary>
    public string DefaultSlaveTargetDirectory
    {
        get => _draft.DefaultSlaveTargetDirectory;
        set
        {
            if (_draft.DefaultSlaveTargetDirectory != value)
            {
                _draft.DefaultSlaveTargetDirectory = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：单文件传送目标目录；为空时使用从站自己的接收目录。</summary>
    public string SingleFileTargetDirectory
    {
        get => _draft.SingleFileTargetDirectory;
        set
        {
            if (_draft.SingleFileTargetDirectory != value)
            {
                _draft.SingleFileTargetDirectory = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>从站：附加扫描的主站地址，每行一个 IP 或 IP:端口。</summary>
    public string ExtraMasterEndpoints
    {
        get => _draft.ExtraMasterEndpoints;
        set
        {
            if (_draft.ExtraMasterEndpoints != value)
            {
                _draft.ExtraMasterEndpoints = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：分发前在从站上用 cmd 执行的批处理内容。</summary>
    public string PreDeployScript
    {
        get => _draft.PreDeployScript;
        set
        {
            if (_draft.PreDeployScript != value)
            {
                _draft.PreDeployScript = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：分发前要结束的进程名称关键字。</summary>
    public string KillProcessPattern
    {
        get => _draft.KillProcessPattern;
        set
        {
            if (_draft.KillProcessPattern != value)
            {
                _draft.KillProcessPattern = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：分发完成后在从站上启动的可执行文件。</summary>
    public string PostDeployExecutable
    {
        get => _draft.PostDeployExecutable;
        set
        {
            if (_draft.PostDeployExecutable != value)
            {
                _draft.PostDeployExecutable = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：分发成功后在从站上用 cmd 执行的批处理内容。</summary>
    public string PostDeployScript
    {
        get => _draft.PostDeployScript;
        set
        {
            if (_draft.PostDeployScript != value)
            {
                _draft.PostDeployScript = value;
                OnPropertyChanged();
            }
        }
    }

    public string SettingsFilePath => _settingsService.FilePath;

    /// <summary>从站：以管理员权限启动。开启时若当前未提权，询问用户是否立即保存全部参数并以管理员权限重启。</summary>
    public bool RunAsAdmin
    {
        get => _draft.RunAsAdmin;
        set
        {
            if (_draft.RunAsAdmin == value)
            {
                return;
            }

            _draft.RunAsAdmin = value;
            OnPropertyChanged();

            if (value && !ElevationHelper.IsElevated)
            {
                AskRestartAsAdmin();
            }
        }
    }

    /// <summary>从站：开机自启动。普通模式写注册表 Run 键；管理员模式写最高权限计划任务，登录时不再弹 UAC。</summary>
    public bool AutoStartOnBoot
    {
        get => _draft.AutoStartOnBoot;
        set
        {
            if (_draft.AutoStartOnBoot != value)
            {
                _draft.AutoStartOnBoot = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>主站：启动后自动检查新版本。仅主站角色可见；从站不使用自动升级。</summary>
    public bool AutoUpdateEnabled
    {
        get => _draft.AutoUpdateEnabled;
        set
        {
            if (_draft.AutoUpdateEnabled != value)
            {
                _draft.AutoUpdateEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>开启“以管理员权限启动”时询问是否立即提权重启。</summary>
    private void AskRestartAsAdmin()
    {
        var agreed = _dialogs.Confirm("以管理员权限重启",
            "已开启“以管理员权限启动”。\n\n" +
            "是否立即保存所有参数并以管理员权限重启应用？\n" +
            "（选择“否”则本次仅保留该选项，下次启动从站时自动生效）");

        if (!agreed)
        {
            return;
        }

        if (!Save())
        {
            return;
        }

        // 保存流程里可能已经安排了提权重启（例如同时开启了管理员开机自启动）。
        if (_elevateRelaunchScheduled)
        {
            return;
        }

        if (!ElevationHelper.RelaunchAsAdmin())
        {
            _dialogs.ShowError("重启失败", "未能以管理员权限启动新实例，将继续以当前权限运行；下次启动从站时会再次尝试提权。");
        }
    }

    public void Reset()
    {
        _draft = _settings.Clone();
        OnPropertyChanged(nameof(IsMasterRole));
        OnPropertyChanged(nameof(IsSlaveRole));
        OnPropertyChanged(nameof(ShowMasterSettings));
        OnPropertyChanged(nameof(ShowMasterDiscoverySettings));
        OnPropertyChanged(nameof(ShowSlaveSettings));
        OnPropertyChanged(nameof(ClientName));
        OnPropertyChanged(nameof(TcpPortText));
        OnPropertyChanged(nameof(AdvertisedHost));
        OnPropertyChanged(nameof(EnableDiscovery));
        OnPropertyChanged(nameof(AccessKeyText));
        OnPropertyChanged(nameof(RemoteDesktopPortText));
        OnPropertyChanged(nameof(DiscoveryPortText));
        OnPropertyChanged(nameof(SlaveListenPortText));
        OnPropertyChanged(nameof(ScanIntervalText));
        OnPropertyChanged(nameof(SourceDirectory));
        OnPropertyChanged(nameof(TargetDirectory));
        OnPropertyChanged(nameof(DefaultSlaveTargetDirectory));
        OnPropertyChanged(nameof(SingleFileTargetDirectory));
        OnPropertyChanged(nameof(ExtraMasterEndpoints));
        OnPropertyChanged(nameof(PreDeployScript));
        OnPropertyChanged(nameof(PostDeployScript));
        OnPropertyChanged(nameof(PostDeployExecutable));
        OnPropertyChanged(nameof(KillProcessPattern));
        OnPropertyChanged(nameof(RunAsAdmin));
        OnPropertyChanged(nameof(AutoStartOnBoot));
        OnPropertyChanged(nameof(AutoUpdateEnabled));
    }

    private void BrowseSource()
    {
        var folder = _dialogs.PickFolder(SourceDirectory);
        if (folder is not null)
        {
            SourceDirectory = folder;
        }
    }

    private void BrowseTarget()
    {
        var folder = _dialogs.PickFolder(TargetDirectory);
        if (folder is not null)
        {
            TargetDirectory = folder;
        }
    }

    private void BrowseSingleFileTarget()
    {
        var folder = _dialogs.PickFolder(SingleFileTargetDirectory);
        if (folder is not null)
        {
            SingleFileTargetDirectory = folder;
        }
    }

    private bool Save()
    {
        _draft.SourceDirectory = PathHelper.NormalizeDirectory(_draft.SourceDirectory);
        _draft.TargetDirectory = PathHelper.NormalizeDirectory(_draft.TargetDirectory);
        _draft.DefaultSlaveTargetDirectory = PathHelper.NormalizeDirectory(_draft.DefaultSlaveTargetDirectory);
        _draft.SingleFileTargetDirectory = PathHelper.NormalizeDirectory(_draft.SingleFileTargetDirectory);
        OnPropertyChanged(nameof(SourceDirectory));
        OnPropertyChanged(nameof(TargetDirectory));
        OnPropertyChanged(nameof(DefaultSlaveTargetDirectory));
        OnPropertyChanged(nameof(SingleFileTargetDirectory));

        if (string.IsNullOrWhiteSpace(ClientName))
        {
            _dialogs.ShowError("设置无效", "站点名称不能为空。");
            return false;
        }

        // 发现端口是从站扫描与主站应答共用的参数。主站关闭发现时该字段对主站隐藏，
        // 此时不校验、保留原值，避免隐藏字段阻止保存；从站始终需要这个端口。
        int? discoveryPort = null;
        if (_draft.Role == RunRole.Slave || _draft.EnableDiscovery)
        {
            if (!int.TryParse(DiscoveryPortText, out var parsedPort) || parsedPort is < 1024 or > 65535)
            {
                _dialogs.ShowError("设置无效", "发现端口必须是 1024 - 65535 之间的整数。");
                return false;
            }

            discoveryPort = parsedPort;
        }

        if (_draft.Role == RunRole.Master)
        {
            if (!ValidateMaster(discoveryPort))
            {
                return false;
            }
        }
        else if (!ValidateSlave(discoveryPort ?? _draft.DiscoveryPort))
        {
            return false;
        }

        if (discoveryPort.HasValue)
        {
            _draft.DiscoveryPort = discoveryPort.Value;
        }
        _settings.CopyFrom(_draft);

        if (!_settingsService.Save(_settings))
        {
            _dialogs.ShowError("保存失败", "无法写入配置文件，请检查应用目录的写入权限。");
            return false;
        }

        // 开机自启动：普通模式用注册表 Run 键；从站管理员模式用最高权限计划任务，登录时不再弹 UAC。
        var adminAutoStart = _settings.Role == RunRole.Slave && _settings.RunAsAdmin;
        if (adminAutoStart && _settings.AutoStartOnBoot && !ElevationHelper.IsElevated)
        {
            // 最高权限计划任务只能由提权进程创建：参数已保存，这里立即询问是否提权重启。
            _log.Info("管理员自启动需要提权，将在以管理员权限重启后创建自动启动任务。");
            _log.Success("设置已保存，正在应用…");
            Applied?.Invoke();
            TryRelaunchElevatedForAutoStart();
            return true;
        }

        if (AutoStartHelper.Apply(_settings.AutoStartOnBoot, adminAutoStart, out var autoStartError))
        {
            var mode = adminAutoStart ? "管理员计划任务（登录时不再弹 UAC）" : "当前用户注册表 Run 键";
            _log.Info(_settings.AutoStartOnBoot
                ? $"已设置开机自启动（{mode}）。"
                : "已取消开机自启动。");
        }
        else
        {
            _log.Warn($"开机自启动设置失败：{autoStartError}");
        }

        _log.Success("设置已保存，正在应用…");
        Applied?.Invoke();
        return true;
    }

    /// <summary>管理员开机自启动需要提权：询问用户是否立即以管理员权限重启（重启后自动创建计划任务）。</summary>
    private bool TryRelaunchElevatedForAutoStart()
    {
        var agreed = _dialogs.Confirm("以管理员权限重启",
            "管理员开机自启动需要以管理员权限创建自动启动任务。\n\n" +
            "是否立即以管理员权限重启应用？\n" +
            "（选择“否”则本次不创建自动启动任务，下次以管理员权限启动本程序时自动补建）");

        if (!agreed)
        {
            return false;
        }

        if (!ElevationHelper.RelaunchAsAdmin())
        {
            _dialogs.ShowError("重启失败",
                "未能以管理员权限启动新实例；开机自启动任务将在下次以管理员权限启动本程序时创建。");
            return false;
        }

        _elevateRelaunchScheduled = true;
        return true;
    }

    /// <summary>主站只校验自己关心的参数：TCP 端口、启用发现时的发现端口、源目录存在性、默认从站目录格式。</summary>
    private bool ValidateMaster(int? discoveryPort)
    {
        if (!int.TryParse(TcpPortText, out var tcpPort) || tcpPort is < 1024 or > 65535)
        {
            _dialogs.ShowError("设置无效", "TCP 监听端口必须是 1024 - 65535 之间的整数。");
            return false;
        }

        if (discoveryPort.HasValue && discoveryPort.Value == tcpPort)
        {
            _dialogs.ShowError("设置无效", "TCP 监听端口与发现端口不能相同。");
            return false;
        }

        var advertised = AdvertisedHost.Trim();
        if (advertised.Length > 0 &&
            Uri.CheckHostName(advertised) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
        {
            _dialogs.ShowError("设置无效", "对外域名/主机名格式不正确，请填写域名或主机名，例如 master.local。");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SourceDirectory) && !Directory.Exists(SourceDirectory))
        {
            _dialogs.ShowError("设置无效", "分发源目录不存在。");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(DefaultSlaveTargetDirectory))
        {
            var error = DirectoryInstaller.ValidateTargetDirectory(DefaultSlaveTargetDirectory);
            if (error is not null)
            {
                _dialogs.ShowError("设置无效", $"默认从站接收目录无效：{error}");
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(SingleFileTargetDirectory))
        {
            var error = DirectoryInstaller.ValidateTargetDirectory(SingleFileTargetDirectory);
            if (error is not null)
            {
                _dialogs.ShowError("设置无效", $"单文件目标目录无效：{error}");
                return false;
            }
        }

        _draft.TcpPort = tcpPort;
        _draft.AdvertisedHost = advertised;
        return true;
    }

    /// <summary>从站只校验自己关心的参数：扫描间隔、目标目录格式、附加扫描地址格式。</summary>
    private bool ValidateSlave(int discoveryPort)
    {
        _ = discoveryPort;

        if (!int.TryParse(ScanIntervalText, out var interval) || interval is < 2 or > 600)
        {
            _dialogs.ShowError("设置无效", "扫描间隔必须是 2 - 600 秒之间的整数。");
            return false;
        }

        if (!int.TryParse(SlaveListenPortText, out var listenPort) ||
            (listenPort != 0 && listenPort is < 1024 or > 65535) ||
            (listenPort != 0 && listenPort == discoveryPort))
        {
            _dialogs.ShowError("设置无效",
                $"从站监听端口须为 0（禁用）或 1024 - 65535 之间的整数，且不能与发现端口 {discoveryPort} 相同。");
            return false;
        }

        _draft.SlaveListenPort = listenPort;

        if (!string.IsNullOrWhiteSpace(TargetDirectory))
        {
            var error = DirectoryInstaller.ValidateTargetDirectory(TargetDirectory);
            if (error is not null)
            {
                _dialogs.ShowError("设置无效", error);
                return false;
            }
        }

        var addresses = NetworkHelper.ParseMasterAddresses(ExtraMasterEndpoints, _draft.TcpPort, out var invalidCount);
        if (invalidCount > 0)
        {
            _dialogs.ShowError("设置无效",
                $"有 {invalidCount} 个附加扫描地址格式不正确，请使用“IPv4 或域名[:端口]”，例如 master.local:{_draft.TcpPort}。");
            return false;
        }

        _draft.ExtraMasterEndpoints = string.Join(Environment.NewLine,
            addresses.Select(e => e.Text));
        OnPropertyChanged(nameof(ExtraMasterEndpoints));
        _draft.ScanIntervalSeconds = interval;
        return true;
    }
}
