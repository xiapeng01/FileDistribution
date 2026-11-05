using Microsoft.Win32;

namespace FileDistribution.Common;

/// <summary>
/// 开机自启动管理（仅 GUI 版）：读写当前用户注册表 Run 键
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run，值为本程序 exe 的完整路径（带引号）。
/// 不需要管理员权限；按当前登录用户生效。
/// </summary>
public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FileDistribution";

    /// <summary>读取注册表中已登记的自启动命令；未设置时返回 null。</summary>
    public static string? GetRegisteredCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            // 注册表不可读时按未设置处理。
            return null;
        }
    }

    /// <summary>
    /// 让注册表状态与期望一致：开启时写入本程序路径，关闭时删除登记项。
    /// 值未变化时不重复写入。返回设置是否成功。
    /// </summary>
    public static bool Apply(bool enabled)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return !enabled;
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return !enabled;
            }

            var desired = $"\"{exePath}\"";
            var current = key.GetValue(ValueName) as string;

            if (enabled)
            {
                if (string.Equals(current, desired, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                key.SetValue(ValueName, desired);
                return true;
            }

            if (current is null)
            {
                return true;
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            // 注册表不可写（权限等）时报告失败。
            return false;
        }
    }
}
