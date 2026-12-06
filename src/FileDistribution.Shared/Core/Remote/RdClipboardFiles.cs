using System.IO;
using System.IO.Compression;
using System.Text;
using FileDistribution.Core.Deployment;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 剪贴板里的文件处理：把本机文件读成可传输的字节，以及把字节落地成本机文件。
///
/// 为什么必须带上文件内容：
/// 剪贴板中的文件条目只有"路径"，跨机器同步路径没有意义——对端根本不存在该路径。
/// 因此同步时把文件内容一并带过去，对端落地成本地文件后再写回剪贴板，
/// 用户在对端粘贴时拿到的才是真实可用的文件。
/// </summary>
public static class RdClipboardFiles
{
    /// <summary>单个文件的大小上限：超过多半不是"复制一个文件"的意图，直接跳过。</summary>
    public const long MaxSingleFileBytes = 8L * 1024 * 1024;

    /// <summary>一次剪贴板同步携带的文件总大小上限。</summary>
    public const long MaxTotalBytes = 16L * 1024 * 1024;

    /// <summary>单个文件夹打包后的上限。</summary>
    public const long MaxDirectoryBytes = 16L * 1024 * 1024;

    /// <summary>落地目录中保留的历史份数：留几份以便用户粘贴到旧内容，太多会占满磁盘。</summary>
    private const int KeepDirectoryCount = 3;

    /// <summary>
    /// 把本机路径列表读成可传输的文件明细（文件取内容，文件夹打包成 zip）。
    /// </summary>
    /// <param name="paths">本机路径列表（来自 CF_HDROP）。</param>
    /// <param name="log">可选的日志回调。</param>
    /// <returns>文件明细；无法读取的条目已跳过。</returns>
    public static List<RdClipboardFile> Capture(IReadOnlyList<string> paths, Action<string>? log = null)
    {
        var result = new List<RdClipboardFile>();
        if (paths.Count == 0)
        {
            return result;
        }

        long total = 0;

        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    if (info.Length > MaxSingleFileBytes)
                    {
                        log?.Invoke($"剪贴板文件超过 {MaxSingleFileBytes / 1024 / 1024}MB，已跳过：{info.Name}");
                        continue;
                    }

                    if (total + info.Length > MaxTotalBytes)
                    {
                        log?.Invoke("剪贴板文件总量超过上限，其余文件已跳过。");
                        break;
                    }

                    var bytes = File.ReadAllBytes(path);
                    total += bytes.Length;

                    result.Add(new RdClipboardFile
                    {
                        Name = info.Name,
                        Path = path,
                        IsDirectory = false,
                        Data = bytes
                    });

                    continue;
                }

                if (Directory.Exists(path))
                {
                    var name = new DirectoryInfo(path).Name;
                    var packed = PackDirectory(path, out var size);
                    if (packed is null)
                    {
                        log?.Invoke($"剪贴板文件夹过大或读取失败，已跳过：{name}");
                        continue;
                    }

                    if (total + size > MaxTotalBytes)
                    {
                        log?.Invoke("剪贴板文件总量超过上限，其余内容已跳过。");
                        break;
                    }

                    total += size;

                    result.Add(new RdClipboardFile
                    {
                        Name = name,
                        Path = path,
                        IsDirectory = true,
                        Data = packed
                    });
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"读取剪贴板文件失败：{path}（{ex.Message}）");
            }
        }

        return result;
    }

    /// <summary>
    /// 发送前给文件条目补上文件内容。
    ///
    /// 剪贴板里只有路径，跨机没有意义，因此在真正发送前把内容读出来一并带上。
    /// </summary>
    public static void AttachPayloads(RdClipboardContent content, Action<string>? log = null)
    {
        foreach (var item in content.Items)
        {
            AttachPayloads(item, log);
        }
    }

    /// <summary>
    /// 发送前给单个文件条目补上文件内容。
    ///
    /// 剪贴板里只有路径，跨机没有意义，因此在真正发送前把内容读出来一并带上。
    /// </summary>
    public static void AttachPayloads(RdClipboardItem item, Action<string>? log = null)
    {
        if (item.Kind != RdClipboardKind.Files || item.Paths is null || item.Paths.Count == 0)
        {
            return;
        }

        // 已经有内容（例如来自远端的落地结果）时不再重复读取。
        if (item.Files is { Count: > 0 })
        {
            return;
        }

        item.Files = Capture(item.Paths, log);
    }

    /// <summary>
    /// 接收前把远端带来的文件内容落地成本机文件，并把条目的路径改成本机路径。
    ///
    /// 落地后条目的 <see cref="RdClipboardItem.Files"/> 会被清空：
    /// 文件内容已经在本机，重新发回时按本机路径再取一次即可，不必重复携带字节。
    /// </summary>
    public static void MaterializeContent(RdClipboardContent content, Action<string>? log = null)
    {
        foreach (var item in content.Items)
        {
            if (item.Kind != RdClipboardKind.Files)
            {
                continue;
            }

            if (item.Files is not { Count: > 0 })
            {
                continue;
            }

            var localPaths = Materialize(item.Files, log);
            if (localPaths.Count == 0)
            {
                // 没有落地成功的文件不能写回剪贴板，否则对端拿到的是无效路径。
                item.Paths = null;
                item.Files = null;
                continue;
            }

            item.Paths = localPaths;
            item.Files = null;
        }
    }

    /// <summary>
    /// 把文件明细落地成本机文件，返回本机路径列表（可写回剪贴板的 CF_HDROP）。
    /// </summary>
    /// <param name="files">远端带来的文件明细。</param>
    /// <param name="log">可选的日志回调。</param>
    /// <returns>落地后的本机路径；失败的条目已跳过。</returns>
    public static List<string> Materialize(IReadOnlyList<RdClipboardFile> files, Action<string>? log = null)
    {
        var paths = new List<string>();
        if (files.Count == 0)
        {
            return paths;
        }

        string root;
        string workDir;
        try
        {
            root = TempPaths.EnsureSubDirectory("clipboard");
            workDir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
        }
        catch (Exception ex)
        {
            log?.Invoke($"创建剪贴板落地目录失败：{ex.Message}");
            return paths;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            try
            {
                var name = SafeName(file.Name);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                // 同名条目（例如两个同名文件）落地时加序号，避免互相覆盖。
                var candidate = name;
                var index = 1;
                while (!used.Add(candidate))
                {
                    candidate = $"{Path.GetFileNameWithoutExtension(name)}({index++}){Path.GetExtension(name)}";
                }

                var target = Path.Combine(workDir, candidate);

                if (file.IsDirectory)
                {
                    Directory.CreateDirectory(target);
                    if (file.Data is { Length: > 0 })
                    {
                        Unpack(file.Data, target);
                    }
                }
                else
                {
                    File.WriteAllBytes(target, file.Data ?? Array.Empty<byte>());
                }

                paths.Add(target);
            }
            catch (Exception ex)
            {
                log?.Invoke($"落地剪贴板文件失败：{file.Name}（{ex.Message}）");
            }
        }

        CleanupOld(root);
        return paths;
    }

    /// <summary>把文件夹打包成 zip 字节；超过上限或失败返回 null。</summary>
    private static byte[]? PackDirectory(string directory, out long size)
    {
        size = 0;

        try
        {
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var root = Path.GetFullPath(directory);
                var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var full = Path.GetFullPath(file);
                    if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var relative = full[prefix.Length..].Replace('\\', '/');
                    if (relative.Length == 0)
                    {
                        continue;
                    }

                    var entry = archive.CreateEntry(relative, CompressionLevel.Fastest);
                    using (var entryStream = entry.Open())
                    using (var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
                               64 * 1024, FileOptions.SequentialScan))
                    {
                        source.CopyTo(entryStream);
                    }

                    // 创建模式下 entry.Length 直到归档关闭才有值，这里按源文件大小累加。
                    size += new FileInfo(full).Length;
                    if (size > MaxDirectoryBytes)
                    {
                        return null;
                    }
                }
            }

            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把 zip 字节解压到目标目录（拒绝越界的条目路径）。</summary>
    private static void Unpack(byte[] data, string targetDirectory)
    {
        using var buffer = new MemoryStream(data, writable: false);
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);

        var root = Path.GetFullPath(targetDirectory);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                // 目录条目：确保空目录也存在。
                var dir = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dir);
                }

                continue;
            }

            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var path = Path.GetFullPath(Path.Combine(root, relative));

            // 防止压缩包内含 ../ 之类的路径把文件写到目标目录之外。
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using var entryStream = entry.Open();
            using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(target);
        }
    }

    /// <summary>把文件名收拾成安全的本地文件名（去掉目录成分与非法字符）。</summary>
    private static string SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var leaf = Path.GetFileName(name);
        var builder = new StringBuilder(leaf.Length);
        foreach (var ch in leaf)
        {
            builder.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? "file" : result;
    }

    /// <summary>清理落地目录里过多的历史份数，只保留最近的若干份。</summary>
    private static void CleanupOld(string root)
    {
        try
        {
            var dirs = new DirectoryInfo(root)
                .GetDirectories()
                .OrderByDescending(d => d.CreationTimeUtc)
                .Skip(KeepDirectoryCount)
                .ToList();

            foreach (var dir in dirs)
            {
                try
                {
                    dir.Delete(true);
                }
                catch
                {
                    // 文件可能正被占用，忽略。
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }
}
