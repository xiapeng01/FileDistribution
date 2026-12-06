using System.Windows.Controls;

namespace FileDistribution.Core.Input;

/// <summary>
/// 本机输入控件判定。
///
/// 焦点落在这些控件上时，按键属于本机：既不应转发到从站，也不应被系统级钩子吞掉。
///
/// 只包含**需要输入字符**的控件。按钮类（Button、CheckBox、RadioButton 等）不在此列——
/// 用户点一下「屏蔽本机键盘」复选框后焦点就留在按钮上，若把按钮也算作本机输入控件，
/// 接管会被永久阻断，表现为"系统快捷键怎么按都没反应"。
/// </summary>
public static class LocalInputFocus
{
    /// <summary>判断指定焦点元素是否属于本机输入控件。</summary>
    public static bool IsLocalInputElement(object? element) => element switch
    {
        // 文本录入类：字符必须留给本机，否则会在远端重复输入。
        TextBox => true,
        PasswordBox => true,

        // 下拉框：上下键与回车用于在选项间移动、展开列表。
        ComboBox => true,
        ComboBoxItem => true,

        _ => false
    };
}
