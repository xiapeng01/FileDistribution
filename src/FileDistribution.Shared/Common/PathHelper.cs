using System.IO;

namespace FileDistribution.Common;

public static class PathHelper
{
    /// <summary>
    /// 规范化目录路径：转绝对路径、去掉尾部的目录分隔符（磁盘根目录保留），
    /// 避免 <c>Path.GetDirectoryName("D:\Dir\")</c> 仍返回 "D:\Dir" 造成暂存目录落在目标目录内部。
    /// </summary>
    public static string NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim().Trim('"');

        try
        {
            var full = Path.GetFullPath(trimmed);
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return trimmed;
        }
    }

    /// <summary>取目录的最后一级名称作为默认显示名；根目录或无名称时回退为路径本身。</summary>
    public static string SuggestName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim().Trim('"')
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path.Trim() : name;
    }
}
