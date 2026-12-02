using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using FileDistribution.ViewModels;

namespace FileDistribution.Views;

public partial class FileTransferWindow : Window
{
    private readonly FileTransferViewModel _vm;

    public FileTransferWindow(FileTransferViewModel viewModel)
    {
        _vm = viewModel;
        InitializeComponent();
        DataContext = _vm;
        Loaded += OnLoaded;
        Closed += (_, _) => _vm.Cancel();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.InitializeAsync();
        }
        catch
        {
            // 初始化失败（例如从站刚好断线）只影响列表内容，由各面板自行显示状态。
        }
    }

    private async void OnLocalPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await SafeGoAsync(_vm.Local);
    }

    private async void OnRemotePathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await SafeGoAsync(_vm.Remote);
    }

    private static async Task SafeGoAsync(FilePaneViewModel pane)
    {
        try
        {
            await pane.GoAsync();
        }
        catch
        {
            // 路径无效等异常已在面板内部转成状态文字。
        }
    }

    private async void OnLocalListDoubleClick(object sender, MouseButtonEventArgs e)
        => await EnterDirectoryAsync(sender, e, _vm.Local);

    private async void OnRemoteListDoubleClick(object sender, MouseButtonEventArgs e)
        => await EnterDirectoryAsync(sender, e, _vm.Remote);

    private static async Task EnterDirectoryAsync(object sender, MouseButtonEventArgs e, FilePaneViewModel pane)
    {
        if (sender is not ListView listView || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // 双击勾选框只切换选择，不进入目录。
        if (FindAncestor<CheckBox>(source) is not null)
        {
            return;
        }

        var container = ItemsControl.ContainerFromElement(listView, source) as ListViewItem;
        if (container?.DataContext is not FileBrowserEntry { IsDirectory: true } entry)
        {
            return;
        }

        e.Handled = true;
        try
        {
            await pane.NavigateAsync(entry.FullPath);
        }
        catch
        {
            // 目录不可访问时已由面板显示提示。
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is Visual or Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }
}
