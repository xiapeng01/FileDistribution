using System.Diagnostics;
using System.Security.Principal;

namespace FileDistribution.Common;

/// <summary>
/// 当前进程身份检测与提权重启辅助。
/// 脚本由从站进程以子进程方式启动，会继承从站进程的访问令牌，
/// 因此“脚本是否以管理员权限执行”完全取决于从站进程本身是否已提权。
/// </summary>
public static class IdentityHelper
{
    /// <summary>当前进程是否以管理员（Administrators 组成员）身份运行。</summary>
    public static bool IsAdministrator
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>当前进程的用户名（形如 MACHINE\user）；取不到时返回“未知用户”。</summary>
    public static string UserName
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return string.IsNullOrWhiteSpace(identity.Name) ? "未知用户" : identity.Name;
            }
            catch
            {
                return "未知用户";
            }
        }
    }

    /// <summary>用于展示的执行身份描述，例如“管理员（MACHINE\user）”。</summary>
    public static string Describe()
    {
        var role = IsAdministrator ? "管理员" : "普通用户";
        return $"{role}（{UserName}）";
    }

    /// <summary>
    /// 以管理员权限重新拉起当前程序（触发 UAC）；成功返回 true。
    /// 传入的附加参数会一并传给新进程（例如 --auto）。
    /// </summary>
    public static bool TryRelaunchElevated(params string[] extraArguments)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return false;
            }

            var arguments = string.Join(" ",
                (Environment.GetCommandLineArgs().Skip(1).Concat(extraArguments))
                .Select(QuoteArgument));

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            });

            return true;
        }
        catch
        {
            // 用户取消 UAC 或拉起失败。
            return false;
        }
    }

    private static string QuoteArgument(string argument)
        => argument.Contains(' ') && !argument.StartsWith('"')
            ? $"\"{argument}\""
            : argument;
}
