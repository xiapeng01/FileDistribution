using System.Runtime.InteropServices;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 输入注入器（从站侧）：把主站发来的输入事件在本机桌面上重放。
///
/// 基于 Win32 <c>SendInput</c>：它能作用于当前前台窗口，且不受
/// <c>SetCursorPos</c>/<c>mouse_event</c> 的部分限制，是实现远程控制的标准做法。
///
/// 注意：注入的进程必须与目标桌面处于同一交互式会话且处于同一或更高的完整性级别，
/// 否则 Windows 会静默丢弃（UIPI 保护）。
/// </summary>
public static class RdInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseWheel = 0x0800;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesktop = 0x4000;

    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;

    /// <summary>把输入事件注入本机桌面；失败时返回 false（不抛异常）。</summary>
    public static bool Inject(RdInputEvent input)
    {
        try
        {
            switch (input.Type)
            {
                case RdInputTypes.Move:
                    return MoveMouse(input.X, input.Y);

                case RdInputTypes.ButtonDown:
                    return ButtonDown(input.Button);

                case RdInputTypes.ButtonUp:
                    return ButtonUp(input.Button);

                case RdInputTypes.Wheel:
                    return Wheel(input.WheelDelta);

                case RdInputTypes.KeyDown:
                    return InjectKeyDown(input.VirtualKey, input.Extended);

                case RdInputTypes.KeyUp:
                    return InjectKeyUp(input.VirtualKey, input.Extended);

                case RdInputTypes.Text:
                    return TypeText(input.Text);

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>把 0..1 的归一化坐标换算为虚拟桌面绝对坐标并移动鼠标。</summary>
    private static bool MoveMouse(double normalizedX, double normalizedY)
    {
        var bounds = RdScreenCapture.GetVirtualScreenBounds();

        var x = bounds.Left + (int)Math.Round(Math.Clamp(normalizedX, 0, 1) * (bounds.Width - 1));
        var y = bounds.Top + (int)Math.Round(Math.Clamp(normalizedY, 0, 1) * (bounds.Height - 1));

        // 主路径：SetCursorPos 直接设置物理像素坐标，跨多显示器也准确。
        if (SetCursorPos(x, y))
        {
            return true;
        }

        // 兜底：SendInput 的绝对定位（0..65535 归一化 + VIRTUALDESK 表示使用多屏坐标系）。
        // 某些环境下 SetCursorPos 会被拒绝，但 SendInput 仍可用。
        var absX = (int)Math.Round((x - bounds.Left) * 65535.0 / Math.Max(1, bounds.Width - 1));
        var absY = (int)Math.Round((y - bounds.Top) * 65535.0 / Math.Max(1, bounds.Height - 1));

        return Send(new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    X = absX,
                    Y = absY,
                    Flags = MouseMove | MouseAbsolute | MouseVirtualDesktop
                }
            }
        });
    }

    private static bool ButtonDown(int button) => Send(new Input
    {
        Type = InputMouse,
        Union = new InputUnion
        {
            Mouse = new MouseInput
            {
                Flags = button switch
                {
                    RdMouseButtons.Right => MouseRightDown,
                    RdMouseButtons.Middle => MouseMiddleDown,
                    _ => MouseLeftDown
                }
            }
        }
    });

    private static bool ButtonUp(int button) => Send(new Input
    {
        Type = InputMouse,
        Union = new InputUnion
        {
            Mouse = new MouseInput
            {
                Flags = button switch
                {
                    RdMouseButtons.Right => MouseRightUp,
                    RdMouseButtons.Middle => MouseMiddleUp,
                    _ => MouseLeftUp
                }
            }
        }
    });

    private static bool Wheel(int delta)
    {
        if (delta == 0)
        {
            return false;
        }

        // 一个滚轮档位 = 120；限制到 ±1200 避免一帧里滚过头。
        var amount = (int)Math.Round(Math.Clamp(delta, -10, 10) * 120.0);

        return Send(new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput { Flags = MouseWheel, Data = unchecked((uint)amount) }
            }
        });
    }

    private static bool InjectKeyDown(int virtualKey, bool extended)
    {
        if (virtualKey <= 0)
        {
            return false;
        }

        var flags = extended ? KeyExtended : 0u;

        return Send(new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput { VirtualKey = (ushort)virtualKey, Flags = flags }
            }
        });
    }

    private static bool InjectKeyUp(int virtualKey, bool extended)
    {
        if (virtualKey <= 0)
        {
            return false;
        }

        var flags = (extended ? KeyExtended : 0u) | KeyUp;

        return Send(new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput { VirtualKey = (ushort)virtualKey, Flags = flags }
            }
        });
    }

    /// <summary>按 Unicode 码点逐字注入文本（中文等非 ASCII 输入走这条路）。</summary>
    private static bool TypeText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var ok = true;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!TypeChar(rune.Value))
            {
                ok = false;
            }
        }

        return ok;
    }

    private static bool TypeChar(int codePoint)
    {
        if (codePoint is < 0 or > 0xFFFF)
        {
            // 超出 BMP 的字符用代理对注入（两个 UTF-16 码元）。
            var value = codePoint - 0x10000;
            var high = 0xD800 + (value >> 10);
            var low = 0xDC00 + (value & 0x3FF);
            return TypeChar(high) && TypeChar(low);
        }

        var down = Send(new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput { ScanCode = (ushort)codePoint, Flags = KeyUnicode }
            }
        });

        var up = Send(new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput { ScanCode = (ushort)codePoint, Flags = KeyUnicode | KeyUp }
            }
        });

        return down && up;
    }

    /// <summary>方向键、功能键等需要带扩展标志，由主站在事件里显式指定。</summary>
    private static bool Send(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;

        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
