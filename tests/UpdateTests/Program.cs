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
using System.Runtime.InteropServices;
using FileDistribution.Core.Master;
using FileDistribution.Core.Protocol;
using FileDistribution.Core.Remote;
using FileDistribution.Core.Slave;
using FileDistribution.Services;
using FileDistribution.Update;
using Codec = FileDistribution.Core.Remote.RdScreenFrameCodec;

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
    static string? _filter;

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

        _filter = args.Length > 0 && args[0].StartsWith("--only:", StringComparison.OrdinalIgnoreCase)
            ? args[0]["--only:".Length..]
            : null;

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
            await Run("rd_session_crypto_isolation", RdSessionCryptoIsolation);
            await Run("rd_frame_aes_gcm_auth", RdFrameAesGcmAuth);
            await Run("rd_screen_frame_tiled_codec", RdScreenFrameTiledCodec);
            await Run("rd_frame_decoder_delta_and_cursor", RdFrameDecoderDeltaAndCursor);
            await Run("rd_udp_receiver_auth", RdUdpReceiverAuth);
            await Run("rd_video_h264_roundtrip", RdVideoH264Roundtrip);
            await Run("rd_video_gop_switch_diag", RdVideoGopSwitchDiag);
            await Run("rd_video_fec_split_recover", RdVideoFecSplitRecover);
            await Run("rd_video_nack_auth", RdVideoNackAuth);
            await Run("rd_video_udp_stream_end_to_end", RdVideoUdpStreamEndToEnd);
            await Run("rd_video_nack_retransmit", RdVideoNackRetransmit);
            await Run("rd_capture_video_smoke", RdCaptureVideoSmoke);
            await Run("rd_remote_desktop_live", RdRemoteDesktopLive);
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
        if (_filter is not null && !name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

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

    // ---------- 远程桌面安全与分块增量 ----------

    static Task RdSessionCryptoIsolation()
    {
        var nonce1 = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var nonce2 = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        AssertEqual(8, nonce1.Length, "nonce 长度");
        Assert(!nonce1.SequenceEqual(nonce2), "两次随机 nonce 不应相同");

        var key1 = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("secret", nonce1);
        var key1Again = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("secret", nonce1);
        var key2 = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("secret", nonce2);
        var keyWrong = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("other", nonce1);
        Assert(key1.SequenceEqual(key1Again), "相同访问密钥与 nonce 应派生相同会话密钥");
        Assert(!key1.SequenceEqual(key2), "不同会话 nonce 应派生不同会话密钥");
        Assert(!key1.SequenceEqual(keyWrong), "不同访问密钥应派生不同会话密钥");
        AssertEqual(32, key1.Length, "AES-256 会话密钥长度");

        var iv1 = FileDistribution.Core.Remote.RdSessionCrypto.BuildIv(nonce1, 1, 0);
        var iv2 = FileDistribution.Core.Remote.RdSessionCrypto.BuildIv(nonce1, 1, 1);
        var iv3 = FileDistribution.Core.Remote.RdSessionCrypto.BuildIv(nonce1, 2, 0);
        Assert(!iv1.SequenceEqual(iv2) && !iv1.SequenceEqual(iv3) && !iv2.SequenceEqual(iv3),
            "每个分片的 GCM IV 必须唯一");
        return Task.CompletedTask;
    }

    static Task RdFrameAesGcmAuth()
    {
        var nonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var key = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("access-key", nonce);
        var payload = new byte[70000];
        new Random(42).NextBytes(payload); // 超过单包上限，触发多分片

        var packets = FileDistribution.Core.Remote.RdFrame.Encode(7, 123, payload, 1920, 1080,
            nonce, key, FileDistribution.Core.Remote.RdScreenFrameCodec.FormatTiled);
        Assert(packets.Count > 1, "超过 60000 字节的画面必须分片");
        AssertEqual(FileDistribution.Core.Remote.RdScreenFrameCodec.FormatTiled, packets[0][11], "帧头格式版本");

        var assembled = new List<byte>();
        foreach (var packet in packets)
        {
            Assert(FileDistribution.Core.Remote.RdFrame.TryParse(packet, out var header), "帧头解析失败");
            AssertEqual(7, (int)header.SessionId, "会话号");
            AssertEqual(123, (int)header.FrameNo, "帧号");
            AssertEqual(1920, header.Width, "画面宽");
            Assert(FileDistribution.Core.Remote.RdFrame.TryDecrypt(packet, header, key, nonce, out var plain),
                "合法分片应通过 AES-GCM 认证");
            assembled.AddRange(plain);
        }

        Assert(assembled.SequenceEqual(payload), "重组后的画面数据应与原始负载一致");

        var first = packets[0];
        Assert(FileDistribution.Core.Remote.RdFrame.TryParse(first, out var h0), "首包解析失败");
        var tampered = (byte[])first.Clone();
        tampered[^1] ^= 0x01; // 篡改 GCM 标签
        Assert(!FileDistribution.Core.Remote.RdFrame.TryDecrypt(tampered, h0, key, nonce, out _),
            "篡改认证标签必须被拒绝");

        var tamperedAad = (byte[])first.Clone();
        tamperedAad[12] ^= 0x01; // 篡改帧头（AAD）
        Assert(FileDistribution.Core.Remote.RdFrame.TryParse(tamperedAad, out var hAad), "篡改头解析失败");
        Assert(!FileDistribution.Core.Remote.RdFrame.TryDecrypt(tamperedAad, hAad, key, nonce, out _),
            "篡改帧头 AAD 必须被拒绝");

        var wrongNonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        Assert(!FileDistribution.Core.Remote.RdFrame.TryDecrypt(first, h0, key, wrongNonce, out _),
            "nonce 不匹配必须被拒绝");
        Assert(!FileDistribution.Core.Remote.RdFrame.TryDecrypt(first, h0,
            FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("wrong", nonce), nonce, out _),
            "错误会话密钥必须被拒绝");
        return Task.CompletedTask;
    }

    static Task RdScreenFrameTiledCodec()
    {
        var tiles = new List<(int, byte[])>
        {
            (0, new byte[] { 0xFF, 0xD8, 0x01 }),
            (6, new byte[] { 0xFF, 0xD8, 0x02, 0x03 })
        };
        var full = Codec.Encode(1024, 768, 256, 4, 3, true, 0.25, 0.75, tiles);
        Assert(Codec.TryParse(full, out var frame) && frame is not null, "分块帧解析失败");
        AssertEqual(1024, frame!.Width, "画面宽");
        AssertEqual(768, frame.Height, "画面高");
        Assert(frame.IsKeyFrame, "关键帧标志");
        AssertEqual(2, frame.Tiles.Count, "脏分块数");
        AssertEqual(6, frame.Tiles[1].Index, "分块序号");
        Assert(Math.Abs(frame.CursorX - 0.25) < 0.001 && Math.Abs(frame.CursorY - 0.75) < 0.001,
            "远端光标归一化坐标");

        var cursorOnly = Codec.Encode(1024, 768, 256, 4, 3, false, -1, -1, []);
        Assert(Codec.TryParse(cursorOnly, out var cursorFrame) && cursorFrame is not null, "光标帧解析失败");
        AssertEqual(0, cursorFrame!.Tiles.Count, "光标帧不携带分块");
        Assert(!cursorFrame.IsKeyFrame, "光标帧不是关键帧");
        Assert(cursorFrame.CursorX < 0 && cursorFrame.CursorY < 0, "无光标 sentinel");

        Assert(!Codec.TryParse([1, 2, 3], out _), "非法短负载应被拒绝");
        var bad = (byte[])full.Clone();
        bad[Codec.HeaderLength + 2] = 0xFF; // 破坏首个分块的 JPEG 长度（越界）
        bad[Codec.HeaderLength + 3] = 0xFF;
        Assert(!Codec.TryParse(bad, out _), "越界分块长度应被拒绝");
        return Task.CompletedTask;
    }

    static Task RdFrameDecoderDeltaAndCursor()
    {
        using var decoder = new FileDistribution.Core.Remote.RdFrameDecoder();
        var firstTile = MakeSolidJpeg(24, 24, System.Drawing.Color.Red);
        var secondTile = MakeSolidJpeg(24, 24, System.Drawing.Color.Blue);

        var key = Codec.Encode(48, 24, 24, 2, 1, true, 0.5, 0.5, [(0, firstTile)]);
        using (var bitmap = decoder.Decode(key, out var bytes))
        {
            Assert(bitmap is not null, "关键帧解码失败");
            AssertEqual(48, bitmap!.Width, "画布宽");
            AssertEqual(24, bitmap.Height, "画布高");
            Assert(bytes > 0, "负载字节数");
        }

        var delta = Codec.Encode(48, 24, 24, 2, 1, false, 0.75, 0.25, [(1, secondTile)]);
        using (var bitmap = decoder.Decode(delta, out _))
        {
            Assert(bitmap is not null, "增量帧解码失败");
            // 左侧沿用关键帧红色块，右侧替换为蓝色块（JPEG 有损，按通道近似判断）。
            AssertColorNear(System.Drawing.Color.Red, bitmap!.GetPixel(5, 5), "未变化分块应保持");
            AssertColorNear(System.Drawing.Color.Blue, bitmap.GetPixel(30, 5), "脏分块应更新");
        }

        decoder.Reset();
        Assert(decoder.Decode(delta, out _) is null, "Reset 后增量帧不应在空画布上合成");
        return Task.CompletedTask;
    }

    static void AssertColorNear(System.Drawing.Color expected, System.Drawing.Color actual, string what)
    {
        Assert(Math.Abs(expected.R - actual.R) <= 8 && Math.Abs(expected.G - actual.G) <= 8 &&
               Math.Abs(expected.B - actual.B) <= 8,
            $"{what}：期望 {expected}，实际 {actual}");
    }

    static byte[] MakeSolidJpeg(int width, int height, System.Drawing.Color color)
    {
        using var bitmap = new System.Drawing.Bitmap(width, height,
            System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(color);
        }

        using var ms = new MemoryStream();
        bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
        return ms.ToArray();
    }

    static async Task RdUdpReceiverAuth()
    {
        var nonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var key = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("udp-access", nonce);
        await using var receiver = new FileDistribution.Core.Remote.RdUdpReceiver(0);
        var frameReceived = new TaskCompletionSource<(int W, int H, byte[] Payload)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.FrameReceived += (_, w, h, data) => frameReceived.TrySetResult((w, h, data));
        receiver.Faulted += msg => Console.WriteLine("      [诊断] " + msg);
        receiver.RegisterSession(9, key, nonce, IPAddress.Loopback);
        receiver.Start();

        using var client = new UdpClient(AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(IPAddress.Loopback, receiver.Port);
        var good = FileDistribution.Core.Remote.RdFrame.Encode(9, 1,
            [0xFF, 0xD8, 0xAA, 0xBB], 640, 360, nonce, key,
            FileDistribution.Core.Remote.RdScreenFrameCodec.FormatTiled)[0];
        await client.SendAsync(good, endpoint);
        var received = await frameReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        AssertEqual(640, received.W, "接收画面宽");
        AssertEqual(360, received.H, "接收画面高");
        Assert(received.Payload.SequenceEqual(new byte[] { 0xFF, 0xD8, 0xAA, 0xBB }), "解密负载一致");

        // 篡改一帧：接收端必须拒绝，且不再触发 FrameReceived。
        var other = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.FrameReceived += (_, _, _, _) => other.TrySetResult(true);
        var tampered = (byte[])good.Clone();
        tampered[^1] ^= 0x80;
        await client.SendAsync(tampered, endpoint);
        Assert(!await OccurredAsync(other.Task, 300), "篡改帧不应触发画面事件");

        receiver.UnregisterSession(9);
        var afterUnregister = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.FrameReceived += (_, _, _, _) => afterUnregister.TrySetResult(true);
        await client.SendAsync(good, endpoint);
        Assert(!await OccurredAsync(afterUnregister.Task, 300), "已注销会话的帧必须被忽略");
    }

    static Task RdVideoH264Roundtrip()
    {
        var diag = FileDistribution.Core.Remote.RdMf.DiagnoseH264();
        Console.WriteLine("      [诊断] " + diag);
        if (!diag.StartsWith("OK", StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        using var encoder = new FileDistribution.Core.Remote.RdH264Encoder(320, 180, 15, 1_500_000);
        using var decoder = new FileDistribution.Core.Remote.RdH264Decoder();
        using var bitmap = new System.Drawing.Bitmap(320, 180, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var streams = new List<byte[]>();

        for (var i = 0; i < 10; i++)
        {
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                g.Clear(i % 2 == 0 ? System.Drawing.Color.CornflowerBlue : System.Drawing.Color.SeaGreen);
                using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                g.FillRectangle(brush, i * 20, 20, 40, 40);
            }

            if (!encoder.Encode(bitmap, i == 0 || i == 5, out var nal, out var isKey) || nal.Length == 0)
            {
                continue; // 编码器可能缓存 1–2 帧做码率控制
            }

            Assert(nal.Length >= 4 && ((nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1)
                                       || (nal[0] == 0 && nal[1] == 0 && nal[2] == 1)),
                "H.264 输出应为 Annex-B 起始码格式");
            streams.Add(nal);
        }

        Console.WriteLine($"      [诊断] 编码完成 {streams.Count} 帧");
        Assert(streams.Count >= 4, $"H.264 编码帧数不足：{streams.Count}");

        var decoded = 0;
        foreach (var nal in streams)
        {
            using var frame = decoder.Decode(nal);
            if (frame is null) continue;
            AssertEqual(320, frame.Width, "解码画面宽");
            AssertEqual(192, frame.Height, "解码画面高（H.264 宏块对齐）");
            decoded++;
        }

        Assert(decoded >= 3, $"H.264 解码帧数不足：{decoded}/{streams.Count}");
        Console.WriteLine($"      [诊断] 编码 {streams.Count} 帧，解码 {decoded} 帧，首帧 {streams[0].Length} 字节");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 诊断与回归：验证 GOP=1 是否每帧 IDR、中途丢帧后解码能否恢复、
    /// 分辨率切换（切换画质时编码器重建）后同一个解码器能否继续解码。
    /// </summary>
    static Task RdVideoGopSwitchDiag()
    {
        var diag = FileDistribution.Core.Remote.RdMf.DiagnoseH264();
        Console.WriteLine("      [诊断] " + diag);
        if (!diag.StartsWith("OK", StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        // 1) GOP 检查：不强制关键帧时是否每帧都是 IDR。
        using (var encoder = new FileDistribution.Core.Remote.RdH264Encoder(320, 240, 30, 3_000_000))
        using (var bitmap = new System.Drawing.Bitmap(320, 240, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
        {
            var total = 0;
            var idr = 0;
            for (var i = 0; i < 12; i++)
            {
                DrawMovingSquare(bitmap, i, 320, 240);
                if (!encoder.Encode(bitmap, false, out var nal, out var isKey) || nal.Length == 0)
                {
                    continue;
                }

                total++;
                if (isKey)
                {
                    idr++;
                }
            }

            Console.WriteLine($"      [诊断] GOP 检查：{total} 帧中 IDR {idr} 帧");
            Assert(idr == total, $"GOP=1 未生效：{total} 帧中只有 {idr} 帧 IDR");
        }

        // 2) 丢帧恢复：跳过 2 帧后解码应能立即从下一个 IDR 恢复。
        using (var encoder = new FileDistribution.Core.Remote.RdH264Encoder(320, 240, 30, 3_000_000))
        using (var decoder = new FileDistribution.Core.Remote.RdH264Decoder())
        using (var bitmap = new System.Drawing.Bitmap(320, 240, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
        {
            var streams = new List<byte[]>();
            for (var i = 0; i < 8; i++)
            {
                DrawMovingSquare(bitmap, i, 320, 240);
                if (encoder.Encode(bitmap, i == 0, out var nal, out _) && nal.Length > 0)
                {
                    streams.Add(nal);
                }
            }

            // 模拟丢帧：解码第 1 帧后丢弃第 2、3 帧。
            var recoveredAfter = -1;
            using (var _ = decoder.Decode(streams[0])) { }
            for (var i = 3; i < streams.Count; i++)
            {
                using var frame = decoder.Decode(streams[i]);
                if (frame is not null && recoveredAfter < 0)
                {
                    recoveredAfter = i;
                }
            }

            Console.WriteLine($"      [诊断] 丢帧恢复：丢 2 帧后第 {recoveredAfter} 帧恢复解码");
            Assert(recoveredAfter >= 0, "丢帧后解码器未能恢复");
        }

        // 3) 分辨率切换：同一个解码器从 640x480 流切到 320x240 流（模拟主从站切换画质）。
        using (var decoder = new FileDistribution.Core.Remote.RdH264Decoder())
        {
            var firstNulls = EncodeDecodeSize(640, 480, decoder, out var firstOk);
            var secondNulls = EncodeDecodeSize(320, 240, decoder, out var secondOk);
            Console.WriteLine($"      [诊断] 分辨率切换：640x480 解码 {firstOk} 帧（前 {firstNulls} 帧无输出），" +
                              $"切到 320x240 后解码 {secondOk} 帧（前 {secondNulls} 帧无输出）");
            Assert(firstOk >= 2, "640x480 阶段解码帧数不足");
            Assert(secondOk >= 2, $"分辨率切换后解码器无法恢复（无输出 {secondNulls} 帧后仅 {secondOk} 帧成功）");
        }

        return Task.CompletedTask;
    }

    static int EncodeDecodeSize(int width, int height, FileDistribution.Core.Remote.RdH264Decoder decoder, out int decoded)
    {
        using var encoder = new FileDistribution.Core.Remote.RdH264Encoder(width, height, 30, 3_000_000);
        using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        decoded = 0;
        var nulls = 0;
        var leadingNulls = -1;
        for (var i = 0; i < 8; i++)
        {
            DrawMovingSquare(bitmap, i, width, height);
            if (!encoder.Encode(bitmap, i == 0, out var nal, out _) || nal.Length == 0)
            {
                continue;
            }

            using var frame = decoder.Decode(nal);
            if (frame is null)
            {
                nulls++;
                continue;
            }

            if (leadingNulls < 0)
            {
                leadingNulls = nulls;
            }

            decoded++;
        }

        return leadingNulls < 0 ? nulls : leadingNulls;
    }

    static void DrawMovingSquare(System.Drawing.Bitmap bitmap, int i, int width, int height)
    {
        using var g = System.Drawing.Graphics.FromImage(bitmap);
        g.Clear(i % 2 == 0 ? System.Drawing.Color.CornflowerBlue : System.Drawing.Color.SeaGreen);
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
        g.FillRectangle(brush, (i * 20) % Math.Max(1, width - 40), 20, 40, 40);
    }

    static Task RdVideoFecSplitRecover()
    {
        var nal = new byte[RdVideoStream.ChunkSize * RdVideoStream.DataShardsPerGroup * 2 + 137];
        new Random(42).NextBytes(nal);
        var payload = FileDistribution.Core.Remote.RdVideoFrameCodec.Encode(
            nal, 1920, 1080, true, 1234, 5678);
        var shards = FileDistribution.Core.Remote.RdVideoFec.Split(payload, out var dataCount);
        Assert(dataCount > RdVideoStream.DataShardsPerGroup, "视频帧应拆成多个 FEC 组");

        // 每组的第 1 个数据分片丢失，用组内 XOR 校验片恢复。
        var received = new Dictionary<ushort, byte[]>();
        for (var i = 0; i < shards.Count; i++)
        {
            if (i % (RdVideoStream.DataShardsPerGroup + 1) == 1) continue;
            received[(ushort)i] = shards[i];
        }

        Assert(FileDistribution.Core.Remote.RdVideoFec.TryAssemble(received, out var recovered, out var missing),
            $"XOR FEC 应恢复每组 1 个丢失分片，缺失：{string.Join(',', missing)}");
        Assert(recovered.SequenceEqual(payload), "FEC 恢复后的视频负载必须与原始负载一致");
        Assert(FileDistribution.Core.Remote.RdVideoFrameCodec.TryParse(recovered, out var frame) && frame is not null,
            "恢复后的视频负载应可解析");
        AssertEqual(true, frame!.IsKeyFrame, "关键帧标志");
        AssertEqual(1920, frame.Width, "画面宽度");
        AssertEqual(1080, frame.Height, "画面高度");
        AssertEqual(1234, frame.CursorX, "光标 X");
        AssertEqual(5678, frame.CursorY, "光标 Y");
        Assert(frame.Bitstream.SequenceEqual(nal), "H.264 字节流必须一致");

        // 同一组丢失 2 个分片时 FEC 无法恢复，应给出 NACK 请求序号。
        var damaged = new Dictionary<ushort, byte[]>();
        for (var i = 0; i < shards.Count; i++)
        {
            if (i == 0 || i == 1) continue;
            damaged[(ushort)i] = shards[i];
        }

        Assert(!FileDistribution.Core.Remote.RdVideoFec.TryAssemble(damaged, out _, out missing)
               && missing.Contains(0) && missing.Contains(1),
            "同组丢失 2 个分片时必须报告 NACK 序号");
        return Task.CompletedTask;
    }

    static Task RdVideoNackAuth()
    {
        var nonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var key = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("test-key", nonce);
        var nack = FileDistribution.Core.Remote.RdVideoNack.Encode(77, [0, 3, 12]);
        Assert(FileDistribution.Core.Remote.RdVideoNack.TryParse(nack, out var frameNo, out var missing),
            "NACK 负载应可解析");
        AssertEqual((ushort)77, frameNo, "NACK 帧号");
        Assert(missing.SequenceEqual(new ushort[] { 0, 3, 12 }), "NACK 分片序号");

        var packet = FileDistribution.Core.Remote.RdFrame.EncodePacket(
            FileDistribution.Core.Remote.RdMessageTypes.Nack, 5, frameNo, 1, 0,
            nack, 0, 0, nonce, key);
        Assert(FileDistribution.Core.Remote.RdFrame.TryParse(packet, out var header)
               && header.Type == FileDistribution.Core.Remote.RdMessageTypes.Nack,
            "NACK 数据报应可解析");
        Assert(FileDistribution.Core.Remote.RdFrame.TryDecrypt(packet, header, key, nonce, out var plain)
               && plain.SequenceEqual(nack), "NACK 数据报应通过 AES-GCM 认证解密");

        var wrong = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("other-key", nonce);
        Assert(!FileDistribution.Core.Remote.RdFrame.TryDecrypt(packet, header, wrong, nonce, out _),
            "错误密钥不得通过 NACK 认证");
        return Task.CompletedTask;
    }

    static async Task RdVideoUdpStreamEndToEnd()
    {
        var nonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var key = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("stream-key", nonce);
        await using var receiver = new FileDistribution.Core.Remote.RdUdpReceiver(0);
        await using var sender = new FileDistribution.Core.Remote.RdUdpSender(
            new IPEndPoint(IPAddress.Loopback, receiver.Port), nonce, key);
        receiver.RegisterSession(11, key, nonce, IPAddress.Loopback);
        receiver.Start();

        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.FrameReceived += (sessionId, w, h, payload) =>
        {
            if (sessionId == 11) received.TrySetResult(payload);
        };

        var nal = new byte[RdVideoStream.ChunkSize * 4 + 55];
        new Random(7).NextBytes(nal);
        var payload = FileDistribution.Core.Remote.RdVideoFrameCodec.Encode(nal, 640, 360, true, 100, 200);
        await sender.SendVideoFrameAsync(11, 1, payload, 640, 360, CancellationToken.None);
        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (!got.SequenceEqual(payload))
        {
            var firstDiff = 0;
            while (firstDiff < Math.Min(got.Length, payload.Length) && got[firstDiff] == payload[firstDiff]) firstDiff++;
            Console.WriteLine($"      [诊断] 长度 got={got.Length} expect={payload.Length} 首个差异={firstDiff}");
        }
        Assert(got.SequenceEqual(payload), "UDP 视频流端到端重组结果必须一致");
        Assert(FileDistribution.Core.Remote.RdVideoFrameCodec.TryParse(got, out var frame) && frame is not null,
            "UDP 视频帧应可解析");
        Assert(frame!.Bitstream.SequenceEqual(nal), "UDP 视频流 H.264 内容必须一致");
        receiver.UnregisterSession(11);
    }

    static async Task RdVideoNackRetransmit()
    {
        var nonce = FileDistribution.Core.Remote.RdSessionCrypto.NewNonce();
        var key = FileDistribution.Core.Remote.RdSessionCrypto.DeriveKey("nack-key", nonce);
        await using var receiver = new FileDistribution.Core.Remote.RdUdpReceiver(0);
        receiver.RegisterSession(21, key, nonce, IPAddress.Loopback);
        receiver.Start();

        using var proxy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var senderEndPoint = (IPEndPoint?)null;
        var masterEndPoint = new IPEndPoint(IPAddress.Loopback, receiver.Port);
        using var proxyCts = new CancellationTokenSource();
        var proxyTask = Task.Run(async () =>
        {
            while (!proxyCts.IsCancellationRequested)
            {
                try
                {
                    var pkt = await proxy.ReceiveAsync(proxyCts.Token);
                    if (pkt.RemoteEndPoint.Equals(masterEndPoint))
                    {
                        if (senderEndPoint is not null)
                        {
                            await proxy.SendAsync(pkt.Buffer, senderEndPoint, proxyCts.Token);
                        }
                        continue;
                    }

                    senderEndPoint = pkt.RemoteEndPoint;
                    if (FileDistribution.Core.Remote.RdFrame.TryParse(pkt.Buffer, out var header)
                        && header.Type == FileDistribution.Core.Remote.RdMessageTypes.ScreenFrame
                        && header.FragmentIndex == 1)
                    {
                        continue; // 模拟第一个 FEC 组丢失 1 个数据分片，应触发 NACK 重传。
                    }

                    await proxy.SendAsync(pkt.Buffer, masterEndPoint, proxyCts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
            }
        });

        await using var sender = new FileDistribution.Core.Remote.RdUdpSender(
            new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)proxy.Client.LocalEndPoint!).Port), nonce, key);
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.FrameReceived += (sessionId, _, _, payload) =>
        {
            if (sessionId == 21) received.TrySetResult(payload);
        };

        var nal = new byte[RdVideoStream.ChunkSize * 3 + 77];
        new Random(11).NextBytes(nal);
        var payload = FileDistribution.Core.Remote.RdVideoFrameCodec.Encode(nal, 800, 450, true);
        await sender.SendVideoFrameAsync(21, 1, payload, 800, 450, CancellationToken.None);
        try
        {
            var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert(got.SequenceEqual(payload), "NACK 重传后 UDP 视频帧应完整恢复");
        }
        finally
        {
            proxyCts.Cancel();
            try { await proxyTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            receiver.UnregisterSession(21);
        }
    }

    static async Task RdCaptureVideoSmoke()
    {
        var diag = FileDistribution.Core.Remote.RdMf.DiagnoseH264();
        Console.WriteLine("      [诊断] " + diag);
        if (!diag.StartsWith("OK", StringComparison.Ordinal))
        {
            return;
        }

        using var capture = new FileDistribution.Core.Remote.RdScreenCapture();
        var bounds = FileDistribution.Core.Remote.RdScreenCapture.GetVirtualScreenBounds();
        Console.WriteLine($"      [诊断] 虚拟桌面 {bounds.Width}x{bounds.Height}");
        var preset = FileDistribution.Core.Remote.RdQualityPreset.Presets[1]; // 低
        var width = Math.Max(2, (int)Math.Round(bounds.Width * preset.Scale));
        var height = Math.Max(2, (int)Math.Round(bounds.Height * preset.Scale));
        width -= width & 1;
        height -= height & 1;
        Console.WriteLine($"      [诊断] 编码器 {width}x{height} @ {preset.Fps}fps {preset.GetBitrateBps()}bps");

        using var encoder = new FileDistribution.Core.Remote.RdH264Encoder(width, height,
            preset.Fps, preset.GetBitrateBps());
        var sent = 0;
        var bytes = 0L;
        GetCursorPos(out var origin);
        for (var i = 0; i < 30; i++)
        {
            // 每帧轻微移动鼠标，触发光标变化确保编码有输出（静止桌面会跳过编码）。
            SetCursorPos(origin.X + (i % 2), origin.Y + (i % 3));
            var frame = capture.CaptureVideo(preset, encoder);
            if (frame is null)
            {
                Console.WriteLine($"      [诊断] 第 {i} 帧无输出");
                continue;
            }

            Assert(frame.Width == width && frame.Height == height,
                $"采集尺寸 {frame.Width}x{frame.Height} 与编码器 {width}x{height} 不一致");
            var shards = FileDistribution.Core.Remote.RdVideoFec.Split(frame.Payload, out _);
            sent++;
            bytes += frame.Payload.Length;
            await Task.Delay(1000 / preset.Fps);
        }

        Console.WriteLine($"      [诊断] 采集编码 {sent} 帧，共 {bytes / 1024.0:F0} KB");
        SetCursorPos(origin.X, origin.Y);
        // 真实桌面可能完全静止（光标与像素均无变化），设计上会跳过编码只出关键帧；
        // 连续多帧编码能力由 rd_video_h264_roundtrip / rd_remote_desktop_live 覆盖。
        Assert(sent >= 1, $"真实桌面视频编码帧数不足：{sent}");
    }

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out System.Drawing.Point point);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    static async Task RdRemoteDesktopLive()
    {
        // 端到端：真实采集 + H.264 编码 + UDP 视频流 + 主站解码链路，
        // 用于复现 GUI 从站开启远程桌面即退出的原生崩溃。
        var log = new LogService();
        log.EntryAdded += entry => Console.WriteLine($"      [日志] {entry.TimeText} {entry.LevelText} {entry.Message}");
        var basePort = 59500 + Random.Shared.Next(400);
        var slavePort = basePort + 1;
        var discoveryPort = basePort + 2;

        var master = new MasterServer(log) { EnableDiscovery = false, AccessKey = "rd-key" };
        var listener = new SlaveListener(log);
        SlaveAgent? agent = null;
        var sessionAdded = new TaskCompletionSource<SlaveConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameCount = 0;

        master.SessionAdded += c => sessionAdded.TrySetResult(c);
        master.RemoteDesktopFrameReceived += (sessionId, slave, w, h, payload) =>
        {
            frameCount++;
            if (frameCount == 2) frames.TrySetResult();
        };
        listener.ClientAccepted += async tcp =>
        {
            agent = new SlaveAgent(log)
            {
                AccessKey = "rd-key",
                TargetDirectory = Path.GetTempPath()
            };
            await agent.AcceptAsync(tcp, "远程桌面测试从站", Path.GetTempPath());
        };

        try
        {
            await master.StartAsync(basePort, discoveryPort, AppSettings.RemoteDesktopPortAuto);
            listener.Start(slavePort);
            await master.ConnectToSlaveAsync("127.0.0.1", slavePort);
            var session = await sessionAdded.Task.WaitAsync(TimeSpan.FromSeconds(8));

            var opened = await master.OpenRemoteDesktopAsync(session, 1);
            Assert(opened is not null && opened.Value > 0, "远程桌面会话应成功开启");

            await frames.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Console.WriteLine($"      [诊断] 主站共收到 {frameCount} 帧画面");

            await master.CloseRemoteDesktopAsync(session);
        }
        catch (TimeoutException)
        {
            Console.WriteLine($"      [诊断] 等待画面超时，主站共收到 {frameCount} 帧");
            throw;
        }
        finally
        {
            agent?.Disconnect();
            await listener.StopAsync();
            await master.StopAsync();
        }
    }

    /// <summary>等待指定时间内信号是否出现；超时返回 false。</summary>
    static async Task<bool> OccurredAsync(Task signal, int timeoutMs)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(timeoutMs)).ConfigureAwait(false);
        return completed == signal;
    }
}
