using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using FileDistribution.Services;

namespace FileDistribution.Controls;

public partial class LogPanel : UserControl
{
    /// <summary>展开时的面板高度。</summary>
    private const double ExpandedHeight = 190;

    private LogService? _service;

    public LogPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        DataContextChanged += (_, _) => Attach();
    }

    /// <summary>日志面板是否展开（收起后只保留标题行）。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            _isExpanded = value;
            ApplyExpandedState();
        }
    }

    private bool _isExpanded = true;

    private void ApplyExpandedState()
    {
        if (ContentRow is null || RootBorder is null)
        {
            return;
        }

        ContentRow.Height = _isExpanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RootBorder.Height = _isExpanded ? ExpandedHeight : double.NaN;
    }

    private void OnToggleCollapseClick(object sender, RoutedEventArgs e)
    {
        IsExpanded = !IsExpanded;
        CollapseToggle.Content = IsExpanded ? "▾" : "▸";
        ToolTipService.SetToolTip(CollapseToggle, IsExpanded ? "收起日志" : "展开日志");
    }

    private void Attach()
    {
        Detach();

        if (DataContext is not LogService service)
        {
            return;
        }

        _service = service;
        _service.Entries.CollectionChanged += OnEntriesChanged;

        if (_service.Entries.Count > 0)
        {
            Dispatcher.BeginInvoke(new Action(() => LogScroll.ScrollToEnd()));
        }
    }

    private void Detach()
    {
        if (_service is not null)
        {
            _service.Entries.CollectionChanged -= OnEntriesChanged;
            _service = null;
        }
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => LogScroll.ScrollToEnd()));
}
