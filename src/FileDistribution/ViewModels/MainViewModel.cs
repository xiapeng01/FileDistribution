using FileDistribution.Common;
using FileDistribution.Core.Discovery;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly LogService _log;
    private bool _isSettingsVisible;

    public MainViewModel(AppSettings settings, SettingsService settingsService, LogService log,
        IDialogService dialogs)
    {
        _settings = settings;
        _log = log;
        Log = log;

        Master = new MasterViewModel(settings, settingsService, log, dialogs);
        Slave = new SlaveViewModel(settings, settingsService, log, dialogs);
        Settings = new SettingsViewModel(settings, settingsService, dialogs, log);

        Settings.Applied += OnSettingsApplied;
        Settings.CloseRequested += () => IsSettingsVisible = false;

        OpenSettingsCommand = new RelayCommand(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
    }

    public MasterViewModel Master { get; }

    public SlaveViewModel Slave { get; }

    public SettingsViewModel Settings { get; }

    public LogService Log { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand CloseSettingsCommand { get; }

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
        IsSettingsVisible = false;
        OnPropertyChanged(nameof(RoleText));
        OnPropertyChanged(nameof(RoleBadgeBrush));
        OnPropertyChanged(nameof(ClientName));
        OnPropertyChanged(nameof(LocalIpText));
        Master.NotifySettingsChanged();
        Slave.NotifySettingsChanged();

        await Master.StopAsync().ConfigureAwait(true);
        await Slave.StopAsync().ConfigureAwait(true);

        if (_settings.Role == RunRole.Master)
        {
            await Master.StartAsync().ConfigureAwait(true);
        }
        else
        {
            await Slave.StartAsync().ConfigureAwait(true);
        }
    }
}
