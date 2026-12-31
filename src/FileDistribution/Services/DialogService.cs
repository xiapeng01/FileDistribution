using System.IO;
using System.Windows;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Master;
using FileDistribution.ViewModels;
using FileDistribution.Views;
using Microsoft.Win32;

namespace FileDistribution.Services;

public sealed class DialogService : IDialogService
{
    public MasterBeacon? PickMaster(IReadOnlyList<MasterBeacon> masters)
    {
        var window = new MasterPickerWindow(masters)
        {
            Owner = Application.Current?.MainWindow
        };

        return window.ShowDialog() == true ? window.SelectedMaster : null;
    }

    public string? PickFolder(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择目录",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public string? PickFile(string? initialDirectory)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要传送的文件",
            Multiselect = false,
            CheckFileExists = true,
            CheckPathExists = true,
            Filter = "所有文件|*.*"
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public void ShowFileTransfer(SlaveConnection slave)
    {
        var viewModel = new FileTransferViewModel(slave, this);
        var window = new FileTransferWindow(viewModel)
        {
            Owner = Application.Current?.MainWindow
        };

        window.ShowDialog();
    }

    public void ShowRemoteDesktop(MasterServer server, SlaveConnection slave, LogService log)
    {
        var viewModel = new RemoteDesktopViewModel(server, slave, log);
        var window = new RemoteDesktopWindow(viewModel)
        {
            Owner = Application.Current?.MainWindow
        };

        window.ShowDialog();
    }

    public string AskScriptDecision(string slaveName, string stageName, string output)
    {
        var window = new ScriptDecisionWindow(slaveName, stageName, output)
        {
            Owner = Application.Current?.MainWindow
        };

        return window.ShowDialog() == true ? window.Decision : "abort";
    }

    public string? PromptText(string title, string label, string? initialValue)
    {
        var dialog = new InputDialog(title, label, initialValue)
        {
            Owner = Application.Current?.MainWindow
        };

        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public void ShowInfo(string title, string message) => Show(title, message, MessageBoxImage.Information);

    public void ShowError(string title, string message) => Show(title, message, MessageBoxImage.Error);

    public bool Confirm(string title, string message) => Show(title, message, MessageBoxImage.Question,
        MessageBoxButton.YesNo) == MessageBoxResult.Yes;

    private static MessageBoxResult Show(string title, string message, MessageBoxImage icon,
        MessageBoxButton buttons = MessageBoxButton.OK)
    {
        var owner = Application.Current?.MainWindow;
        var dialog = new NoticeDialog(title, message, icon, buttons == MessageBoxButton.YesNo, owner);
        return dialog.ShowDialog() == true ? MessageBoxResult.Yes : MessageBoxResult.No;
    }
}
