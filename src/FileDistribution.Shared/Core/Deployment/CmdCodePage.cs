using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace FileDistribution.Core.Deployment;

/// <summary>
/// 探测 cmd.exe 实际使用的代码页。
/// cmd.exe 解析批处理文件时使用「活动代码页」：有控制台时用控制台的代码页，
/// 无控制台（CREATE_NO_WINDOW）时用系统 OEM 代码页。
/// .bat 文件的编码必须与之一致，否则 cmd 读文件时字节偏移会漂移，多行内容会整行乱码。
/// </summary>
public static class CmdCodePage
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);
    private static int? _cachedCodePage;

    /// <summary>cmd.exe 的活动代码页；探测失败时回退到系统 OEM 代码页。</summary>
    public static async Task<int> ResolveAsync()
    {
        if (_cachedCodePage is { } cached)
        {
            return cached;
        }

        await ProbeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cachedCodePage is { } value)
            {
                return value;
            }

            var probed = await ProbeAsync().ConfigureAwait(false);
            _cachedCodePage = probed ?? GetOemCodePage();
            return _cachedCodePage.Value;
        }
        finally
        {
            ProbeLock.Release();
        }
    }

    /// <summary>取指定代码页对应的编码；UTF-8 一律不带 BOM（cmd 会把 BOM 当成命令的一部分）。</summary>
    public static Encoding GetEncoding(int codePage)
    {
        if (codePage == 65001)
        {
            return Utf8NoBom;
        }

        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch
        {
            return Encoding.GetEncoding(GetOemCodePage());
        }
    }

    /// <summary>cmd.exe 当前活动代码页（通过 chcp 探测，失败返回 null）。</summary>
    private static async Task<int?> ProbeAsync()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c chcp",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);

            // 输出形如「活动代码页: 936」或「Active code page: 936」，取其中的数字。
            var match = Regex.Match(output, @"\d+");
            if (match.Success && int.TryParse(match.Value, out var codePage) && codePage > 0)
            {
                return codePage;
            }
        }
        catch
        {
            // 探测失败时回退到 OEM 代码页。
        }

        return null;
    }

    /// <summary>系统 OEM 代码页（简体中文系统为 936）。</summary>
    private static int GetOemCodePage()
    {
        try
        {
            return System.Globalization.CultureInfo.InstalledUICulture.TextInfo.OEMCodePage;
        }
        catch
        {
            return 936;
        }
    }
}
