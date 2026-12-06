namespace FileDistribution.Core.Input;

/// <summary>
/// 键盘接管策略：决定某个按键是否应被远程桌面窗口吞掉并转发到从站。
///
/// 判定集中在这里，便于界面显示"当前为什么没接管"，也便于诊断逐条验证，
/// 避免同一套条件散落在钩子回调与界面提示里而出现不一致。
/// </summary>
public static class KeyboardCapturePolicy
{
    /// <summary>
    /// 判定当前是否该接管本机按键。四个条件必须同时满足：
    /// 1. 处于控制状态（暂停控制时按键应留给本机）；
    /// 2. 开启了系统级键盘屏蔽；
    /// 3. 钩子可用（装不上时退化为"只转发不屏蔽"）；
    /// 4. 远程桌面窗口是前台窗口（用户可能在别的程序里输入，绝不能吞）；
    /// 5. 焦点不在本机需要输入字符的控件上；
    /// 6. 鼠标位于远程桌面画面范围内。
    /// </summary>
    public static bool ShouldCapture(
        bool controlEnabled,
        bool keyboardExclusive,
        bool hookAvailable,
        bool isForeground,
        bool localInputFocused,
        bool mouseOverScreen)
        => controlEnabled
           && keyboardExclusive
           && hookAvailable
           && isForeground
           && !localInputFocused
           && mouseOverScreen;

    /// <summary>
    /// 说明当前不接管的原因；返回 null 表示可以接管。
    /// 顺序与 <see cref="ShouldCapture"/> 的判定顺序一致，先命中的先报。
    /// </summary>
    public static string? DescribeWhyNot(
        bool controlEnabled,
        bool keyboardExclusive,
        bool hookAvailable,
        bool isForeground,
        bool localInputFocused,
        bool mouseOverScreen)
    {
        if (!controlEnabled)
        {
            return "已暂停控制";
        }

        if (!keyboardExclusive)
        {
            return "未开启「屏蔽本机键盘」";
        }

        if (!hookAvailable)
        {
            return "系统级键盘屏蔽不可用";
        }

        if (!isForeground)
        {
            return "远程桌面窗口不是前台窗口";
        }

        if (localInputFocused)
        {
            return "焦点在本机输入框";
        }

        if (!mouseOverScreen)
        {
            return "鼠标不在画面范围内";
        }

        return null;
    }
}
