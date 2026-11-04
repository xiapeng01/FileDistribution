using System.IO;

namespace FileDistribution.Core.Deployment;

/// <summary>
/// 客户端临时文件的统一存放位置：可执行文件所在目录下的 tmp 子目录。
/// 运行期间产生的临时文件（收包压缩包、脚本 .bat 等）用完即删；
/// 启动时调用 <see cref="CleanStale"/> 清理上次运行残留（超过 24 小时）的过期文件。
/// </summary>
public static class TempPaths
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <summary>临时根目录：可执行文件目录\tmp（自动创建）。</summary>
    public static string Root
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "tmp");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    /// <summary>获取（并创建）临时根目录下的子目录。</summary>
    public static string EnsureSubDirectory(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>清理残留的过期临时文件与空子目录，失败静默忽略（文件可能正被占用）。</summary>
    public static void CleanStale()
    {
        // 清理上次升级留下的 .upgrade_old 备份（旧进程退出后即可删除）。
        try
        {
            var appDir = AppContext.BaseDirectory;
            foreach (var file in Directory.EnumerateFiles(appDir, "*.upgrade_old", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 文件可能仍被占用，忽略。
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }

        var root = Path.Combine(AppContext.BaseDirectory, "tmp");
        if (!Directory.Exists(root))
        {
            return;
        }

        var threshold = DateTime.Now - StaleAfter;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < threshold)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 文件可能正被占用，忽略。
                }
            }

            // 自底向上删除空目录（不删除 tmp 根目录本身）。
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch
                {
                    // 忽略。
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }
}
