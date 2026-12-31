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

    /// <summary>鼠标移到从站卡片上就选中它，使高亮与右键操作目标始终跟随指针。</summary>
    private void OnSlaveItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem item && !item.IsSelected)
        {
            item.IsSelected = true;
        }
    }

    /// <summary>从站卡片弹出右键菜单时，给菜单项装上命令与命令参数。</summary>
    private void OnSlaveContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // ContextMenuOpening 由拥有菜单的卡片 Border 引发，sender 即被右击的卡片。
        // 注意：此时 ContextMenuService 尚未给 menu.PlacementTarget 赋值，
        // 因此必须从 sender（或 OriginalSource 所在的 ListBoxItem）取从站，
        // 否则会误报「无法确定右键菜单对应的从站」。
        var owner = sender as FrameworkElement;
        var menu = sender as ContextMenu ?? owner?.ContextMenu;
        if (menu is null || DataContext is not MasterViewModel viewModel)
        {
            NoticeDialog.Show("操作失败", "无法打开从站菜单：页面数据上下文不可用。",
                MessageBoxImage.Warning, Window.GetWindow(this));
            return;
        }

        var slave = owner?.DataContext as SlaveConnection
                    ?? (menu.PlacementTarget as FrameworkElement)?.DataContext as SlaveConnection
                    ?? menu.DataContext as SlaveConnection
                    ?? (e.OriginalSource is DependencyObject source
                        ? FindAncestor<ListBoxItem>(source)?.DataContext as SlaveConnection
                        : null);
        if (slave is null)
        {
            viewModel.ShowError("操作失败", "无法确定右键菜单对应的从站，请重新右键点击从站卡片后再试。");
            return;
        }

        menu.DataContext = slave;

        // 弹出菜单在独立的弹出层里，拿不到页面上的 DataContext，绑定求值时机也不可靠，
        // 因此直接给每个菜单项装上命令与命令参数：命令来自主站 ViewModel，
        // 命令参数是被右击的那个从站。
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.CommandParameter = slave;
            var command = (item.Tag as string) switch
            {
                MenuTagSetTarget => viewModel.SetTargetCommand,
                MenuTagRename => viewModel.RenameSlaveCommand,
                MenuTagKick => viewModel.KickCommand,
                _ => null
            };

            if (command is null)
            {
                viewModel.ShowError("操作失败", $"右键菜单项“{item.Header}”没有对应的命令，请联系管理员。");
                continue;
            }

            item.Command = command;
        }
    }

    /// <summary>兜底：若菜单打开处理器没有执行，点击菜单项时明确提示，而不是静默无响应。</summary>
    private void OnSlaveMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Command is not null)
        {
            return;
        }

        const string message = "右键菜单命令未初始化，操作未执行。请重新右键点击从站卡片后再试。";
        if (DataContext is MasterViewModel viewModel)
        {
            viewModel.ShowError("操作失败", message);
        }
        else
        {
            NoticeDialog.Show("操作失败", message, MessageBoxImage.Warning, Window.GetWindow(this));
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
