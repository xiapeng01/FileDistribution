using System.Diagnostics;
using System.IO;
using System.Text;

namespace FileDistribution.Core.Deployment;

/// <summary>
/// 在从站上执行主站下发的批处理脚本：写入临时 .bat 后由 cmd 执行，
/// 捕获退出码与输出，超时（默认 10 分钟）强制结束并视为失败。
/// </summary>
public static class ScriptRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
    private const int MaxOutputChars = 4000;

    /// <summary>UTF-8（无 BOM）：cmd 不识别批处理文件头的 BOM，会把 BOM 拼进第一条命令导致执行失败。</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    static ScriptRunner()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // 注册失败时退回默认编码。
        }
    }

    public static async Task<(bool Success, string Output)> RunAsync(string script, string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var directory = TempPaths.Root;
        var batPath = Path.Combine(directory, $"script_{Guid.NewGuid():N}.bat");

        var scriptText = NormalizeScript(script, out var encoding);
        await File.WriteAllTextAsync(batPath, scriptText, encoding, cancellationToken).ConfigureAwait(false);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{batPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var timedOut = false;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(Timeout);
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw;
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                TryKill(process);
            }

            var output = await stdoutTask.ConfigureAwait(false);
            var error = await stderrTask.ConfigureAwait(false);

            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(output))
            {
                builder.AppendLine("[输出]");
                builder.AppendLine(output.TrimEnd());
            }

            if (!string.IsNullOrWhiteSpace(error))
            {
                builder.AppendLine("[错误]");
                builder.AppendLine(error.TrimEnd());
            }

            if (timedOut)
            {
                builder.AppendLine($"脚本执行超时（超过 {Timeout.TotalMinutes:0} 分钟），已强制结束。");
            }
            else
            {
                builder.AppendLine($"[退出码] {process.ExitCode}");
            }

            var text = builder.ToString().TrimEnd();
            if (text.Length > MaxOutputChars)
            {
                text = "…" + text[^MaxOutputChars..];
            }

            return (!timedOut && process.ExitCode == 0, text.Length == 0 ? "（无输出）" : text);
        }
        finally
        {
            TryDelete(batPath);
        }
    }

    /// <summary>
    /// 归一化脚本内容与写入编码：
    /// 1) 剥掉脚本开头的 BOM/零宽字符（cmd 会把它们拼进第一条命令，导致“不是内部或外部命令”）；
    /// 2) UTF-8 写盘时不带 BOM；
    /// 3) 使用 UTF-8 且脚本包含非 ASCII 字符时，自动在最前面加 "chcp 65001"，
    ///    让 cmd 按 UTF-8 解析批处理，中文命令、路径与输出才不会乱码。
    /// </summary>
    private static string NormalizeScript(string script, out Encoding encoding)
    {
        script = script.TrimStart('\uFEFF', '\u200B');

        Encoding? consoleEncoding;
        try
        {
            consoleEncoding = Console.OutputEncoding;
        }
        catch
        {
            consoleEncoding = null;
        }

        // 非 UTF-8（如中文系统的 OEM 936）时按控制台代码页写盘，cmd 可直接解析。
        if (consoleEncoding is not null && consoleEncoding.CodePage != 65001)
        {
            encoding = consoleEncoding;
            return script;
        }

        encoding = Utf8NoBom;
        return script.Any(c => c > 127)
            ? "@chcp 65001 >nul" + Environment.NewLine + script
            : script;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已退出。
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 临时文件删除失败可忽略。
        }
    }
}
