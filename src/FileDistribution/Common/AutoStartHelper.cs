using System.Diagnostics;
using Microsoft.Win32;

namespace FileDistribution.Common;

/// <summary>
/// 开机自启动管理（仅 GUI 版）：
/// - 普通模式：读写当前用户注册表 Run 键 HKCU\Software\Microsoft\Windows\CurrentVersion\Run；
/// - 管理员模式：读写当前用户的“以最高权限运行”计划任务，避免登录时弹出 UAC。
/// 两种模式互斥，切换时会自动清理另一种登记方式。
/// </summary>
public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FileDistribution";
    private const string TaskName = "FileDistribution Slave AutoStart";

    /// <summary>
    /// 自启动任务拉起程序时附加的内部标记。程序识别到该标记后不再触发管理员提权，
    /// 因此开机自启动过程中不会出现 UAC 弹窗。
    /// </summary>
    public const string AutoStartArgument = "--autostart";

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

    /// <summary>兼容旧的普通模式调用。</summary>
    public static bool Apply(bool enabled) => Apply(enabled, runAsAdmin: false, out _);

    /// <summary>
    /// 让自启动登记与期望状态一致。管理员模式需要当前进程已提权，
    /// 因为只有提权进程才能创建“以最高权限运行”的计划任务。
    /// </summary>
    public static bool Apply(bool enabled, bool runAsAdmin, out string error)
    {
        error = string.Empty;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "无法获取当前程序路径。";
            return !enabled;
        }

        if (enabled && runAsAdmin)
        {
            if (!ElevationHelper.IsElevated)
            {
                // 提权前先移除普通自启动登记，避免登录时以普通权限启动又触发 UAC 提权。
                RemoveRegistryValue(out _);
                error = "创建管理员自启动任务需要以管理员权限运行；已移除普通自启动登记，请以管理员权限启动后重试。";
                return false;
            }

            if (!RemoveRegistryValue(out var registryError))
            {
                error = registryError;
                return false;
            }

            return CreateElevatedTask(exePath, out error);
        }

        // 普通模式或关闭自启动：移除可能存在的管理员计划任务。
        // 任务不存在是正常情况；其它失败需要暴露，否则会出现“已取消但仍自动启动”。
        if (!DeleteElevatedTask(out var taskError) && !IsTaskNotFoundError(taskError))
        {
            error = $"移除旧的管理员自启动任务失败：{taskError}";
            return false;
        }

        return ApplyRegistry(enabled, exePath, out error);
    }

    private static bool ApplyRegistry(bool enabled, string exePath, out string error)
    {
        error = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                error = "当前用户注册表 Run 键不可写。";
                return !enabled;
            }

            var desired = $"\"{exePath}\"";
            var current = key.GetValue(ValueName) as string;

            if (enabled)
            {
                if (!string.Equals(current, desired, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(ValueName, desired);
                }

                return true;
            }

            if (current is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool RemoveRegistryValue(out string error)
    {
        error = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return true;
            }

            if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"移除普通自启动登记失败：{ex.Message}";
            return false;
        }
    }

    private static bool CreateElevatedTask(string exePath, out string error)
    {
        // /RL HIGHEST：以最高权限运行；/IT：仅交互式登录时运行。
        // 附加 --autostart 标记，程序启动后不再二次提权，避免 UAC 弹窗。
        // 用 /F 覆盖旧任务，避免路径变化后出现两个自启动项。
        var args =
            $"/Create /TN \"{TaskName}\" /TR \"\\\"{exePath}\\\" {AutoStartArgument}\" /SC ONLOGON /RL HIGHEST /IT /F";
        return RunSchtasks(args, out error);
    }

    private static bool DeleteElevatedTask(out string error)
    {
        return RunSchtasks($"/Delete /TN \"{TaskName}\" /F", out error);
    }

    private static bool IsTaskNotFoundError(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        return error.Contains("0x80070002", StringComparison.OrdinalIgnoreCase) ||
               error.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase) ||
               error.Contains("找不到文件", StringComparison.Ordinal) ||
               error.Contains("找不到任务", StringComparison.Ordinal);
    }

    private static bool RunSchtasks(string arguments, out string error)
    {
        error = string.Empty;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe")
            {
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
            {
                error = "无法启动 schtasks.exe。";
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            var errors = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode == 0)
            {
                return true;
            }

            error = string.IsNullOrWhiteSpace(errors) ? output.Trim() : errors.Trim();
            if (string.IsNullOrWhiteSpace(error))
            {
                error = $"schtasks.exe 退出码 {process.ExitCode}。";
            }

            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
