using System.Diagnostics;
using System.IO;
using System.Text;
using FileDistribution.Common;

namespace FileDistribution.Core.Deployment;

/// <summary>
/// 在从站上执行主站下发的批处理脚本：写入临时 .bat 后由 cmd 执行，
/// 捕获退出码与输出，超时（默认 10 分钟）强制结束并视为失败。
/// 脚本以从站进程为父进程，继承从站进程的访问令牌，
/// 因此从站以管理员运行时脚本同样拥有管理员权限。
/// </summary>
public static class ScriptRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
    private const int MaxOutputChars = 4000;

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

        // 批处理文件必须以 cmd 实际使用的代码页写盘，否则 cmd 读取时字节偏移漂移，多行中文会整行乱码。
        var encoding = CmdCodePage.GetEncoding(await CmdCodePage.ResolveAsync().ConfigureAwait(false));
        var scriptText = NormalizeScript(script, encoding);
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
            var identityLine = $"[执行身份] {IdentityHelper.Describe()}";
            builder.AppendLine(identityLine);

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
                // 头部保留执行身份行，尾部保留退出码等收尾信息。
                var head = identityLine + Environment.NewLine;
                var tail = text[^Math.Max(0, MaxOutputChars - head.Length)..];
                text = head + "…（中间内容已省略）…" + tail;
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
    /// 2) 统一换行为 CRLF（cmd 按 CRLF 分行）；
    /// 3) 按 cmd 实际使用的代码页写盘——文件编码必须与 cmd 的活动代码页一致，
    ///    否则 cmd 读取时字节偏移漂移，多行脚本的中文会整行乱码。
    ///    因此不再在批处理文件内插入 "chcp"（内嵌 chcp 会让 cmd 以另一种代码页重读文件，反而错位）。
    /// </summary>
    private static string NormalizeScript(string script, Encoding encoding)
    {
        script = script.TrimStart('\uFEFF', '\u200B');
        return script.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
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
