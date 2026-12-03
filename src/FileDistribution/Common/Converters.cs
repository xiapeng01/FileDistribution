using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using FileDistribution.Core.Master;

namespace FileDistribution.Common;

/// <summary>true 时折叠、false 时显示，用于"空列表提示"等场景。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>字符串非空时显示。</summary>
public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>从站阶段转换为界面颜色；颜色定义留在 GUI 层，共享程序集不引用 WPF。</summary>
public sealed class StageToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is SlaveStage stage
            ? StageVisuals.GetBrush(stage)
            : StageVisuals.GetBrush(SlaveStage.Offline);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
