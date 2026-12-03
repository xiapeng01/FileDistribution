using System.Windows;
using System.Windows.Threading;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Services;
using FileDistribution.ViewModels;
using FileDistribution.Views;

namespace FileDistribution;

public partial class App : Application
{
    private MainViewModel? _main;
    private SettingsService? _settingsService;
    private AppSettings? _settings;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        // 开机自启动参数与注册表保持一致（exe 移动/改名后自动修正登记路径）。
        Common.AutoStartHelper.Apply(_settings.AutoStartOnBoot);

        // 从站且开启“以管理员权限启动”但当前未提权时，自动以管理员权限重启（UAC 确认）。
        if (_settings.Role == RunRole.Slave && _settings.RunAsAdmin && !ElevationHelper.IsElevated)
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
