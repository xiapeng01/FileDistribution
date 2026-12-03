namespace FileDistribution.Core.Deployment;

/// <summary>一次分发任务的压缩包及其元数据。主站会缓存它以便失败后重试。</summary>
public sealed record DeployPackage(
    string JobId,
    string ZipPath,
    string FileName,
    long TotalBytes,
    string Sha256,
    DateTime CreatedAt,
    string SourceDirectory)
{
    public string SizeText => FormatSize(TotalBytes);

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
