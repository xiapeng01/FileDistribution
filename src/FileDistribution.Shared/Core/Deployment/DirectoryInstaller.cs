using System.IO;
using System.IO.Compression;
using FileDistribution.Common;

namespace FileDistribution.Core.Deployment;

public sealed record InstallResult(bool Success, string Message, string? Warning = null);

/// <summary>
/// 解压 zip 并强制替换目标目录：
/// 1. 解压到目标目录同级的临时暂存目录（保证同卷移动）；
/// 2. 把旧目录整体改名备份，再把暂存目录改名到位——两步都是同卷改名，
///    成功后目标目录与源目录内容完全一致，不残留任何旧文件；
/// 3. 整体改名不可用（目标目录被占用等）时退回"旧内容逐项备份 + 新内容逐项移入"的兜底方案，
///    失败时把旧内容原样还原，避免留下新旧混搭的目录。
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

            string? leftover = null;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(staging);
                Extract(zipPath, staging, p => progress?.Invoke(p * 0.7), cancellationToken);
                leftover = Replace(target, staging, backup, p => progress?.Invoke(0.7 + p * 0.3), cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            progress?.Invoke(1);

            // 旧目录已改名成功但删不掉（残留文件被占用）时，提示用户备份目录位置。
            var warning = leftover is null
                ? null
                : $"旧目录已改名但未能完全删除，备份保留在：{leftover}";

            return new InstallResult(true, $"已替换目录：{target}", warning);
        }
        catch (OperationCanceledException)
        {
            RestoreIfNeeded(target, backup);
            return new InstallResult(false, "解压替换已取消。");
        }
        catch (Exception ex)
        {
            RestoreIfNeeded(target, backup);

            // 备份目录里若确有旧内容残留（还原失败），提示用户手动恢复。
            var hint = Directory.Exists(backup) && Directory.EnumerateFileSystemEntries(backup).Any()
                ? $"（旧目录已保留在 {backup}，可手动恢复）"
                : string.Empty;

            return new InstallResult(false, $"解压替换失败：{ex.Message}{hint}");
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

    /// <summary>
    /// 用暂存目录的内容替换目标目录。返回未能删除的备份目录路径（正常情况下为 null）。
    /// </summary>
    private static string? Replace(string target, string staging, string backup, Action<double> report,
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

        if (!Directory.Exists(target))
        {
            // 目标目录不存在：暂存目录直接改名就位。
            Directory.Move(staging, target);
            report(1);
            return null;
        }

        // 首选路径：旧目标目录整体改名为备份，暂存目录整体改名为目标目录。
        // 两步都是同卷改名，既快又不会出现"旧内容 + 新内容"混搭。
        try
        {
            Directory.Move(target, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目标目录被占用等原因无法整体改名：改走逐项替换的兜底路径。
            return ReplaceByContents(target, staging, backup, report, cancellationToken);
        }

        try
        {
            Directory.Move(staging, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 暂存目录无法就位：把旧目录原样还原回目标位置，目标目录保持替换前的样子。
            try
            {
                Directory.Move(backup, target);
            }
            catch
            {
                // 还原失败时保留备份目录，由上层提示用户手动恢复。
            }

            throw new IOException($"无法把新内容替换到目标目录：{ex.Message}", ex);
        }

        report(1);
        return DeleteBackup(backup);
    }

    /// <summary>
    /// 兜底替换：目标目录无法整体改名时，把旧内容逐项移入备份目录，再把新内容逐项移入目标目录。
    /// 旧内容先备份、失败即还原，因此不会留下"新旧混搭"的目录，也不会丢掉旧数据。
    /// </summary>
    private static string? ReplaceByContents(string target, string staging, string backup, Action<double> report,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(backup);

        // 第一步：旧内容逐项移入备份目录。
        var movedOld = new List<string>();
        try
        {
            foreach (var item in Directory.GetFileSystemEntries(target))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(item);

                try
                {
                    MoveEntry(item, Path.Combine(backup, name));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 该旧文件被占用（或权限不足），无法移走——也就不可能做到"完整替换"。
                    // 明确指出是哪个文件挡住了，而不是留下半新半旧的目录。
                    throw new IOException(
                        $"目标目录中的「{name}」正被其他程序占用或权限不足，无法完整替换目标目录。" +
                        "请先结束占用该文件的程序，或在主站分发配置中填写「分发前结束进程」关键字后重试。",
                        ex);
                }

                movedOld.Add(name);
            }
        }
        catch
        {
            // 旧内容搬移途中失败：把已搬走的放回目标目录，并清理临时备份目录。
            foreach (var name in movedOld)
            {
                TryMoveEntry(Path.Combine(backup, name), Path.Combine(target, name));
            }

            TryDeleteDirectory(backup);
            throw;
        }

        // 第二步：新内容逐项移入目标目录。
        try
        {
            report(0.2);

            var items = Directory.GetFileSystemEntries(staging);
            var total = Math.Max(items.Length, 1);
            var index = 0;

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(target, Path.GetFileName(item));
                MoveEntry(item, destination);

                index++;
                report(0.2 + 0.8 * index / total);
            }
        }
        catch
        {
            // 新内容搬移途中失败：撤走已放入的新内容，把旧内容原样搬回目标目录。
            foreach (var item in Directory.GetFileSystemEntries(target))
            {
                TryMoveEntry(item, Path.Combine(staging, Path.GetFileName(item)));
            }

            foreach (var name in movedOld)
            {
                TryMoveEntry(Path.Combine(backup, name), Path.Combine(target, name));
            }

            TryDeleteDirectory(backup);
            throw;
        }

        report(1);
        return DeleteBackup(backup);
    }

    /// <summary>移动目录项：目录整体移动，文件覆盖移动。</summary>
    private static void MoveEntry(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination, overwrite: true);
        }
    }

    /// <summary>尽力把目录项移回原处，失败则忽略（用于回滚过程中的兜底）。</summary>
    private static void TryMoveEntry(string source, string destination)
    {
        try
        {
            if (!Directory.Exists(source) && !File.Exists(source))
            {
                return;
            }

            MoveEntry(source, destination);
        }
        catch
        {
            // 回滚尽力而为。
        }
    }

    /// <summary>
    /// 删除备份目录。删除成功返回 null；删不掉（残留文件被占用）时返回备份目录路径，供上层提示用户。
    /// </summary>
    private static string? DeleteBackup(string backup)
    {
        if (!Directory.Exists(backup))
        {
            return null;
        }

        TryDeleteDirectory(backup);
        return Directory.Exists(backup) ? backup : null;
    }

    /// <summary>
    /// 回滚：目标目录不存在而备份还在时，把备份改名为目标目录。
    /// 兜底路径（逐项替换）失败时旧内容已由 ReplaceByContents 自行还原，这里只做最后兜底。
    /// </summary>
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

    /// <summary>
    /// 尽力删除目录。删除前把其中的文件与子目录属性重置为 Normal，
    /// 否则只读/隐藏/系统属性会让删除被拒绝，目录残留下来污染用户的父目录。
    /// </summary>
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
                NormalizeAttributes(directory);
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(120);
            }
        }
    }

    /// <summary>把目录下的文件与子目录属性重置为 Normal，使只读内容也能被删除。</summary>
    private static void NormalizeAttributes(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                    // 单个文件失败不影响整体删除。
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(sub, FileAttributes.Normal);
                }
                catch
                {
                    // 同上。
                }
            }
        }
        catch
        {
            // 枚举失败时交给删除操作本身报错。
        }
    }
}
