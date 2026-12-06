using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using FileDistribution.Core;
using WF = System.Windows.Forms;
using SD = System.Drawing;

namespace FileDistribution.Views;

public partial class MainWindow : Window
{
    private WF.NotifyIcon? _notifyIcon;
    private bool _isExiting;

    public MainWindow()
    {
        InitializeComponent();
        TryApplyIcon();
        VersionText.Text = $"v{BuildInfo.Version}";

        // 最小化时退到任务栏托盘：隐藏窗口并显示托盘图标。
        StateChanged += OnStateChanged;
        Closed += (_, _) => DisposeNotifyIcon();

        // 整个窗口接受文件拖放：窗口级先处理，未被页内控件消费时落到从站页。
        AllowDrop = true;
        DragOver += OnWindowDragOver;
        DragLeave += OnWindowDragLeave;
        Drop += OnWindowDrop;
    }

    /// <summary>窗口图标：从程序集资源读取 PNG；资源缺失时保持默认（exe 内嵌图标），不影响启动。</summary>
    private void TryApplyIcon()
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri("pack://application:,,,/Assets/app-icon-256.png", UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            Icon = image;
        }
        catch
        {
            // 资源不可用时使用 exe 内嵌图标。
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles && IsSlavePageVisible ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        // 从站页自己处理拖放并标记 Handled，冒泡到这里说明页面没消费
        // （例如拖到了头部栏或底部日志面板上）。
        if (e.Handled)
        {
            return;
        }

        e.Handled = true;

        if (!IsSlavePageVisible || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return;
        }

        if (DataContext is ViewModels.MainViewModel main)
        {
            await main.Slave.HandleDropAsync(paths);
        }
    }

    /// <summary>当前是否显示从站页（主站模式下不接收拖放上传）。</summary>
    private bool IsSlavePageVisible =>
        DataContext is ViewModels.MainViewModel main && !main.IsSettingsVisible && main.CurrentPage is ViewModels.SlaveViewModel;

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            HideToTray();
        }
    }

    /// <summary>从站启动后直接进入任务栏托盘（不显示主窗口，托盘图标右键/双击可恢复）。</summary>
    public void StartInTray() => HideToTray();

    /// <summary>最小化到托盘：隐藏窗口，托盘图标右键弹出菜单（恢复窗口 / 退出），双击恢复窗口。</summary>
    private void HideToTray()
    {
        if (_notifyIcon is null)
        {
            CreateNotifyIcon();
        }

        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = true;
        }

        Hide();
    }

    private void CreateNotifyIcon()
    {
        try
        {
            var icon = CreateTrayIcon();
            var menu = new WF.ContextMenuStrip();
            menu.Items.Add("恢复窗口", null, (_, _) => RestoreFromTray());
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ExitApplication());

            _notifyIcon = new WF.NotifyIcon
            {
                Icon = icon,
                Text = "目录分发工具",
                ContextMenuStrip = menu,
                Visible = false
            };
            _notifyIcon.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            // 托盘不可用时保持普通最小化行为。
            _notifyIcon = null;
        }
    }

    /// <summary>托盘图标：优先用窗口 PNG 图标转制，失败则回退 exe 内嵌图标 / 系统图标。</summary>
    private SD.Icon CreateTrayIcon()
    {
        try
        {
            if (Icon is BitmapSource source)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                stream.Position = 0;
                using var bitmap = new SD.Bitmap(stream);
                return SD.Icon.FromHandle(bitmap.GetHicon());
            }
        }
        catch
        {
            // 转制失败时尝试回退方案。
        }

        try
        {
            var path = Environment.ProcessPath;
            if (path is not null)
            {
                var associated = SD.Icon.ExtractAssociatedIcon(path);
                if (associated is not null)
                {
                    return associated;
                }
            }
        }
        catch
        {
            // 回退失败时使用系统图标。
        }

        return SD.SystemIcons.Application;
    }

    /// <summary>从托盘恢复窗口并移除托盘图标。</summary>
    private void RestoreFromTray()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
        }

        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>托盘菜单「退出」：正常走退出流程（保存配置、停止服务、移除托盘图标）。</summary>
    private void ExitApplication()
    {
        _isExiting = true;
        DisposeNotifyIcon();
        Application.Current.Shutdown();
    }

    private void DisposeNotifyIcon()
    {
        if (_notifyIcon is null)
        {
            return;
        }

        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch
        {
            // 忽略释放异常。
        }

        _notifyIcon = null;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 托盘菜单退出已自行清理；直接点窗口关闭按钮时也要确保图标移除。
        if (!_isExiting)
        {
            DisposeNotifyIcon();
        }

        base.OnClosing(e);
    }
}
