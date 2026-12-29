using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FileDistribution.Core.Master;
using FileDistribution.Core.Protocol;
using FileDistribution.Core.Slave;
using FileDistribution.Services;
using FileDistribution.Update;

namespace UpdateTests;

/// <summary>
/// 自动升级回归测试。运行方式：dotnet run --project tests/UpdateTests -c Release
///
/// 覆盖两条线：
///   1. 完全离线的逻辑验证（标签归一化、版本比较、资产选择、提权参数、ZIP/助手链路、
///      以及本项目特有的「升级不得覆盖 settings.json」保护）——任何环境都应通过；
///   2. 在线链路（检测/定位/下载/校验）——依赖 GitHub 上确实有 Release，取不到时
///      只记诊断并跳过，避免无网络/未发布时误报失败。
/// UpdateService 是 internal，一律用反射调用。
/// </summary>
static class Program
{
    static int passed, failed;
    static readonly List<string> failures = new();

    [STAThread]
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 子进程模式：本程序可当「升级助手」或「占位进程」运行。
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "--apply-update":
                    return RunAsHelper(args);
                case "--hold":
                    return RunAsHolder(args);
            }
        }

        try
        {
            await Run("update_tag_normalization", UpdateTagNormalization);
            await Run("update_version_compare", UpdateVersionCompare);
            await Run("update_asset_selection_is_zip_only", UpdateAssetSelectionIsZipOnly);
            await Run("update_helper_elevation_arg", UpdateHelperElevationArg);
            await Run("update_helper_elevation_startinfo", UpdateHelperElevationStartInfo);
            await Run("update_settings_roundtrip", UpdateSettingsRoundTrip);
            await Run("update_settings_read_write_same_path", UpdateSettingsReadWriteSamePath);
            await Run("active_slave_connection_chain", ActiveSlaveConnectionChain);
            await Run("active_slave_preempts_connect_attempt", ActiveSlavePreemptsConnectAttempt);
            await Run("update_config_not_overwritten", UpdateConfigNotOverwritten);
            await Run("update_zip_upgrade_chain", UpdateZipUpgradeChain);
            await Run("update_helper_upgrade_chain", UpdateHelperUpgradeChain);
            await Run("update_check_live", UpdateCheckLive);
            await Run("update_sums_as_existence_proof", UpdateSumsAsExistenceProof);
        }
        catch (Exception ex)
        {
            Fail("probe_crashed", ex.ToString());
        }

        Console.WriteLine();
        Console.WriteLine($"通过 {passed} 项，失败 {failed} 项");
        foreach (var f in failures) Console.WriteLine("  FAIL " + f);
        return failed == 0 ? 0 : 1;
    }

    // ---------- 子进程模式 ----------

    static int RunAsHelper(string[] args)
    {
        if (!UpdateHelper.TryGetArgs(args, out var staging, out var target, out var pid,
                out var noLaunch, out var elevated))
        {
            Console.Error.WriteLine("升级助手参数无效");
            return 2;
        }
        return UpdateHelper.Run(staging, target, pid, noLaunch, elevated);
    }

    static int RunAsHolder(string[] args)
    {
        if (args.Length < 3) return 2;
        var file = args[1];
        var holdMs = int.TryParse(args[2], out var ms) ? ms : 1000;
        // FileShare.Read：别人可读，不可写不可删——等价于文件被占用。
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        Thread.Sleep(holdMs);
        return 0;
    }

    // ---------- 断言辅助 ----------

    static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            passed++;
            Console.WriteLine($"[OK]   {name}");
        }
        catch (Exception ex)
        {
            failed++;
            var msg = $"{name}: {ex.Message}";
            failures.Add(msg);
            Console.WriteLine($"[FAIL] {msg}");
        }
    }

    static void Fail(string name, string reason) => throw new Exception(reason);

    static void Assert(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }

    static void AssertEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}：期望 {expected}，实际 {actual}");
    }

    // ---------- 反射辅助 ----------

    static Type Svc => typeof(UpdateHelper).Assembly.GetType("FileDistribution.Update.UpdateService")!;

    static object? GetProp(object? target, string name)
        => target?.GetType().GetProperty(name)?.GetValue(target);

    static object? InvokeStatic(string name, params object?[] args)
        => Svc.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, args);

    static async Task<object?> InvokeStaticAsync(string name, params object?[] args)
    {
        var task = (Task)InvokeStatic(name, args)!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    static Version CurrentVersion => (Version)InvokeStatic("get_CurrentVersion")!;

    // ---------- T1 标签归一化 ----------

    static async Task UpdateTagNormalization()
    {
        var normalize = Svc.GetMethod("NormalizeTag", BindingFlags.NonPublic | BindingFlags.Static)!;
        var v1 = (string)normalize.Invoke(null, new object[] { "v1.0.9848.15564" })!;
        var v2 = (string)normalize.Invoke(null, new object[] { "1.0.9848.15564" })!;
        var v3 = (string)normalize.Invoke(null, new object[] { "V1.0.9848.15564" })!;
        AssertEqual("v1.0.9848.15564", v1, "带 v 的标签应保持不变");
        AssertEqual("v1.0.9848.15564", v2, "不带 v 的标签应补上 v");
        AssertEqual("v1.0.9848.15564", v3, "大写 V 应规范为小写 v");

        var parse = Svc.GetMethod("ParseTagVersion", BindingFlags.NonPublic | BindingFlags.Static)!;
        var p1 = (Version?)parse.Invoke(null, new object[] { "v1.0.9848.15564" });
        var p2 = (Version?)parse.Invoke(null, new object[] { "1.0.9848.15564" });
        Assert(p1 is not null && p2 is not null, "版本解析失败");
        AssertEqual(p1!, p2!, "带不带 v 的标签应解析出同一版本号");

        // CI 同一秒重复推送会追加运行号，标签变成 5 段（v1.0.9849.14620.3）。
        // 必须仍能解析出有效版本，否则线上已有发布却被判为"检查失败"。
        var p3 = (Version?)parse.Invoke(null, new object[] { "v1.0.9849.14620.3" });
        Assert(p3 is not null, "追加运行号的 5 段标签应能解析");
        AssertEqual(new Version(1, 0, 9849, 14620), p3!, "5 段标签应截到前 4 段");
        await Task.CompletedTask;
    }

    // ---------- T2 版本比较 ----------

    static async Task UpdateVersionCompare()
    {
        var epoch = new DateTime(2000, 1, 1);
        var today = (int)(DateTime.UtcNow - epoch).TotalDays;
        var v1 = new Version(1, 0, today, 100);
        var v2 = new Version(1, 0, today, 200);
        var v3 = new Version(1, 0, today + 1, 1);
        Assert(v2 > v1, "同一天内秒数递增应视为更新");
        Assert(v3 > v2, "跨天应视为更新");
        AssertEqual(v1, new Version(1, 0, today, 100), "版本解析应可往返");
        Console.WriteLine($"      [诊断] 当前版本={CurrentVersion}");
        await Task.CompletedTask;
    }

    // ---------- T3 资产选择必须只用 ZIP ----------

    static async Task UpdateAssetSelectionIsZipOnly()
    {
        var fdNames = ((System.Collections.IEnumerable)InvokeStatic("AssetCandidates", false)!)
            .Cast<string>().ToList();
        Console.WriteLine($"      [诊断] FD 候选资产：{string.Join(", ", fdNames)}");
        AssertEqual(2, fdNames.Count, "候选资产数量");
        AssertEqual("Portable-FD.zip", fdNames[0], "FD 首选资产");
        Assert(fdNames.All(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)),
            "候选资产必须全是 ZIP");
        Assert(fdNames.All(n => n.StartsWith("Portable-", StringComparison.OrdinalIgnoreCase)),
            "候选资产必须是便携包");

        var scNames = ((System.Collections.IEnumerable)InvokeStatic("AssetCandidates", true)!)
            .Cast<string>().ToList();
        AssertEqual("Portable-SC.zip", scNames[0], "SC 首选资产");
        Assert(scNames.All(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)),
            "SC 候选资产必须全是 ZIP");
        await Task.CompletedTask;
    }

    // ---------- T4 提权参数解析 ----------

    static async Task UpdateHelperElevationArg()
    {
        var staging = Path.Combine(Path.GetTempPath(), "elevarg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            var args = new[] { "--apply-update", staging, "C:\\target", "1234", "--elevated" };
            var ok = UpdateHelper.TryGetArgs(args, out var gotStaging, out var target,
                out var pid, out var noLaunch, out var elevated);
            Assert(ok, "助手参数解析失败");
            Assert(elevated, "提权标记未被识别");
            AssertEqual(1234, pid, "主进程号");
            Assert(!noLaunch, "不应误判为只覆盖不启动");
            AssertEqual(staging, gotStaging, "暂存目录");
            AssertEqual("C:\\target", target, "目标目录");
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- T5 安装态必须提权、便携态不得提权 ----------

    static async Task UpdateHelperElevationStartInfo()
    {
        var root = Path.Combine(Path.GetTempPath(), "elevpsi-" + Guid.NewGuid().ToString("N")[..8]);
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllText(Path.Combine(staging, UpdateService.AppExeName), "placeholder");
            var target = Path.Combine(root, "target");

            var installed = (System.Diagnostics.ProcessStartInfo)InvokeStatic(
                "BuildHelperStartInfo", staging, target, true)!;
            AssertEqual("runas", installed.Verb, "安装态助手必须请求提权");
            Assert(installed.UseShellExecute, "runas 必须走 ShellExecute");
            Assert(installed.Arguments.Contains(UpdateHelper.ElevatedArg),
                "提权标记必须传给助手");

            var portable = (System.Diagnostics.ProcessStartInfo)InvokeStatic(
                "BuildHelperStartInfo", staging, target, false)!;
            Assert(string.IsNullOrEmpty(portable.Verb), "便携态助手不应提权");
            Assert(!portable.UseShellExecute, "便携态无需 ShellExecute");
            Assert(!portable.Arguments.Contains(UpdateHelper.ElevatedArg), "便携态不应传提权标记");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- T6 更新设置持久化 ----------

    static async Task UpdateSettingsRoundTrip()
    {
        var settings = new UpdateSettings();
        settings.AutoCheck = false;
        settings.SkippedVersion = "1.0.9999.1";
        settings.Save();

        var loaded = UpdateSettings.Load();
        AssertEqual(false, loaded.AutoCheck, "自动检查开关");
        AssertEqual("1.0.9999.1", loaded.SkippedVersion, "跳过版本");

        // 复原，避免污染真实设置。
        loaded.AutoCheck = true;
        loaded.SkippedVersion = null;
        loaded.Save();
        await Task.CompletedTask;
    }

    // ---------- 配置读写必须走同一路径（修复“勾选不能保存”） ----------

    static async Task UpdateSettingsReadWriteSamePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "setpath-" + Guid.NewGuid().ToString("N")[..8]);
        // 模拟安装版：应用目录不可写（指向一个已存在的“文件”，令目录创建失败），
        // 配置只能落到 fallback。
        var unwritableDir = Path.Combine(root, "blocked-app-dir");
        var fallback = Path.Combine(root, "fallback", "settings.json");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(unwritableDir, "not a directory"); // 占位文件，目录创建会失败

            var svc = new SettingsService(null, unwritableDir, fallback);
            AssertEqual(fallback, svc.ActiveFilePath, "不可写时活动路径应为 fallback");

            var s = new AppSettings { Role = RunRole.Master, AutoUpdateEnabled = true };
            Assert(svc.Save(s), "保存到 fallback 应成功");

            var loaded = svc.Load();
            AssertEqual(true, loaded.AutoUpdateEnabled, "重开后自动升级开关必须读回 true");
            AssertEqual(RunRole.Master, loaded.Role, "重开后角色必须读回");

            // 应用目录可写时仍优先用应用目录（便携版场景）。
            var writableDir = Path.Combine(root, "writable-app-dir");
            var svc2 = new SettingsService(null, writableDir, Path.Combine(root, "fallback2", "settings.json"));
            AssertEqual(Path.Combine(writableDir, "settings.json"), svc2.ActiveFilePath,
                "可写时活动路径应为应用目录");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- 主站主动连接从站：握手、会话链路、断开剔除 ----------

    static async Task ActiveSlaveConnectionChain()
    {
        var log = new LogService();
        var basePort = 59000 + Random.Shared.Next(400);
        var discoveryPort = basePort + 2;
        var slavePort = basePort + 1;

        var master = new MasterServer(log) { EnableDiscovery = false, AccessKey = "probe-key" };
        var listener = new SlaveListener(log);
        SlaveAgent? acceptedAgent = null;
        var added = new TaskCompletionSource<SlaveConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = new TaskCompletionSource<SlaveConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slaveConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slaveDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        master.SessionAdded += c => added.TrySetResult(c);
        master.SessionRemoved += c => removed.TrySetResult(c);
        listener.ClientAccepted += async tcp =>
        {
            var agent = new SlaveAgent(log)
            {
                AccessKey = "probe-key",
                TargetDirectory = Path.GetTempPath()
            };
            agent.Connected += _ => slaveConnected.TrySetResult();
            agent.Disconnected += _ => slaveDisconnected.TrySetResult();
            acceptedAgent = agent;
            await agent.AcceptAsync(tcp, "主动连接测试从站", Path.GetTempPath());
        };

        try
        {
            await master.StartAsync(basePort, discoveryPort, AppSettings.RemoteDesktopPortDisabled);
            listener.Start(slavePort);

            var displayName = await master.ConnectToSlaveAsync("127.0.0.1", slavePort);
            Assert(!string.IsNullOrEmpty(displayName), "主动连接应返回从站显示名");

            var session = await added.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await slaveConnected.Task.WaitAsync(TimeSpan.FromSeconds(8));
            AssertEqual(1, master.SessionCount, "主动连接成功后主站会话数应为 1");
            Assert(master.GetSessions().Contains(session), "主动连接从站应进入主站会话列表");

            // 复用与被动连接完全一致的消息链路：Ping 不应中断会话。
            var send = typeof(SlaveConnection).GetMethod("SendAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pingTask = (Task)send.Invoke(session, new object[]
            {
                new Envelope { Type = MessageTypes.Ping, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                ReadOnlyMemory<byte>.Empty,
                CancellationToken.None
            })!;
            await pingTask;
            await Task.Delay(200);
            AssertEqual(1, master.SessionCount, "心跳后会话仍应在线");

            // 断开：从站断开 -> 主站 SessionRemoved 剔除。
            acceptedAgent!.Disconnect();
            var gone = await removed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await slaveDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(8));
            AssertEqual(0, master.SessionCount, "断开后主站会话数应为 0");
            AssertEqual(session.Id, gone.Id, "剔除的应正是主动连接进来的从站");
        }
        finally
        {
            await listener.StopAsync();
            await master.StopAsync();
            if (acceptedAgent is not null) await acceptedAgent.DisposeAsync();
        }
    }

    /// <summary>
    /// 从站正在尝试主动连接主站（已发出 Hello、卡在等待 HelloAck）时，
    /// 主站主动连入必须打断该尝试并成功建立会话。
    /// </summary>
    static async Task ActiveSlavePreemptsConnectAttempt()
    {
        var exe = FindConsoleSlaveExe();
        if (exe is null)
        {
            Console.WriteLine("      [诊断] 未找到控制台从站可执行文件，跳过抢占测试");
            return;
        }

        var log = new LogService();
        var basePort = 60000 + Random.Shared.Next(300);
        var fakeMasterPort = basePort;
        var listenPort = basePort + 1;
        var realMasterPort = basePort + 2;
        var discoveryPort = basePort + 3;

        // 假主站：接受 TCP 但不回 HelloAck，让控制台从站卡在主动连接握手阶段。
        var fakeMaster = new TcpListener(IPAddress.Loopback, fakeMasterPort);
        fakeMaster.Start();
        var outboundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TcpClient? outbound = null;
        var fakeAcceptTask = Task.Run(async () =>
        {
            try
            {
                outbound = await fakeMaster.AcceptTcpClientAsync();
                outboundStarted.TrySetResult();
            }
            catch (Exception ex)
            {
                outboundStarted.TrySetException(ex);
            }
        });

        var master = new MasterServer(log) { EnableDiscovery = false };
        var added = new TaskCompletionSource<SlaveConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        master.SessionAdded += c => added.TrySetResult(c);

        Process? slaveProcess = null;
        try
        {
            await master.StartAsync(realMasterPort, discoveryPort, AppSettings.RemoteDesktopPortDisabled);

            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                Arguments = $"--listen-port {listenPort} host 127.0.0.1 port {fakeMasterPort}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            slaveProcess = Process.Start(psi) ?? throw new Exception("无法启动控制台从站进程");

            await outboundStarted.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await Task.Delay(300);

            var displayName = await master.ConnectToSlaveAsync("127.0.0.1", listenPort);
            Assert(!string.IsNullOrEmpty(displayName), "从站应打断主动连接尝试并响应主站主动连接");
            var session = await added.Task.WaitAsync(TimeSpan.FromSeconds(8));
            AssertEqual(1, master.SessionCount, "抢占成功后主站会话数应为 1");
            Assert(master.GetSessions().Contains(session), "抢占成功的从站应进入会话列表");
        }
        finally
        {
            try { outbound?.Close(); } catch { }
            try { fakeMaster.Stop(); } catch { }
            try { await fakeAcceptTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }

            if (slaveProcess is not null)
            {
                try { if (!slaveProcess.HasExited) slaveProcess.Kill(entireProcessTree: true); } catch { }
                slaveProcess.Dispose();
            }

            await master.StopAsync();
        }
    }

    static string? FindConsoleSlaveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".git"))
               && !File.Exists(Path.Combine(dir.FullName, ".git")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            return null;
        }

        foreach (var config in new[] { "Release", "Debug" })
        {
            var candidate = Path.Combine(dir.FullName, "src", "FileDistribution.SlaveConsole",
                "bin", config, "net10.0-windows", "FileDistribution.SlaveConsole.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    // ---------- T7 升级不得覆盖本项目的 settings.json ----------

    static async Task UpdateConfigNotOverwritten()
    {
        // 本项目的 settings.json 就放在程序目录里，且里面的 Role 决定主站/从站。
        // 升级若把它覆盖回发布包里的默认值，主站重启后会变成从站——这是必须守住的边界。
        var copyOver = Svc.GetMethod("CopyOverDirectory", BindingFlags.Public | BindingFlags.Static)!;
        var root = Path.Combine(Path.GetTempPath(), "cfgtest-" + Guid.NewGuid().ToString("N")[..8]);
        var source = Path.Combine(root, "source");
        var target = Path.Combine(root, "target");
        try
        {
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(Path.Combine(source, "tmp"));
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "settings.json"), "{\"Role\":\"Slave\"}");
            File.WriteAllText(Path.Combine(source, "tmp", "junk.dat"), "junk");
            File.WriteAllText(Path.Combine(source, "app.dll"), "NEW-DLL");

            const string masterConfig = "{\"Role\":\"Master\",\"AccessKey\":\"secret\"}";
            File.WriteAllText(Path.Combine(target, "settings.json"), masterConfig);

            var count = (int)copyOver.Invoke(null, new object[] { source, target })!;
            Console.WriteLine($"      [诊断] 覆盖文件数={count}");

            AssertEqual(masterConfig, File.ReadAllText(Path.Combine(target, "settings.json")),
                "升级不得覆盖业务配置 settings.json");
            AssertEqual("NEW-DLL", File.ReadAllText(Path.Combine(target, "app.dll")),
                "普通文件应正常覆盖");
            Assert(!File.Exists(Path.Combine(target, "tmp", "junk.dat")),
                "升级包里的临时目录不应写入程序目录");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- T8 ZIP 升级链路 ----------

    static async Task UpdateZipUpgradeChain()
    {
        var exit = await ZipProbe.Run();
        if (exit != 0) Fail("update_zip_upgrade_chain", "便携 ZIP 升级链路验证失败");
    }

    // ---------- T9 助手端到端 ----------

    static async Task UpdateHelperUpgradeChain()
    {
        var exit = await HelperProbe.Run();
        if (exit != 0) Fail("update_helper_upgrade_chain", "升级助手端到端验证失败");
    }

    // ---------- T10 在线检测（网络不可用时跳过） ----------

    static async Task UpdateCheckLive()
    {
        var result = await InvokeStaticAsync("CheckAsync", null, CancellationToken.None);
        if (result is null) Fail("update_check_live", "检查返回值为空");
        var state = (UpdateCheckState)result!.GetType().GetField("Item1")!.GetValue(result)!;
        var info = result.GetType().GetField("Item2")!.GetValue(result) as UpdateInfo;

        Console.WriteLine($"      [诊断] 状态={state}，当前版本={CurrentVersion}");
        if (state == UpdateCheckState.Offline)
        {
            Console.WriteLine("      [跳过] 无法访问 GitHub，在线链路跳过（不影响离线测试）");
            return;
        }
        if (state == UpdateCheckState.Failed)
        {
            Console.WriteLine("      [跳过] 线上暂无可用 Release，在线链路跳过");
            return;
        }
        if (state == UpdateCheckState.UpToDate)
        {
            Console.WriteLine("      [诊断] 已是最新版本，跳过资产检查");
            return;
        }

        Assert(info is not null, "有更新时应返回版本信息");
        var tag = info!.Tag;
        Assert(tag.StartsWith("v") && tag.Length > 1, $"发布标签格式异常：{tag}");
        Assert(info.Version > CurrentVersion, $"线上版本 {info.Version} 应大于本地版本");

        var download = await InvokeStaticAsync("DownloadAsync", info, null, CancellationToken.None);
        var path = (string)download!;
        Assert(File.Exists(path), "便携包未下载到本地");
        if (!string.IsNullOrWhiteSpace(info.Sha256))
        {
            var verify = InvokeStatic("VerifySha256", path, info.Sha256) as bool?;
            AssertEqual(true, verify, "下载文件 SHA-256 校验");
        }
        File.Delete(path);
    }

    static async Task UpdateSumsAsExistenceProof()
    {
        var latestTag = await InvokeStaticAsync("GetLatestTagAsync", CancellationToken.None) as string;
        if (latestTag is null)
        {
            Console.WriteLine("      [跳过] 取不到最新发布标签（离线或未发布）");
            return;
        }

        var sums = await InvokeStaticAsync("FetchSumsAsync", latestTag, CancellationToken.None);
        if (sums is null)
        {
            Console.WriteLine("      [跳过] 该发布没有校验和清单");
            return;
        }

        var map = (System.Collections.IDictionary)sums!;
        Console.WriteLine($"      [诊断] 清单条目数={map.Count}");
        Assert(map.Count > 0, "校验和清单为空");
        foreach (var name in new[] { "Portable-FD.zip", "Portable-SC.zip" })
        {
            var hash = map.Contains(name) ? map[name] as string : null;
            if (hash is null) continue;
            AssertEqual(64, hash.Length, $"{name} 校验和长度");
            Assert(hash.All(c => "0123456789abcdef".Contains(c)), $"{name} 校验和含非十六进制字符");
        }
    }
}
