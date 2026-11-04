using System.Windows;
using FileDistribution.Core.Discovery;

namespace FileDistribution.Views;

public partial class MasterPickerWindow : Window
{
    public MasterPickerWindow(IReadOnlyList<MasterBeacon> masters)
    {
        InitializeComponent();
        MasterList.ItemsSource = masters;
        if (masters.Count > 0)
        {
            MasterList.SelectedIndex = 0;
        }
    }

    public MasterBeacon? SelectedMaster => MasterList.SelectedItem as MasterBeacon;

    private void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMaster is null)
        {
            MessageBox.Show(this, "请先选择一个主站。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnListDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SelectedMaster is not null)
        {
            DialogResult = true;
        }
    }
}
