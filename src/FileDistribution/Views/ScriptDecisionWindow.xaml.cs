using System.Windows;

namespace FileDistribution.Views;

public partial class ScriptDecisionWindow : Window
{
    public ScriptDecisionWindow(string slaveName, string stageName, string output)
    {
        InitializeComponent();
        Title = $"{stageName}执行失败";
        TitleText.Text = $"{stageName}在从站上执行失败";
        SlaveText.Text = $"从站：{slaveName}";
        OutputText.Text = output;
    }

    /// <summary>retry / continue / abort。</summary>
    public string Decision { get; private set; } = "abort";

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        Decision = "retry";
        DialogResult = true;
    }

    private void OnContinue(object sender, RoutedEventArgs e)
    {
        Decision = "continue";
        DialogResult = true;
    }

    private void OnAbort(object sender, RoutedEventArgs e)
    {
        Decision = "abort";
        DialogResult = true;
    }
}
