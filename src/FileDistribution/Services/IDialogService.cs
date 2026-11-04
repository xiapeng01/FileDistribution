using FileDistribution.Core.Discovery;

namespace FileDistribution.Services;

public interface IDialogService
{
    /// <summary>多个主站时由用户选择要连接的主站；取消返回 null。</summary>
    MasterBeacon? PickMaster(IReadOnlyList<MasterBeacon> masters);

    string? PickFolder(string? initialDirectory);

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
