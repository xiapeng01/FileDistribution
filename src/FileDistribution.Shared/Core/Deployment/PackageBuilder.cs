using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace FileDistribution.Core.Deployment;

/// <summary>把目录打包为 zip 并计算 SHA256。</summary>
public static class PackageBuilder
{
    public static async Task<DeployPackage> BuildAsync(
        string sourceDirectory,
        string packageDirectory,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        Func<string, bool>? includeFile = null,
        string fileNamePrefix = "dist")
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
        {
            throw new InvalidOperationException("请先设置需要分发的源目录。");
        }

        var source = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"源目录不存在：{source}");
        }

        Directory.CreateDirectory(packageDirectory);

        var jobId = Guid.NewGuid().ToString("N");
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var fileName = $"{fileNamePrefix}_{stamp}_{jobId[..6]}.zip";
        var zipPath = Path.Combine(packageDirectory, fileName);

        status?.Report("正在压缩目录…");

        await Task.Run(() =>
        {
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }

            if (includeFile is null)
            {
                ZipFile.CreateFromDirectory(source, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            }
            else
            {
                // 带过滤的打包：主站升级包需要排除参数文件与临时目录。
                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!includeFile(file))
                    {
                        continue;
                    }

                    var relative = Path.GetRelativePath(source, file);
                    archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        status?.Report("正在计算校验值…");

        var sha = await Task.Run(async () =>
        {
            await using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }, cancellationToken).ConfigureAwait(false);

        var length = new FileInfo(zipPath).Length;

        // 只保留最近 3 个历史包（分发与升级包合并计算），避免无限增长。
        CleanupOldPackages(packageDirectory, zipPath);

        return new DeployPackage(jobId, zipPath, fileName, length, sha, DateTime.Now, source);
    }

    private static void CleanupOldPackages(string directory, string keepPath)
    {
        try
        {
            var files = new DirectoryInfo(directory)
                .GetFiles()
                .Where(f => f.Name.StartsWith("dist_", StringComparison.OrdinalIgnoreCase) ||
                            f.Name.StartsWith("upgrade_", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(3)
                .ToList();

            foreach (var file in files)
            {
                if (string.Equals(file.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    file.Delete();
                }
                catch
                {
                    // 忽略清理失败。
                }
            }
        }
        catch
        {
            // 忽略。
        }
    }
}
