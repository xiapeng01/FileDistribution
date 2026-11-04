using System.Windows;
using System.Windows.Media.Imaging;
using FileDistribution.Core;

namespace FileDistribution.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        TryApplyIcon();
        VersionText.Text = $"v{BuildInfo.Version}";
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
}
