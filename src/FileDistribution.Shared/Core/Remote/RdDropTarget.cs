using System.Runtime.InteropServices;
using System.Text;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 拖放落点目录探测：把鼠标位置换算成"那个位置上的窗口属于哪个目录"。
///
/// 双向拖放都需要它：
/// - 主站 → 从站：主站画面上的落点坐标换算成从站桌面坐标，
///   探测从站上该位置的窗口（例如资源管理器当前打开的目录），文件落进去；
/// - 从站 → 主站：从站窗口上的落点同理，探测主站上该位置的目录。
///
/// 探测方式：用 <c>WindowFromPoint</c> 找到鼠标下的顶层窗口，
/// 再用 <c>GetWindowThreadProcessId</c> 拿到进程名：
/// - 资源管理器（explorer.exe）→ 用 Shell COM 读出该窗口当前打开的目录；
/// - 其它程序 → 取该窗口所属进程的当前目录（多数程序等于它打开的目录）；
/// - 都取不到 → 返回 false，调用方回退到默认落点。
///
/// 全部用 Win32 + Shell COM，不依赖 WPF，共享层与控制台从站同样可用。
/// </summary>
public static class RdDropTarget
{
    /// <summary>探测结果：落点目录与用于展示的说明。</summary>
    public readonly record struct Result(bool Success, string Directory, string Source);

    /// <summary>
    /// 探测鼠标当前所在位置对应的目录。
    ///
    /// 用于"从站 → 主站"方向：文件拖到主站时，落点就是主站用户此刻鼠标指着的地方。
    /// </summary>
    public static Result ResolveAtCursor()
    {
        if (!GetCursorPos(out var point))
        {
            return new Result(false, string.Empty, "无法获取鼠标位置");
        }

        return Resolve(point.X, point.Y);
    }

    /// <summary>
    /// 探测鼠标所在位置对应的目录。
    /// </summary>
    /// <param name="screenX">屏幕绝对坐标 X（虚拟桌面坐标系）。</param>
    /// <param name="screenY">屏幕绝对坐标 Y（虚拟桌面坐标系）。</param>
    public static Result Resolve(int screenX, int screenY)
    {
        try
        {
            var window = WindowFromPoint(new POINT(screenX, screenY));
            if (window == IntPtr.Zero)
            {
                return new Result(false, string.Empty, "落点处没有窗口");
            }

            // 取窗口所属进程名。
            _ = GetWindowThreadProcessId(window, out var processId);
            var processName = GetProcessName(processId);

            // 资源管理器：读它当前打开的目录。
            if (string.Equals(processName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                var shellPath = ResolveExplorerPath(window);
                if (!string.IsNullOrEmpty(shellPath) && Directory.Exists(shellPath))
                {
                    return new Result(true, shellPath, "资源管理器当前目录");
                }
            }

            // 其它程序：取进程当前目录。
            var currentDirectory = GetProcessCurrentDirectory(processId);
            if (!string.IsNullOrEmpty(currentDirectory) && Directory.Exists(currentDirectory))
            {
                var label = string.IsNullOrEmpty(processName) ? "目标程序目录" : $"{processName} 所在目录";
                return new Result(true, currentDirectory, label);
            }

            return new Result(false, string.Empty, "无法识别落点所在目录");
        }
        catch
        {
            // 探测属于"锦上添花"的能力，失败时一律回退默认落点。
            return new Result(false, string.Empty, "落点目录探测失败");
        }
    }

    /// <summary>
    /// 通过 Shell COM 取出资源管理器窗口当前打开的目录。
    ///
    /// ShellWindows 枚举的是所有资源管理器窗口（按打开顺序），
    /// 这里按窗口句柄匹配出鼠标下的那一个，取它的 LocationURL。
    /// </summary>
    private static string? ResolveExplorerPath(IntPtr window)
    {
        try
        {
            var progId = Type.GetTypeFromProgID("ShellWindows");
            if (progId is null)
            {
                return null;
            }

            var shell = Activator.CreateInstance(progId);
            if (shell is null)
            {
                return null;
            }

            var type = shell.GetType();
            var count = (int)(type.InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, shell, null) ?? 0);
            for (var i = 0; i < count; i++)
            {
                var item = type.InvokeMember("Item", System.Reflection.BindingFlags.GetProperty, null, shell, new object[] { i });
                if (item is null)
                {
                    continue;
                }

                var hwndValue = item.GetType().InvokeMember("HWND", System.Reflection.BindingFlags.GetProperty,
                    null, item, null);
                if (hwndValue is null || (IntPtr)hwndValue != window)
                {
                    continue;
                }

                var url = item.GetType().InvokeMember("LocationURL", System.Reflection.BindingFlags.GetProperty,
                    null, item, null) as string;
                return string.IsNullOrEmpty(url) ? null : ShellUrlToPath(url);
            }
        }
        catch
        {
            // Shell COM 不可用（会话无桌面、COM 被禁用等）时按"探测不到"处理。
        }

        return null;
    }

    /// <summary>把 Shell 的 file:/// 形式 URL 转成普通路径。</summary>
    private static string? ShellUrlToPath(string url)
    {
        try
        {
            if (!url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // file:///C:/dir → C:/dir；file:///C:/a%20b → C:/a b
            var path = url["file:///".Length..];
            return Uri.UnescapeDataString(path.Replace('/', '\\'));
        }
        catch
        {
            return null;
        }
    }

    private static string GetProcessName(int processId)
    {
        if (processId <= 0)
        {
            return string.Empty;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>取指定进程的当前工作目录（进程已退出时返回空）。</summary>
    private static string? GetProcessCurrentDirectory(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.MainModule?.FileName is { Length: > 0 } exe
                ? Path.GetDirectoryName(exe)
                : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;

        public POINT(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
}
