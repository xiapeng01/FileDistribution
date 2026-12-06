using System.IO;
using System.IO.Compression;

namespace FileDistribution.Core.Files;

/// <summary>目录中的一个文件或文件夹（用于列表协议与界面展示）。</summary>
public sealed class FileEntryDto
{
    public string Name { get; set; } = string.Empty;

    public string FullPath { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    public long Size { get; set; }

    public long ModifiedUtcTicks { get; set; }
}

/// <summary>一次目录枚举的结果；失败时 Error 为面向用户的说明。</summary>
public sealed record DirectoryListing(
    bool Success,
    string Path,
    IReadOnlyList<FileEntryDto> Entries,
    string? Error);

/// <summary>文件传输进度（百分比 + 状态说明）。</summary>
public readonly record struct FileTransferProgress(double Percent, string Status);

/// <summary>文件传输窗口的快捷位置（常用目录或驱动器）。</summary>
public sealed class FilePlaceDto
{
    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    /// <summary>folder：常用目录；drive：驱动器根目录。</summary>
    public string Kind { get; set; } = "folder";
}

/// <summary>枚举本机常用目录与已就绪驱动器，供文件传输窗口一键跳转。</summary>
public static class FilePlaces
{
    public static IReadOnlyList<FilePlaceDto> Collect()
    {
        var places = new List<FilePlaceDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        AddFolder(places, seen, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddFolder(places, seen, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddFolder(places, seen, "下载", Path.Combine(profile, "Downloads"));
        AddFolder(places, seen, "用户目录", profile);

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || string.IsNullOrEmpty(drive.Name))
                    {
                        continue;
                    }

                    var root = drive.RootDirectory.FullName;
                    if (!seen.Add(root))
                    {
                        continue;
                    }

                    places.Add(new FilePlaceDto { Name = root, Path = root, Kind = "drive" });
                }
                catch
                {
                    // 单个驱动器读取失败（未就绪 / 无权限）时跳过。
                }
            }
        }
        catch
        {
            // 驱动器枚举整体失败时只保留常用目录。
        }

        return places;
    }

    private static void AddFolder(List<FilePlaceDto> places, HashSet<string> seen, string name, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || !seen.Add(path))
        {
            return;
        }

        places.Add(new FilePlaceDto { Name = name, Path = path, Kind = "folder" });
    }
}

/// <summary>目录枚举、打包与安全解压等文件系统基础操作。</summary>
public static class FileSystemHelper
{
    /// <summary>规范化路径；空值回退到当前用户目录。</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var full = Path.GetFullPath(path!.Trim());
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }

        return Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>枚举目录内容；任何异常都转换为错误说明，不向外抛出。</summary>
    public static DirectoryListing List(string? path)
    {
        string full;
        try
        {
            full = Normalize(path);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new DirectoryListing(false, path ?? string.Empty, Array.Empty<FileEntryDto>(),
                $"路径格式无效：{ex.Message}");
        }

        try
        {
            if (File.Exists(full))
            {
                return new DirectoryListing(false, full, Array.Empty<FileEntryDto>(), "该路径是一个文件，不是目录。");
            }

            if (!Directory.Exists(full))
            {
                return new DirectoryListing(false, full, Array.Empty<FileEntryDto>(), $"目录不存在或不可访问：{full}");
            }

            var entries = new List<FileEntryDto>();
            var directory = new DirectoryInfo(full);

            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                try
                {
                    var isDirectory = child is DirectoryInfo;
                    entries.Add(new FileEntryDto
                    {
                        Name = child.Name,
                        FullPath = child.FullName,
                        IsDirectory = isDirectory,
                        Size = child is FileInfo file ? file.Length : 0,
                        ModifiedUtcTicks = child.LastWriteTimeUtc.Ticks
                    });
                }
                catch
                {
                    // 单个条目读取失败（权限/占用）时跳过，不影响整个目录。
                }
            }

            entries.Sort(static (left, right) =>
            {
                if (left.IsDirectory != right.IsDirectory)
                {
                    return left.IsDirectory ? -1 : 1;
                }

                return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            });

            return new DirectoryListing(true, full, entries, null);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new DirectoryListing(false, full, Array.Empty<FileEntryDto>(), DescribeError(ex, full));
        }
    }

    /// <summary>把目录内容打包为 zip（不包含顶层目录本身）。</summary>
    public static void CreateZipFromDirectory(string sourceDirectory, string zipPath,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourceDirectory);
        var parent = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, directory).Replace('\\', '/');
            if (!string.IsNullOrEmpty(relative) && relative != ".")
            {
                archive.CreateEntry(relative + "/");
            }
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            archive.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Optimal);
        }
    }

    /// <summary>
    /// 把 zip 解压到目标目录（合并覆盖，不删除目标目录已有内容），并阻止 zip 路径穿越。
    /// </summary>
    public static void ExtractZipInto(string zipPath, string destinationDirectory,
        Action<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        var total = archive.Entries.Count;

        for (var index = 0; index < total; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.Entries[index];
            if (string.IsNullOrEmpty(entry.Name) && string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var relative = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(root, relative));

            if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(target, overwrite: true);
            }

            progress?.Invoke(total == 0 ? 100 : (index + 1) * 100.0 / total);
        }
    }

    /// <summary>
    /// 把多个条目（文件或文件夹）打进同一个 zip：每个条目以自己的名称作为压缩包内的顶层路径，
    /// 文件夹递归展开并保留空子目录。与 <see cref="CreateZipFromDirectory"/> 的区别是不追加额外的顶层文件夹。
    /// </summary>
    public static void CreateZipFromItems(IEnumerable<(string Path, string Name, bool IsDirectory)> items,
        string zipPath, CancellationToken cancellationToken = default)
    {
        var parent = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        TryDeleteFile(zipPath);

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = SafeFileName(item.Name, Path.GetFileName(item.Path));
            if (string.IsNullOrWhiteSpace(name) || !used.Add(name))
            {
                continue;
            }

            if (item.IsDirectory)
            {
                AddDirectoryEntries(archive, item.Path, name, cancellationToken);
            }
            else
            {
                archive.CreateEntryFromFile(item.Path, name, CompressionLevel.Optimal);
            }
        }
    }

    private static void AddDirectoryEntries(ZipArchive archive, string directory, string entryRoot,
        CancellationToken cancellationToken)
    {
        var source = Path.GetFullPath(directory);
        archive.CreateEntry(entryRoot + "/");

        foreach (var sub in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, sub).Replace('\\', '/');
            if (!string.IsNullOrEmpty(relative) && relative != ".")
            {
                archive.CreateEntry(entryRoot + "/" + relative + "/");
            }
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            archive.CreateEntryFromFile(file, entryRoot + "/" + relative, CompressionLevel.Optimal);
        }
    }

    /// <summary>只保留文件名部分并过滤非法字符，防止路径穿越。</summary>
    public static string SafeFileName(string? name, string fallback)
    {
        var fileName = Path.GetFileName(name ?? string.Empty);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        return fileName.IndexOfAny(invalid) >= 0
            ? string.Concat(fileName.Select(c => invalid.Contains(c) ? '_' : c))
            : fileName;
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略清理失败。
        }
    }

    /// <summary>
    /// 检查目录能否真正写入文件。
    ///
    /// 目录存在不等于可写（例如受保护的程序目录），因此这里实际落一个临时文件再删除。
    /// 拖放落点必须先确认"接受落点"，否则文件会在传输中途才失败。
    /// </summary>
    /// <param name="directory">待检查的目录；不存在时按"不可用"处理。</param>
    /// <param name="reason">不可用时的原因说明；可用时为空串。</param>
    public static bool CanWriteInto(string? directory, out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(directory))
        {
            reason = "目录为空。";
            return false;
        }

        string full;
        try
        {
            full = Normalize(directory);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            reason = $"路径格式无效：{ex.Message}";
            return false;
        }

        if (!Directory.Exists(full))
        {
            reason = $"目录不存在或不可访问：{full}";
            return false;
        }

        var probe = Path.Combine(full, ".filedist_probe_" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       1, FileOptions.WriteThrough))
            {
                stream.WriteByte(0);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            reason = $"目录不可写：{ex.Message}";
            return false;
        }
        finally
        {
            TryDeleteFile(probe);
        }

        return true;
    }

    private static bool IsPathError(Exception ex) =>
        ex is UnauthorizedAccessException
            or DirectoryNotFoundException
            or FileNotFoundException
            or IOException
            or ArgumentException
            or NotSupportedException
            or PathTooLongException
            or System.Security.SecurityException;

    private static string DescribeError(Exception ex, string path) => ex switch
    {
        UnauthorizedAccessException => $"没有权限访问该目录：{path}",
        DirectoryNotFoundException => $"目录不存在或已被移除：{path}",
        FileNotFoundException => $"目录不存在或已被移除：{path}",
        PathTooLongException => $"路径过长，无法访问：{path}",
        ArgumentException or NotSupportedException => $"路径格式无效：{path}",
        _ => $"读取目录失败：{ex.Message}"
    };
}
