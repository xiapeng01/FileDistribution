using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using FileDistribution.Update;

namespace UpdateTests;

/// <summary>
/// 升级助手的端到端验证（不依赖网络）：
/// 真实启动「FileDistribution.exe --apply-update」助手进程，验证它
///   1. 会等待主程序退出后再覆盖（主程序还在时绝不覆盖）
///   2. 文件被占用时会重试
///   3. 覆盖后程序目录变成新版
///   4. 以退出码 0 结束
/// </summary>
static class HelperProbe
{
    public static async Task<int> Run()
    {
        var baseDir = AppContext.BaseDirectory;
        var appExeName = UpdateService.AppExeName;
        var helperSource = Path.Combine(baseDir, appExeName);
        var testExe = Path.Combine(baseDir, "UpdateTests.exe");

        var ok = true;
        void Check(string what, bool cond)
        {
            Console.WriteLine($"{(cond ? "[OK]  " : "[FAIL]")} {what}");
            if (!cond) ok = false;
        }

        if (!File.Exists(helperSource) || !File.Exists(testExe))
        {
            Console.WriteLine($"[FAIL] 输出目录缺少 {appExeName} 或 UpdateTests.exe，无法验证升级助手");
            return 1;
        }

        var root = Path.Combine(Path.GetTempPath(), "helperprobe-" + Guid.NewGuid().ToString("N")[..8]);
        var staging = Path.Combine(root, "staging");
        var target = Path.Combine(root, "target");
        const string marker = "marker.dll";

        Process? holder1 = null, holder2 = null, helper = null;
        try
        {
            CopyDirectory(baseDir, staging);
            Directory.CreateDirectory(target);

            File.WriteAllText(Path.Combine(target, marker), "OLD-DLL");
            File.WriteAllText(Path.Combine(staging, marker), "NEW-DLL");

            // 占位进程 1：模拟主程序，3 秒后退出（助手按它的 PID 等待）。
            holder1 = StartHolder(testExe, Path.Combine(target, marker), 3000);
            // 占位进程 2：主程序退出后仍短暂占着文件，验证助手会重试。
            holder2 = StartHolder(testExe, Path.Combine(target, marker), 6000);

            var helperExe = Path.Combine(staging, appExeName);
            helper = Process.Start(new ProcessStartInfo
            {
                FileName = helperExe,
                Arguments = $"--apply-update \"{staging}\" \"{target}\" {holder1.Id} --no-launch",
                UseShellExecute = false,
                WorkingDirectory = staging,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;

            await Task.Delay(2000);
            var midValue = SafeRead(Path.Combine(target, marker));
            Check("主程序未退出时助手不覆盖", midValue == "OLD-DLL");

            var exited = helper.WaitForExit(90_000);
            Check("助手进程在超时前退出", exited);
            if (exited)
            {
                var code = helper.ExitCode;
                Console.WriteLine($"      [诊断] 助手退出码={code}");
                Check("助手以 0 退出", code == 0);
            }

            Check("覆盖后文件变成新版", SafeRead(Path.Combine(target, marker)) == "NEW-DLL");
            Check("新版本程序已就位", File.Exists(Path.Combine(target, appExeName)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] 升级助手验证异常：{ex.Message}");
            ok = false;
        }
        finally
        {
            foreach (var p in new[] { holder1, holder2, helper })
            {
                try { if (p is { HasExited: false }) p.Kill(); } catch { }
                try { p?.Dispose(); } catch { }
            }
            try { Directory.Delete(root, true); } catch { }
        }

        return ok ? 0 : 1;
    }

    static Process StartHolder(string exe, string file, int holdMs)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--hold \"{file}\" {holdMs}",
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        })!;
    }

    static string SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : "(缺失)"; }
        catch { return "(读取失败)"; }
    }

    static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            if (rel.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            var dest = Path.Combine(target, rel);
            var dir = Path.GetDirectoryName(dest);
            if (dir is not null) Directory.CreateDirectory(dir);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
