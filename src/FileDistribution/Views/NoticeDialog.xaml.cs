using System.Windows;
using System.Windows.Media;

namespace FileDistribution.Views;

/// <summary>统一浅灰边框的提示/确认对话框，替代系统 MessageBox 的黑色边框。</summary>
public partial class NoticeDialog : Window
{
    public NoticeDialog(string title, string message, MessageBoxImage icon = MessageBoxImage.None,
        bool showCancel = false, Window? owner = null)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        Owner = owner;

        switch (icon)
        {
            case MessageBoxImage.Error:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2));
                IconText.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
                IconText.Text = "!";
                break;
            case MessageBoxImage.Warning:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xF3, 0xC7));
                IconText.Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
                IconText.Text = "!";
                break;
            case MessageBoxImage.Question:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
                IconText.Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
                IconText.Text = "?";
                break;
            case MessageBoxImage.Information:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
                IconText.Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
                IconText.Text = "i";
                break;
            default:
                IconBadge.Visibility = Visibility.Collapsed;
                break;
        }

        if (showCancel)
        {
            CancelButton.Visibility = Visibility.Visible;
            OkButton.Content = "是";
        }
    }

    public static void Show(string title, string message, MessageBoxImage icon = MessageBoxImage.None,
        Window? owner = null)
    {
        _ = new NoticeDialog(title, message, icon, false, owner).ShowDialog();
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
