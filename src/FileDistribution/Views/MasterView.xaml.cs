using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using FileDistribution.ViewModels;

namespace FileDistribution.Views;

public partial class MasterView : UserControl
{
    public MasterView()
    {
        InitializeComponent();
    }

    /// <summary>双击目录列表项：把该项的目录设为分发源目录。</summary>
    private void OnSourceDirectoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || DataContext is not MasterViewModel viewModel)
        {
            return;
        }

        // 双击名称输入框是在选词，不切换源目录；双击空白区域也不处理。
        if (e.OriginalSource is not DependencyObject source ||
            FindAncestor<TextBox>(source) is not null ||
            ItemsControl.ContainerFromElement(list, source) is not ListBoxItem item ||
            item.DataContext is not SourceDirectoryItem entry)
        {
            return;
        }

        e.Handled = true;
        viewModel.UseSourceDirectory(entry);
    }

    /// <summary>点进名称输入框时同步选中该行，避免后续「修改/删除」作用到别的项。</summary>
    private void OnSourceNameGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: SourceDirectoryItem entry } &&
            DataContext is MasterViewModel viewModel)
        {
            viewModel.SelectedSourceDirectory = entry;
        }
    }

    /// <summary>名称输入框里按回车：立即提交并移开焦点（触发绑定写回与保存）。</summary>
    private void OnSourceNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box)
        {
            return;
        }

        e.Handled = true;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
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
