using FileDistribution.Core.Discovery;
using FileDistribution.Core.Master;

namespace FileDistribution.Services;

public interface IDialogService
{
    /// <summary>多个主站时由用户选择要连接的主站；取消返回 null。</summary>
    MasterBeacon? PickMaster(IReadOnlyList<MasterBeacon> masters);

    string? PickFolder(string? initialDirectory);

    /// <summary>选择要传送的单个文件；取消返回 null。</summary>
    string? PickFile(string? initialDirectory);

    /// <summary>打开指定从站的双向文件传输窗口（模态，关闭后返回）。</summary>
    void ShowFileTransfer(SlaveConnection slave);

    /// <summary>打开指定从站的远程桌面窗口（模态，关闭后返回）。</summary>
    void ShowRemoteDesktop(MasterServer server, SlaveConnection slave, LogService log);

    /// <summary>弹出文本输入框；取消返回 null。</summary>
    string? PromptText(string title, string label, string? initialValue);

    /// <summary>
    /// 脚本执行失败时的处理选择，返回 retry / continue / abort。
    /// </summary>
    string AskScriptDecision(string slaveName, string stageName, string output);

    void ShowInfo(string title, string message);

    void ShowError(string title, string message);

    bool Confirm(string title, string message);
}
