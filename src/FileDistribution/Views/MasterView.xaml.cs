using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using FileDistribution.Core.Master;
using FileDistribution.ViewModels;

namespace FileDistribution.Views;

public partial class MasterView : UserControl
{
    /// <summary>右键菜单项的标记：设置接收目录。</summary>
    private const string MenuTagSetTarget = "setTarget";

    /// <summary>右键菜单项的标记：修改从站名称。</summary>
    private const string MenuTagRename = "rename";

    /// <summary>右键菜单项的标记：把从站剔除出列表。</summary>
    private const string MenuTagKick = "kick";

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

    /// <summary>从站卡片弹出右键菜单时，给菜单项装上命令与命令参数。</summary>
    private void OnSlaveContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 事件可能来自菜单本身，也可能来自被右击的卡片，两种都取到菜单。
        var menu = sender as ContextMenu ?? (sender as FrameworkElement)?.ContextMenu;
        if (menu is null || DataContext is not MasterViewModel viewModel)
        {
            return;
        }

        // 目标从站：右键时 ContextMenuService 会先把 PlacementTarget 设为被右击的卡片；
        // 万一没设上，回退用菜单自己的 DataContext（卡片上的 ContextMenu 会继承它）。
        var slave = (menu.PlacementTarget as FrameworkElement)?.DataContext as SlaveConnection
                    ?? menu.DataContext as SlaveConnection;
        if (slave is null)
        {
            return;
        }

        // 弹出菜单在独立的弹出层里，拿不到页面上的 DataContext，绑定求值时机也不可靠，
        // 因此直接给每个菜单项装上命令与命令参数：命令来自主站 ViewModel，
        // 命令参数是被右击的那个从站。
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.CommandParameter = slave;
            item.Command = (item.Tag as string) switch
            {
                MenuTagSetTarget => viewModel.SetTargetCommand,
                MenuTagRename => viewModel.RenameSlaveCommand,
                MenuTagKick => viewModel.KickCommand,
                _ => null
            };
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
