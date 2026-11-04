using System.Windows;

namespace FileDistribution.Views;

public partial class InputDialog : Window
{
    public InputDialog(string title, string label, string? initialValue)
    {
        InitializeComponent();
        Title = title;
        LabelText.Text = label;
        ValueBox.Text = initialValue ?? string.Empty;
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    public string Result { get; private set; } = string.Empty;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Result = ValueBox.Text.Trim();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
