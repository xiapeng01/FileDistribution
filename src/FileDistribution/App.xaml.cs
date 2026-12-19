using System.Windows;
using System.Windows.Threading;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Remote;
using FileDistribution.Services;
using FileDistribution.Update;
using FileDistribution.ViewModels;
using FileDistribution.Views;

namespace FileDistribution;

public partial class App : Application
{
    private MainViewModel? _main;
    private SettingsService? _settingsService;
    private AppSettings? _settings;
    /// <summary>是否以升级助手模式启动（该模式不创建主窗口、不初始化网络）。</summary>
    private bool _helperMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 升级助手模式分流：必须放在任何窗口创建、网络监听、开机自启动登记之前。
        // 助手由主站自动升级流程从「暂存目录里的新版 exe」拉起，只做覆盖与重启。
        // 该模式与主站/从站角色无关，但只有主站自动升级代码会启动它；
        // 从站由主站被动升级，其升级链路（SlaveAgent.RunUpgradeAsync）不依赖本分支。
        if (UpdateHelper.IsHelperMode(e.Args))
        {
            _helperMode = true;
            if (!UpdateHelper.TryGetArgs(e.Args, out var staging, out var target,
                    out var mainPid, out var noLaunch, out var elevated))
            {
                AppLogger.Error("升级助手：参数无效", nameof(OnStartup));
                Shutdown(2);
                return;
            }

            Shutdown(UpdateHelper.Run(staging, target, mainPid, noLaunch, elevated));
            return;
        }

        // 远程桌面：尽早启用 Per-Monitor DPI 感知，否则采集到的画面会被降采样。
        RdScreenCapture.EnsureDpiAwareness();

        // 共享层不引用 WPF，由 GUI 宿主注入 UI 线程封送器（控制台从站不注入）。
        UiDispatcher.PostAction = callback =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                callback();
                return;
            }

            dispatcher.BeginInvoke(callback);
        };

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 清理上次运行残留在 exe 目录 tmp 下的过期临时文件。
        TempPaths.CleanStale();

        var log = new LogService();
        _settingsService = new SettingsService(log);
        _settings = _settingsService.Load();
        var dialogs = new DialogService();

        // 开机自启动登记与当前设置保持一致：
        // 从站且开启“以管理员权限启动”时使用最高权限计划任务，避免登录时弹 UAC；
        // 普通模式仍使用当前用户注册表 Run 键。
        var adminAutoStart = _settings.Role == RunRole.Slave && _settings.RunAsAdmin;
        var willElevateLater = adminAutoStart && _settings.AutoStartOnBoot && !ElevationHelper.IsElevated;
        if (!Common.AutoStartHelper.Apply(_settings.AutoStartOnBoot, adminAutoStart, out var autoStartError) &&
            !string.IsNullOrWhiteSpace(autoStartError) && !willElevateLater)
        {
            log.Warn($"同步开机自启动设置失败：{autoStartError}");
        }

        // 开机自启动标记：任务计划程序已按最高权限拉起本进程，此时不再做任何提权，
        // 因此登录自启动过程中不会出现 UAC 弹窗。
        var startedByAutoStart = e.Args.Any(arg =>
            string.Equals(arg, Common.AutoStartHelper.AutoStartArgument, StringComparison.OrdinalIgnoreCase));

        // 从站且开启“以管理员权限启动”但当前未提权时，自动以管理员权限重启（UAC 确认）。
        if (startedByAutoStart)
        {
            if (!ElevationHelper.IsElevated)
            {
                log.Warn("开机自启动未取得管理员权限，本次以当前用户权限运行。");
            }
        }
        else if (_settings.Role == RunRole.Slave && _settings.RunAsAdmin && !ElevationHelper.IsElevated)
        {
            if (ElevationHelper.TryStartElevated())
            {
                Shutdown(0);
                return;
            }

            // 用户在 UAC 中取消或启动失败：以当前用户权限继续以从站运行。
        }

        _main = new MainViewModel(_settings, _settingsService, log, dialogs);

        var window = new MainWindow { DataContext = _main };
        MainWindow = window;
        window.Show();

        if (_settings.Role == RunRole.Slave)
        {
            // 从站启动后立即最小化到任务栏托盘图标区。
            window.StartInTray();
        }

        _ = _main.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 助手进程不写常规退出日志，也不碰业务配置；只刷盘升级日志后退出。
        if (_helperMode)
        {
            AppLogger.Shutdown();
            base.OnExit(e);
            return;
        }

        // 退出时把当前全部参数写回应用目录，下次启动直接载入。
        try
        {
            if (_settings is not null && _settingsService is not null)
            {
                _settingsService.Save(_settings);
            }
        }
        catch
        {
            // 退出阶段忽略异常。
        }

        try
        {
            _main?.ShutdownImmediate();
        }
        catch
        {
            // 退出阶段忽略异常。
        }

        AppLogger.Shutdown();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _main?.Log.Error($"未处理的异常：{e.Exception.Message}");

        MessageBox.Show(
            $"程序遇到未处理的异常：\n{e.Exception.Message}",
            "目录分发工具",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }
}
