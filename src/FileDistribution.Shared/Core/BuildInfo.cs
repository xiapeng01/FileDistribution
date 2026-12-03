using System.Reflection;

namespace FileDistribution.Core;

/// <summary>
/// 当前可执行程序的构建版本。版本号由 csproj 在每次编译时自动生成：
/// 主.次.天数.秒数（天数 = 距 2000-01-01 的天数，秒数 = 当天已过秒数 ÷ 2）。
/// </summary>
public static class BuildInfo
{
    public static string Version { get; } = Normalize(
        Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion);

    /// <summary>
    /// .NET SDK 在 git 仓库内编译时会自动给 InformationalVersion 末尾附加 "+提交哈希"
    /// （如 1.0.9799.43200+cbc8bd3...），导致 Version.TryParse 失败、主从站版本比较失真。
    /// 这里去掉哈希后缀，只保留纯版本号。
    /// </summary>
    private static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        var plus = raw.IndexOf('+');
        return plus >= 0 ? raw[..plus] : raw;
    }
}
