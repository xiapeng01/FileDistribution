using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using FileDistribution.Update;

namespace UpdateTests;

/// <summary>
/// 便携 ZIP 升级链路的本地验证（不依赖网络）：
/// 打中文名包 → 解压到暂存 → 覆盖程序目录 → Zip Slip 防护。
/// </summary>
static class ZipProbe
{
    public static async Task<int> Run()
    {
        var svc = typeof(UpdateHelper).Assembly.GetType("FileDistribution.Update.UpdateService")!;
        var extract = svc.GetMethod("ExtractZip", BindingFlags.Public | BindingFlags.Static)!;
        var copyOver = svc.GetMethod("CopyOverDirectory", BindingFlags.Public | BindingFlags.Static)!;

        var root = Path.Combine(Path.GetTempPath(), "ziptest-" + Guid.NewGuid().ToString("N")[..8]);
        var staging = Path.Combine(root, "staging");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(Path.Combine(staging, "sub"));

        File.WriteAllText(Path.Combine(staging, UpdateService.AppExeName), "NEW-EXE");
        File.WriteAllText(Path.Combine(staging, "app.dll"), "NEW-DLL");
        File.WriteAllText(Path.Combine(staging, "sub", "deep.txt"), "NEW-DEEP");
        var zipPath = Path.Combine(root, "Portable-FD.zip");
        ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);

        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, UpdateService.AppExeName), "OLD-EXE");
        File.WriteAllText(Path.Combine(target, "app.dll"), "OLD-DLL");
        File.WriteAllText(Path.Combine(target, "stale.dll"), "STALE");

        var extracted = Path.Combine(root, "extracted");
        extract.Invoke(null, new object[] { zipPath, extracted });

        var ok = true;
        void Check(string what, bool cond)
        {
            Console.WriteLine($"{(cond ? "[OK]  " : "[FAIL]")} {what}");
            if (!cond) ok = false;
        }

        Check("解压后主程序存在", File.Exists(Path.Combine(extracted, UpdateService.AppExeName)));
        Check("解压后子目录文件存在", File.Exists(Path.Combine(extracted, "sub", "deep.txt")));
        Check("解压内容正确",
            File.ReadAllText(Path.Combine(extracted, UpdateService.AppExeName)) == "NEW-EXE");

        var count = (int)copyOver.Invoke(null, new object[] { extracted, target })!;
        Console.WriteLine($"      [诊断] 覆盖文件数={count}");
        Check("覆盖后 exe 是新版本", File.ReadAllText(Path.Combine(target, UpdateService.AppExeName)) == "NEW-EXE");
        Check("覆盖后 dll 是新版本", File.ReadAllText(Path.Combine(target, "app.dll")) == "NEW-DLL");
        Check("覆盖后子目录文件已写入", File.Exists(Path.Combine(target, "sub", "deep.txt")));

        // Zip Slip 防护：条目名带 .. 的不能写到目标目录外。
        var evil = Path.Combine(root, "evil.zip");
        using (var fs = new FileStream(evil, FileMode.Create))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("../escaped.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("PWNED");
        }
        var outside = Path.Combine(root, "escaped.txt");
        var blocked = false;
        try { extract.Invoke(null, new object[] { evil, Path.Combine(root, "evilout") }); }
        catch (TargetInvocationException ex) { blocked = ex.InnerException is IOException; }
        Check("拒绝写出目标目录之外的路径（Zip Slip）", blocked && !File.Exists(outside));

        try { Directory.Delete(root, true); } catch { }
        return await Task.FromResult(ok ? 0 : 1);
    }
}
