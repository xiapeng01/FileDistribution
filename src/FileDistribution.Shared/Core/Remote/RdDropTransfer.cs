using FileDistribution.Core.Deployment;
using FileDistribution.Core.Files;
using FileDistribution.Core.Protocol;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 拖放传输的公共逻辑：条目清单的构造、目录打包与校验。
///
/// 双向拖放共用同一套"条目 → 压缩包 → 传输 → 落地"的流程，
/// 差别只在发起方与落点目录的确定方式，因此把共用部分抽到这里。
/// </summary>
public static class RdDropTransfer
{
    /// <summary>
    /// 把用户拖入的路径整理成传输条目清单。
    /// 文件与文件夹都支持，文件夹会在传输时打包成 zip。
    /// </summary>
    /// <param name="paths">用户拖入的路径。</param>
    /// <param name="skipped">被跳过的路径及原因（例如不存在）。</param>
    public static List<BatchItem> BuildItems(IEnumerable<string> paths, out List<string> skipped)
    {
        var items = new List<BatchItem>();
        skipped = new List<string>();

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var path = raw.Trim();

            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                skipped.Add($"{path}（路径无效）");
                continue;
            }

            bool isDirectory;
            try
            {
                isDirectory = Directory.Exists(full);
                if (!isDirectory && !File.Exists(full))
                {
                    skipped.Add($"{Path.GetFileName(full)}（不存在或不可访问）");
                    continue;
                }
            }
            catch
            {
                skipped.Add($"{Path.GetFileName(full)}（不可访问）");
                continue;
            }

            var name = isDirectory
                ? FileSystemHelper.SafeFileName(Path.GetFileName(Path.TrimEndingDirectorySeparator(full)), "drop")
                : Path.GetFileName(full);

            items.Add(new BatchItem
            {
                Name = string.IsNullOrEmpty(name) ? "drop" : name,
                Path = full,
                IsDirectory = isDirectory
            });
        }

        return items;
    }

    /// <summary>
    /// 把条目清单打成单个 zip（返回临时文件路径，调用方负责删除）。
    ///
    /// 混传文件与文件夹时也打成整批：接收方解压到目标目录根下，
    /// 各条目的名称已经写在压缩包内。
    /// </summary>
    public static async Task<string> PackAsync(IReadOnlyList<BatchItem> items, string jobId,
        CancellationToken cancellationToken)
    {
        var pending = items
            .Select(item => (item.Path, item.Name, item.IsDirectory))
            .ToList();

        var zipPath = Path.Combine(TempPaths.EnsureSubDirectory("transfer"), jobId + ".zip");
        await Task.Run(() => FileSystemHelper.CreateZipFromItems(pending, zipPath, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return zipPath;
    }

    /// <summary>
    /// 把归一化落点坐标换算成虚拟桌面绝对坐标。
    /// </summary>
    public static (int X, int Y) ToAbsolute(double normalizedX, double normalizedY)
    {
        var bounds = RdScreenCapture.GetVirtualScreenBounds();
        var x = bounds.Left + (int)Math.Round(Math.Clamp(normalizedX, 0, 1) * (bounds.Width - 1));
        var y = bounds.Top + (int)Math.Round(Math.Clamp(normalizedY, 0, 1) * (bounds.Height - 1));
        return (x, y);
    }
}
