using System.Reflection;

namespace FileDistribution.Core;

/// <summary>
/// 当前可执行程序的构建版本。版本号由 csproj 在每次编译时自动生成：
/// 主.次.天数.秒数（天数 = 距 2000-01-01 的天数，秒数 = 当天已过秒数 ÷ 2）。
/// </summary>
public static class BuildInfo
{
    public static string Version { get; } =
        Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? "1.0.0";
}
