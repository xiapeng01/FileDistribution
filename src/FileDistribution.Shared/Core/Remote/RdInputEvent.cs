using System.Text.Json;
using FileDistribution.Core.Protocol;

namespace FileDistribution.Core.Remote;

/// <summary>远程桌面输入事件类型。</summary>
public static class RdInputTypes
{
    /// <summary>鼠标移动。</summary>
    public const string Move = "move";

    /// <summary>鼠标按键按下。</summary>
    public const string ButtonDown = "down";

    /// <summary>鼠标按键抬起。</summary>
    public const string ButtonUp = "up";

    /// <summary>滚轮滚动。</summary>
    public const string Wheel = "wheel";

    /// <summary>键盘按键按下。</summary>
    public const string KeyDown = "keydown";

    /// <summary>键盘按键抬起。</summary>
    public const string KeyUp = "keyup";

    /// <summary>文本输入（按 Unicode 码点逐字注入，适合中文输入法）。</summary>
    public const string Text = "text";
}

/// <summary>鼠标按键。</summary>
public static class RdMouseButtons
{
    public const int Left = 0;
    public const int Right = 1;
    public const int Middle = 2;
}

/// <summary>
/// 远程桌面输入事件（主站 → 从站）。
///
/// 坐标使用 0..1 的归一化值：主站只知道自己在窗口里的相对位置，
/// 从站再按本机虚拟桌面尺寸换算成绝对坐标，这样两边分辨率不同时也不会错位。
/// </summary>
public sealed class RdInputEvent
{
    /// <summary>事件类型（见 <see cref="RdInputTypes"/>）。</summary>
    public string Type { get; set; } = RdInputTypes.Move;

    /// <summary>归一化横坐标（0..1）。</summary>
    public double X { get; set; }

    /// <summary>归一化纵坐标（0..1）。</summary>
    public double Y { get; set; }

    /// <summary>鼠标按键（见 <see cref="RdMouseButtons"/>），仅按键事件有意义。</summary>
    public int Button { get; set; }

    /// <summary>滚轮滚动量（正数向上），仅滚轮事件有意义。</summary>
    public int WheelDelta { get; set; }

    /// <summary>Windows 虚拟键码，仅键盘事件有意义。</summary>
    public int VirtualKey { get; set; }

    /// <summary>
    /// 键盘事件专用：该键在 Win32 中需要 KEYEVENTF_EXTENDEDKEY 标志
    /// （方向键、功能键、Insert/Delete 等）。
    /// </summary>
    public bool Extended { get; set; }

    /// <summary>文本内容（Unicode 码点），仅文本事件有意义。</summary>
    public string? Text { get; set; }

    public static RdInputEvent Move(double x, double y) => new() { Type = RdInputTypes.Move, X = x, Y = y };

    public static RdInputEvent MouseButton(int button, bool down, double x, double y) => new()
    {
        Type = down ? RdInputTypes.ButtonDown : RdInputTypes.ButtonUp,
        Button = button,
        X = x,
        Y = y
    };

    public static RdInputEvent WheelEvent(int delta, double x, double y) => new()
    {
        Type = RdInputTypes.Wheel,
        WheelDelta = delta,
        X = x,
        Y = y
    };

    public static RdInputEvent KeyEvent(int virtualKey, bool down, bool extended = false) => new()
    {
        Type = down ? RdInputTypes.KeyDown : RdInputTypes.KeyUp,
        VirtualKey = virtualKey,
        Extended = extended
    };

    public static RdInputEvent TextEvent(string text) => new() { Type = RdInputTypes.Text, Text = text };

    /// <summary>序列化为 JSON 字节（放在 TCP 帧的二进制负载里）。</summary>
    public byte[] ToPayload() => JsonSerializer.SerializeToUtf8Bytes(this, ProtocolJson.Options);

    /// <summary>从二进制负载解析；失败返回 null。</summary>
    public static RdInputEvent? FromPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RdInputEvent>(payload, ProtocolJson.Options);
        }
        catch
        {
            return null;
        }
    }
}
