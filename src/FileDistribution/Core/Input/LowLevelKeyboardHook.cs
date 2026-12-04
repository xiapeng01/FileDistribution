using System.Runtime.InteropServices;

namespace FileDistribution.Core.Input;

/// <summary>低级键盘钩子捕获到的一次按键。</summary>
public readonly struct LowLevelKeyEvent
{
    /// <summary>Win32 虚拟键码。</summary>
    public int VirtualKey { get; init; }

    /// <summary>true 表示按下，false 表示抬起。</summary>
    public bool IsKeyDown { get; init; }

    /// <summary>true 表示系统键（Alt 组合产生的 WM_SYSKEYDOWN / WM_SYSKEYUP）。</summary>
    public bool IsSystemKey { get; init; }

    /// <summary>
    /// true 表示该键是扩展键（方向键、Insert/Delete/Home/End、右 Ctrl/Alt、Win 键等）。
    ///
    /// 取自 Win32 的 <c>LLKHF_EXTENDED</c> 标志——扫描码以 0xE0 开头即为扩展键。
    /// 从站注入时必须带上 <c>KEYEVENTF_EXTENDEDKEY</c>，否则方向键等会被当成数字键盘上的同键。
    ///
    /// 注意：<c>LLKHF_EXTENDED</c> 依赖扫描码前缀，而部分注入路径（如只用虚拟键码的
    /// <c>SendInput</c>）不会带 0xE0 前缀，导致标志丢失。
    /// 因此这里同时按虚拟键码兜底判定，保证与窗口级转发的判定完全一致——
    /// 否则同一个物理按键，走钩子与走 WPF 事件会给从站不同的扩展标志，远端行为不一致。
    /// </summary>
    public bool IsExtended { get; init; }
}

/// <summary>
/// 扩展键判定（按 Win32 虚拟键码）。
///
/// 与 <c>RemoteDesktopWindow.NeedsExtendedKey</c> 保持同一份语义：
/// 这些键在远端注入时必须带 <c>KEYEVENTF_EXTENDEDKEY</c>，
/// 否则右 Ctrl/Alt 会被当成左键、Win 键失效、方向键与数字键盘混淆。
/// </summary>
public static class ExtendedKeys
{
    /// <summary>判断虚拟键码是否属于需要扩展标志的键。</summary>
    public static bool IsExtended(int virtualKey) => virtualKey switch
    {
        0x23 => true, // Home
        0x24 => true, // End
        0x25 => true, // Left
        0x26 => true, // Up
        0x27 => true, // Right
        0x28 => true, // Down
        0x21 => true, // PageUp
        0x22 => true, // PageDown
        0x2D => true, // Insert
        0x2E => true, // Delete
        0x90 => true, // NumLock
        0x2A => true, // PrintScreen
        0x13 => true, // Pause
        0x91 => true, // ScrollLock
        0xA3 => true, // 右 Ctrl
        0xA5 => true, // 右 Alt
        0x5B => true, // 左 Win
        0x5C => true, // 右 Win
        0x5D => true, // 菜单键
        0xE2 => true, // OEM 102
        _ => false
    };
}

/// <summary>
/// 系统级低级键盘钩子（<c>WH_KEYBOARD_LL</c>）。
///
/// 与窗口内的 <c>PreviewKeyDown</c> 不同，低级钩子运行在按键进入消息队列之前：
/// 一旦被"吞掉"，按键既不会到达本窗口，也不会触发系统快捷键
/// （Alt+Tab、Win 键、Ctrl+Esc 等由外壳直接处理，根本不经过窗口消息循环）。
/// 这正是"键盘转发到从站的同时屏蔽本机键盘输入"所必需的机制。
///
/// 注意：
/// 1. 钩子回调在安装它的线程上执行（Windows 通过向该线程投递消息来调用），
///    因此回调里可以访问 UI 状态，但必须尽快返回，否则系统会摘除钩子；
/// 2. 钩子会拦截**整个系统**的键盘输入，因此调用方必须自行判断
///    "此刻是否该接管"，否则用户切到别的程序后键盘会被吞掉；
/// 3. 委托必须保持强引用，否则被 GC 回收后系统回调会崩溃。
/// </summary>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;

    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    /// <summary><c>LLKHF_EXTENDED</c>：扫描码以 0xE0 开头，属于扩展键。</summary>
    private const uint LlKhfExtended = 0x01;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    /// <summary>钩子回调（必须保持强引用，防止被 GC 回收）。</summary>
    private readonly LowLevelKeyboardProc _proc;

    private IntPtr _hook;

    public LowLevelKeyboardHook()
    {
        _proc = HookCallback;
    }

    /// <summary>
    /// 过滤器：返回 true 表示"吞掉"该按键（本机不再收到，系统快捷键也不触发）。
    /// 为 null 时一律放行。
    /// </summary>
    public Func<LowLevelKeyEvent, bool>? Filter { get; set; }

    /// <summary>钩子是否已安装。</summary>
    public bool IsInstalled => _hook != IntPtr.Zero;

    /// <summary>安装钩子；成功返回 true。</summary>
    public bool Install()
    {
        if (_hook != IntPtr.Zero)
        {
            return true;
        }

        // 低级钩子的回调始终运行在安装进程内，模块句柄传当前进程主模块即可。
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
        return _hook != IntPtr.Zero;
    }

    /// <summary>卸载钩子。</summary>
    public void Uninstall()
    {
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    public void Dispose() => Uninstall();

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = wParam.ToInt32();
            var isDown = message is WmKeyDown or WmSysKeyDown;
            var isUp = message is WmKeyUp or WmSysKeyUp;

            if (isDown || isUp)
            {
                try
                {
                    var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                    var filter = Filter;
                    if (filter is not null && filter(new LowLevelKeyEvent
                    {
                        VirtualKey = (int)info.VkCode,
                        IsKeyDown = isDown,
                        IsSystemKey = message is WmSysKeyDown or WmSysKeyUp,
                        IsExtended = (info.Flags & LlKhfExtended) != 0 || ExtendedKeys.IsExtended((int)info.VkCode),
                    }))
                    {
                        // 返回非零表示吞掉该按键。
                        return new IntPtr(1);
                    }
                }
                catch
                {
                    // 钩子回调里绝不能抛异常，否则会影响整个输入系统。
                }
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
