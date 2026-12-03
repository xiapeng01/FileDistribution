using System.IO;
using System.IO.Compression;
using FileDistribution.Common;

namespace FileDistribution.Core.Deployment;

public sealed record InstallResult(bool Success, string Message);

/// <summary>
/// 解压 zip 并强制替换目标目录：
/// 1. 解压到目标目录同级的临时暂存目录（保证同卷移动）；
/// 2. 把旧目录整体改名备份，再把暂存目录改名到位；
/// 3. 改名失败时退回"清空目标 + 逐项移动"的兜底方案，异常时尽量回滚。
/// </summary>
public static class DirectoryInstaller
{
    public static async Task<InstallResult> ApplyAsync(
        string zipPath,
        string targetDirectory,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateTargetDirectory(targetDirectory);
        if (validationError is not null)
        {
            return new InstallResult(false, validationError);
        }

        var target = PathHelper.NormalizeDirectory(targetDirectory);
        var parent = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, target, StringComparison.OrdinalIgnoreCase))
        {
            return new InstallResult(false, "无法解析接收目录的父目录。");
        }

        var stamp = DateTime.Now.ToString("yyyyMMddHHmmssfff");
        var staging = Path.Combine(parent, ".filedist_staging_" + stamp);
        var backup = Path.Combine(parent, ".filedist_backup_" + stamp);

        try
        {
            Directory.CreateDirectory(parent);

            await Task.Run(() =>
            {
                Directory.CreateDirectory(staging);
                Extract(zipPath, staging, p => progress?.Invoke(p * 0.7), cancellationToken);
                Replace(target, staging, backup, p => progress?.Invoke(0.7 + p * 0.3), cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            progress?.Invoke(1);
            return new InstallResult(true, $"已替换目录：{target}");
        }
        catch (OperationCanceledException)
        {
            RestoreIfNeeded(target, backup);
            return new InstallResult(false, "解压替换已取消。");
        }
        catch (Exception ex)
        {
            RestoreIfNeeded(target, backup);
            return new InstallResult(false, $"解压替换失败：{ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>校验目录格式与安全性（不检查目录是否存在）。返回 null 表示通过。</summary>
    public static string? ValidateTargetDirectory(string? targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return "从站尚未配置接收目录。";
        }

        string full;
        try
        {
            full = PathHelper.NormalizeDirectory(targetDirectory);
        }
        catch (Exception ex)
        {
            return $"接收目录无效：{ex.Message}";
        }

        if (string.IsNullOrEmpty(full))
        {
            return "从站尚未配置接收目录。";
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) ||
            string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return "不能把磁盘根目录作为接收目录。";
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        if (IsUnder(full, windows) || IsUnder(full, programFiles) || IsUnder(full, programFilesX86))
        {
            return "出于安全考虑，不允许替换系统目录或程序安装目录。";
        }

        if (Path.GetFileName(full).StartsWith(".filedist_", StringComparison.OrdinalIgnoreCase))
        {
            return "接收目录名称非法。";
        }

        return null;
    }

    private static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static void Extract(string zipPath, string staging, Action<double> report, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries;
        var total = entries.Count;
        var index = 0;
        var stagingFull = Path.GetFullPath(staging);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar)
                .Trim(Path.DirectorySeparatorChar);
            if (relative.Length > 0)
            {
                var destination = Path.GetFullPath(Path.Combine(stagingFull, relative));
                if (!destination.Equals(stagingFull, StringComparison.OrdinalIgnoreCase) &&
                    !IsUnder(destination, stagingFull))
                {
                    throw new InvalidDataException($"压缩包中包含非法路径：{entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destination);
                }
                else
                {
                    var directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            index++;
            if (total > 0)
            {
                report((double)index / total);
            }
        }

        if (total == 0)
        {
            report(1);
        }
    }

    private static void Replace(string target, string staging, string backup, Action<double> report,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(staging))
        {
            throw new DirectoryNotFoundException($"暂存目录不存在：{staging}");
        }

        if (string.Equals(staging, target, StringComparison.OrdinalIgnoreCase) || IsUnder(staging, target))
        {
            // 绝不能清空包含暂存目录的目标目录，否则会连同待部署内容一起删除。
            throw new IOException("暂存目录不能位于目标目录内部。");
        }

        if (Directory.Exists(target))
        {
            try
            {
                Directory.Move(target, backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目标目录被占用等情况：保留原目录，走后面的兜底流程。
            }
        }

        try
        {
            Directory.Move(staging, target);
            report(1);
            TryDeleteDirectory(backup);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 暂存目录无法整体就位，走逐项移动的兜底流程。
            // 旧目录已成功改名为备份时目标不存在，此时不要还原再清空，直接使用空目录，
            // 备份会在成功后删除、失败后由 RestoreIfNeeded 还原。
        }

        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(target);
        }
        else
        {
            ClearDirectory(target, cancellationToken);
        }

        report(0.2);

        var items = Directory.GetFileSystemEntries(staging);
        var total = Math.Max(items.Length, 1);
        var index = 0;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(target, Path.GetFileName(item));

            if (Directory.Exists(item))
            {
                Directory.Move(item, destination);
            }
            else
            {
                File.Move(item, destination, overwrite: true);
            }

            index++;
            report(0.2 + 0.8 * index / total);
        }

        TryDeleteDirectory(backup);
    }

    private static void ClearDirectory(string directory, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 3)
                {
                    Thread.Sleep(120);
                }
            }
        }

        foreach (var sub in Directory.EnumerateDirectories(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(sub, recursive: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 3)
                {
                    Thread.Sleep(120);
                }
            }
        }
    }

    private static void RestoreIfNeeded(string target, string backup)
    {
        try
        {
            if (!Directory.Exists(target) && Directory.Exists(backup))
            {
                Directory.Move(backup, target);
            }
        }
        catch
        {
            // 尽力回滚。
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(120);
            }
        }
    }
}
