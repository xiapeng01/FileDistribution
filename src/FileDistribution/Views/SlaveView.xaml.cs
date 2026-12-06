using System.Windows;
using System.Windows.Controls;

namespace FileDistribution.Views;

public partial class SlaveView : UserControl
{
    public SlaveView()
    {
        InitializeComponent();

        // 整个从站窗口接受文件拖放：拖进来的文件/文件夹上传给主站。
        AllowDrop = true;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnDrop;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return;
        }

        if (DataContext is ViewModels.SlaveViewModel viewModel)
        {
            await viewModel.HandleDropAsync(paths);
        }
    }
}
