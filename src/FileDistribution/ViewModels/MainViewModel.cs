using System.Windows;
using FileDistribution.Common;
using FileDistribution.Core;
using FileDistribution.Core.Discovery;
using FileDistribution.Services;
using FileDistribution.Update;

namespace FileDistribution.ViewModels;

public sealed class MainViewModel : ObservableObject, IUpdateHost
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly LogService _log;
    private bool _isSettingsVisible;
    private CancellationTokenSource? _updateCts;

    public MainViewModel(AppSettings settings, SettingsService settingsService, LogService log,
        IDialogService dialogs)
    {
        _settings = settings;
        _settingsService = settingsService;
        _log = log;
        Log = log;

        Master = new MasterViewModel(settings, settingsService, log, dialogs);
        Slave = new SlaveViewModel(settings, settingsService, log, dialogs);
        Settings = new SettingsViewModel(settings, settingsService, dialogs, log);

        Settings.Applied += OnSettingsApplied;
        Settings.CloseRequested += () => IsSettingsVisible = false;
        // 设置页里的「立即检查更新」按钮：真正的检测只在主站角色下执行（见 CheckForUpdateAsync）。
        Settings.CheckForUpdateRequested += () => _ = CheckForUpdateAsync(manual: true);

        OpenSettingsCommand = new RelayCommand(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        CheckForUpdateCommand = new RelayCommand(() => _ = CheckForUpdateAsync(manual: true));
    }

    public MasterViewModel Master { get; }

    public SlaveViewModel Slave { get; }

    public SettingsViewModel Settings { get; }

    public LogService Log { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand CloseSettingsCommand { get; }

    /// <summary>主站头部「检查更新」按钮（从站模式隐藏且不触发）。</summary>
    public RelayCommand CheckForUpdateCommand { get; }

    /// <summary>当前是否主站模式（控制「检查更新」按钮显隐）。</summary>
    public bool IsMaster => _settings.Role == RunRole.Master;

    public bool IsSettingsVisible
    {
        get => _isSettingsVisible;
        private set
        {
            if (SetProperty(ref _isSettingsVisible, value))
            {
                OnPropertyChanged(nameof(CurrentPage));
                OnPropertyChanged(nameof(SettingsButtonText));
            }
        }
    }

    public string SettingsButtonText => IsSettingsVisible ? "返回主页" : "设置";

    public object CurrentPage => IsSettingsVisible
        ? Settings
        : (_settings.Role == RunRole.Master ? Master : (object)Slave);

    public string RoleText => _settings.Role == RunRole.Master ? "主站模式" : "从站模式";

    public string RoleBadgeBrush => _settings.Role == RunRole.Master ? "#2563EB" : "#0D9488";

    public string LocalIpText => NetworkHelper.GetLocalIpv4List();

    public string ClientName => _settings.ClientName;

    public async Task InitializeAsync()
    {
        _log.Info($"应用启动，本机：{_settings.ClientName}（{LocalIpText}），角色：{RoleText}");
        await RestartServicesAsync().ConfigureAwait(true);
    }

    /// <summary>退出时同步停止服务，避免阻塞 UI 线程造成死锁。</summary>
    public void ShutdownImmediate()
    {
        try
        {
            Master.ShutdownImmediate();
        }
        catch
        {
            // 忽略退出异常。
        }

        try
        {
            Slave.ShutdownImmediate();
        }
        catch
        {
            // 忽略退出异常。
        }
    }

    /// <summary>设置按钮在主页与设置页之间切换；离开设置页时丢弃未保存的修改（仅点「保存并应用」才生效）。</summary>
    private void OpenSettings()
    {
        if (IsSettingsVisible)
        {
            CloseSettings();
            return;
        }

        Settings.Reset();
        IsSettingsVisible = true;
    }

    /// <summary>返回主页并丢弃未保存的设置修改。</summary>
    private void CloseSettings()
    {
        if (!IsSettingsVisible)
        {
            return;
        }

        Settings.Reset();
        IsSettingsVisible = false;
        _log.Info("已返回主页，未保存的设置修改已丢弃。");
    }

    private async void OnSettingsApplied()
    {
        try
        {
            await RestartServicesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error($"应用设置失败：{ex.Message}");
        }
    }

    private async Task RestartServicesAsync()
    {
        // 角色或设置变化：取消尚未执行的自动升级检查，避免用旧配置触发。
        _updateCts?.Cancel();
        _updateCts = null;

        IsSettingsVisible = false;
        OnPropertyChanged(nameof(RoleText));
        OnPropertyChanged(nameof(RoleBadgeBrush));
        OnPropertyChanged(nameof(IsMaster));
        OnPropertyChanged(nameof(ClientName));
        OnPropertyChanged(nameof(LocalIpText));
        Master.NotifySettingsChanged();
        Slave.NotifySettingsChanged();

        await Master.StopAsync().ConfigureAwait(true);
        await Slave.StopAsync().ConfigureAwait(true);

        if (_settings.Role == RunRole.Master)
        {
            await Master.StartAsync().ConfigureAwait(true);
            // 只有主站会安排自动升级检查。从站模式不会走到这里，天然隔离。
            ScheduleAutoUpdateCheck();
        }
        else
        {
            await Slave.StartAsync().ConfigureAwait(true);
        }
    }

    // ---------------- 自动升级（仅主站模式） ----------------

    /// <summary>
    /// 安排一次延迟的自动检查：避开启动时的资源竞争，并受 24 小时间隔约束。
    /// 三处守卫确保从站绝不触发：角色判断、开关判断、以及检测入口自身的角色判断。
    /// </summary>
    private void ScheduleAutoUpdateCheck()
    {
        if (_settings.Role != RunRole.Master || !_settings.AutoUpdateEnabled)
        {
            return;
        }

        _updateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8), cts.Token).ConfigureAwait(false);
                await CheckForUpdateAsync(manual: false, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 设置变更或退出时取消，属正常情况。
            }
        });
    }

    /// <summary>
    /// 检查新版本并按需弹出升级对话框。
    /// 关键守卫：只在主站模式下执行；从站由主站被动升级，绝不进入此逻辑。
    /// </summary>
    private async Task CheckForUpdateAsync(bool manual, CancellationToken ct = default)
    {
        if (_settings.Role != RunRole.Master)
        {
            _log.Warn("自动升级仅适用于主站模式，从站由主站被动升级，已忽略检查请求。");
            return;
        }

        var updateSettings = UpdateSettings.Load();
        if (!manual)
        {
            if (!updateSettings.AutoCheck)
            {
                return;
            }
            if (DateTime.Now - updateSettings.LastCheckTime < UpdateSettings.CheckInterval)
            {
                return;
            }
        }

        updateSettings.LastCheckTime = DateTime.Now;
        updateSettings.Save();

        var (state, info) = await UpdateService.CheckAsync(updateSettings.PreferSelfContained, ct)
            .ConfigureAwait(true);

        switch (state)
        {
            case UpdateCheckState.UpdateAvailable when info is not null:
                if (!manual && !string.IsNullOrWhiteSpace(updateSettings.SkippedVersion) &&
                    string.Equals(updateSettings.SkippedVersion, info.Version.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    _log.Info($"发现新版本 {info.Version}，但用户已选择跳过该版本。");
                    return;
                }

                _log.Success($"发现主站新版本 {info.Version}（当前 {BuildInfo.Version}）。");
                if (manual || updateSettings.AutoPrompt)
                {
                    ShowUpdateWindow(info);
                }
                break;

            case UpdateCheckState.UpToDate:
                if (manual) _log.Info("已是最新版本，无需升级。");
                break;

            case UpdateCheckState.Offline:
                if (manual) _log.Warn("无法连接 GitHub，请检查网络后重试。");
                break;

            case UpdateCheckState.Failed:
                if (manual) _log.Warn("检查更新失败，详见自动升级日志。");
                break;
        }
    }

    /// <summary>在 UI 线程显示升级对话框（模态，关闭后返回）。</summary>
    private void ShowUpdateWindow(UpdateInfo info)
    {
        void Show()
        {
            var window = new UpdateWindow(this, info)
            {
                Owner = Application.Current?.MainWindow
            };
            window.ShowDialog();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Show();
        }
        else
        {
            dispatcher.Invoke(Show);
        }
    }

    /// <summary>
    /// IUpdateHost 实现：助手接管前停止网络服务、保存配置、关闭主窗口，
    /// 让升级助手能拿到程序文件的锁。仍带角色守卫，防止被误用。
    /// </summary>
    public async Task PrepareForUpgradeAndExitAsync()
    {
        if (_settings.Role != RunRole.Master)
        {
            return;
        }

        _updateCts?.Cancel();
        _log.Info("主站即将升级，正在停止服务并保存配置…");
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            _log.Error($"升级前保存配置失败：{ex.Message}");
        }

        await Master.StopAsync().ConfigureAwait(true);
        await Slave.StopAsync().ConfigureAwait(true);
        AppLogger.Shutdown();
        Application.Current?.Shutdown();
    }
}
