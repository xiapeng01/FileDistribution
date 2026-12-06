using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FileDistribution.Common;
using FileDistribution.Core;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Remote;
using FileDistribution.Core.Slave;
using FileDistribution.Core.Transport;
using FileDistribution.Services;

namespace FileDistribution.SlaveConsole;

/// <summary>
/// 从站控制台版：完整从站功能，但不持久化参数。
/// 不带参数：交互模式——输入接收目录与主站 IP；为空或不可达则自动扫描；
/// 仅一个主站自动连接，多个主站倒计时 20 秒人工选择（超时连第一个）；断开后定时自动重连并打印提示。
/// --auto：静默模式——跳过全部人工输入，自动连接扫描到的第一个主站；
/// 接收目录以主站下发的为准，主站未下发时回退程序目录下的 tmp；被主站移出后自动重新扫描（适合计划任务/服务运行）。
/// --resume-upgrade：升级重启内部参数——跳过输入，直接重连升级前保存的主站；恢复信息失效时退回自动扫描。
/// --admin：以管理员权限运行（触发 UAC 提权重启）；提权后主站下发的脚本以管理员权限执行。
/// </summary>
internal static class Program
{
    private const int DefaultTcpPort = 5177;
    private const int DefaultDiscoveryPort = 5178;
    private const string ResumeArgument = "--resume-upgrade";
    private const string AdminArgument = "--admin";
    private const string ResumeFileName = "upgrade-resume.json";
    private const int ResumeMaxFailures = 3;
    private const int ManualChoiceSeconds = 20;

    /// <summary>访问密钥参数名：--access-key &lt;密钥&gt;。</summary>
    private const string AccessKeyArgument = "--access-key";
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReScanDelayAfterKick = TimeSpan.FromSeconds(60);

    private static readonly object ConsoleLock = new();
    private static TaskCompletionSource<string> _disconnectSignal = CreateSignal();
    private static SlaveAgent? _activeAgent;
    private static bool _autoStart;
    private static bool _resumeUpgrade;
    private static string? _lastDiscoverySummary;
    private static string _accessKey = string.Empty;

    /// <summary>升级重启恢复信息；只在 --resume-upgrade 时读取一次，读取后立即删除。</summary>
    private sealed class UpgradeResumeState
    {
        public string MasterId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public string MachineName { get; set; } = string.Empty;
        public int SlaveCount { get; set; }
        public int QuicPort { get; set; }
        public string? QuicThumbprint { get; set; }
        public List<string> Hosts { get; set; } = new();
        public string TargetDirectory { get; set; } = string.Empty;
        public DateTime SavedAtUtc { get; set; }
    }

    /// <summary>读取 --access-key 参数；未提供时返回空字符串（不校验）。</summary>
    private static string ReadAccessKeyArgument(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals(AccessKeyArgument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return args[i + 1];
            }

            Write($"参数 {AccessKeyArgument} 缺少密钥值。");
            return string.Empty;
        }

        return string.Empty;
    }

    /// <summary>
    /// 取出命令行里待上传的文件/文件夹路径。
    ///
    /// 控制台从站没有窗口可供拖放，因此用"把文件拖到 exe 上启动"作为拖放入口：
    /// 资源管理器会把被拖入的路径作为启动参数传进来。
    /// </summary>
    private static List<string> ReadDropPaths(string[] args)
    {
        var result = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                // 带值的参数（--access-key <密钥>）要连同它的值一起跳过。
                if (arg.Equals(AccessKeyArgument, StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                }

                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(arg.Trim());
            }
            catch
            {
                continue;
            }

            if (File.Exists(full) || Directory.Exists(full))
            {
                result.Add(full);
            }
        }

        return result;
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 远程桌面：尽早启用 Per-Monitor DPI 感知，否则采集到的画面会被降采样。
        RdScreenCapture.EnsureDpiAwareness();

        _autoStart = args.Any(arg => arg.Equals("--auto", StringComparison.OrdinalIgnoreCase));
        _resumeUpgrade = args.Any(arg => arg.Equals(ResumeArgument, StringComparison.OrdinalIgnoreCase));
        if (_resumeUpgrade)
        {
            // 升级重启属于无人值守恢复：跳过全部输入，直接重连升级前的主站。
            _autoStart = true;
        }

        // --access-key <密钥>：主站设置了访问密钥时必须提供，否则连接会被拒绝。
        _accessKey = ReadAccessKeyArgument(args);

        // 拖到 exe 上启动时，被拖入的路径会作为启动参数传进来：连上主站后上传给主站。
        var dropPaths = ReadDropPaths(args);
        if (dropPaths.Count > 0)
        {
            Write($"检测到拖入的 {dropPaths.Count} 个项目，连接主站后将上传：");
            foreach (var path in dropPaths)
            {
                Write($"  {path}");
            }
        }

        // --admin：以管理员权限运行。脚本由本进程派生的 cmd.exe 执行，会继承本进程的访问令牌，
        // 因此从站提权后主站下发的脚本即拥有管理员权限。已是管理员时直接继续运行。
        if (args.Any(arg => arg.Equals(AdminArgument, StringComparison.OrdinalIgnoreCase)) &&
            !IdentityHelper.IsAdministrator)
        {
            Write("正在请求管理员权限（请在 UAC 弹窗中允许）…");
            if (IdentityHelper.TryRelaunchElevated())
            {
                return 0;
            }

            Write("未能取得管理员权限，将以当前权限继续运行；主站下发的脚本也不会拥有管理员权限。");
        }

        // 清理上次运行残留在 exe 目录 tmp 下的过期临时文件。
        TempPaths.CleanStale();

        var log = new LogService();
        log.EntryAdded += entry =>
        {
            lock (ConsoleLock)
            {
                Console.WriteLine($"[{entry.TimeText}] [{entry.LevelText}] {entry.Message}");
            }
        };

        WriteBanner();

        if (!_autoStart)
        {
            WriteUsage();
        }

        var targetDirectory = _autoStart ? string.Empty : PromptTargetDirectory();
        var clientName = Environment.MachineName;
        Console.WriteLine($"本机名称：{clientName}");
        Console.WriteLine();

        MasterBeacon? lastBeacon = null;
        if (_resumeUpgrade)
        {
            lastBeacon = TryLoadUpgradeResume(out var savedTargetDirectory);
            if (!string.IsNullOrWhiteSpace(savedTargetDirectory))
            {
                targetDirectory = savedTargetDirectory;
            }

            if (lastBeacon is not null)
            {
                Write($"升级重启完成，跳过参数输入；恢复记录为 {lastBeacon.Host}:{lastBeacon.Port}，正在从记录的地址中择优重连…");
            }
            else
            {
                Write("升级恢复信息无效或已过期，转入自动扫描…");
            }
        }

        var reconnectFailures = 0;
        while (true)
        {
            MasterBeacon? beacon = null;
            if (lastBeacon is not null)
            {
                // 断线后进入重连流程：优先只尝试刚才的主站，但使用恢复信息中的全部地址择优连接。
                Write($"连接已断开，{ReconnectDelay.TotalSeconds:0} 秒后重连原主站（恢复记录 {lastBeacon.Host}:{lastBeacon.Port}）…");
                await Task.Delay(ReconnectDelay).ConfigureAwait(false);

                while (true)
                {
                    var ranked = await RankMastersAsync(new[] { lastBeacon }).ConfigureAwait(false);
                    var target = ranked.FirstOrDefault(c => c.CanConnect)?.Beacon ?? lastBeacon;
                    Write($"正在重连 {target.Host}:{target.Port}…");
                    if (await TryConnectAsync(target, clientName, targetDirectory, log).ConfigureAwait(false))
                    {
                        beacon = target;
                        reconnectFailures = 0;
                        break;
                    }

                    reconnectFailures++;
                    if (_resumeUpgrade && reconnectFailures >= ResumeMaxFailures)
                    {
                        Write($"升级后连续 {ResumeMaxFailures} 次重连失败，转入自动扫描主站…");
                        _resumeUpgrade = false;
                        lastBeacon = null;
                        break;
                    }

                    Write($"重连失败，{ReconnectDelay.TotalSeconds:0} 秒后再次尝试…");
                    await Task.Delay(ReconnectDelay).ConfigureAwait(false);
                }

                if (beacon is null)
                {
                    continue;
                }
            }
            else
            {
                var selected = await SelectMasterAsync(log).ConfigureAwait(false);
                if (selected is null)
                {
                    continue;
                }

                if (!await TryConnectAsync(selected, clientName, targetDirectory, log).ConfigureAwait(false))
                {
                    Write("连接失败，重新进入主站选择流程…");
                    continue;
                }

                beacon = selected;
            }

            // 拖放入口：把文件/文件夹拖到 exe 上启动时，路径会作为参数传进来，
            // 连上主站后立即把它们传过去。
            if (dropPaths.Count > 0 && _activeAgent is { IsConnected: true } agent)
            {
                Write($"正在向主站传送拖入的 {dropPaths.Count} 个项目…");
                var (accepted, message) = await agent
                    .UploadDroppedFilesAsync(dropPaths, -1, -1)
                    .ConfigureAwait(false);
                Write(accepted ? $"拖放上传完成：{message}" : $"拖放上传未完成：{message}");

                // 只传一次：重连时不重复上传同一批文件。
                dropPaths.Clear();
            }

            var reason = await WaitDisconnectedAsync().ConfigureAwait(false);
            Write($"连接已断开：{reason}");

            if (_activeAgent is { WasKicked: true })
            {
                if (_autoStart)
                {
                    // 静默模式无人值守：不等待人工确认，稍后自动重新扫描主站。
                    Write($"已被主站移出分发列表，{ReScanDelayAfterKick.TotalSeconds:0} 秒后重新扫描主站…");
                    await Task.Delay(ReScanDelayAfterKick).ConfigureAwait(false);
                    lastBeacon = null;
                    continue;
                }

                // 与图形界面的从站一致：被主站剔除后暂停自动重连，等待人工确认。
                Write("已被主站移出分发列表，暂停自动重连。按回车重新进入主站选择流程（Ctrl+C 退出）…");

                if (Console.ReadLine() is null)
                {
                    // 标准输入已关闭（EOF/重定向）：无法继续交互，干净退出。
                    return 0;
                }

                lastBeacon = null;
                continue;
            }

            lastBeacon = beacon;
        }
    }

    private static void WriteBanner()
    {
        Console.WriteLine("==============================================");
        Console.WriteLine("  目录分发工具 - 从站控制台 (FileDistribution.SlaveConsole)");
        Console.WriteLine("  From Mica Apps");
        Console.WriteLine($"  Version {BuildInfo.Version}");
        Console.WriteLine("==============================================");
        Console.WriteLine();
    }

    /// <summary>交互模式启动时的用法提示。</summary>
    private static void WriteUsage()
    {
        Console.WriteLine("用法：FileDistribution.SlaveConsole [--auto] [--admin] [文件或文件夹…]");
        Console.WriteLine("  --auto  静默启动：跳过全部人工输入，自动连接扫描到的第一个主站；");
        Console.WriteLine("          接收目录以主站下发的为准，主站未下发时使用程序目录下的 tmp。");
        Console.WriteLine("  --admin 以管理员权限启动（弹出 UAC）；主站下发的脚本随之以管理员权限执行。");
        Console.WriteLine("  文件…  把文件或文件夹拖到本 exe 上启动即可，连接主站后自动上传。");
        Console.WriteLine();
    }

    private static void Write(string message)
    {
        lock (ConsoleLock)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
        }
    }

    private static TaskCompletionSource<string> CreateSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<string> WaitDisconnectedAsync()
        => await _disconnectSignal.Task.ConfigureAwait(false);

    /// <summary>
    /// 请求输入接收目录：留空或输入无效时不强制重问，返回空字符串——
    /// 连接主站后以主站下发的默认接收目录为准；主站也未指定时自动回退到 exe 目录下的 tmp 临时目录。
    /// </summary>
    private static string PromptTargetDirectory()
    {
        Console.Write("请输入接收目录（直接回车 = 以主站默认接收目录为准）：");
        var input = Console.ReadLine()?.Trim();

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.WriteLine("未指定接收目录，连接后将采用主站下发的默认接收目录。");
            Console.WriteLine();
            return string.Empty;
        }

        try
        {
            var invalid = DirectoryInstaller.ValidateTargetDirectory(input);
            if (invalid is not null)
            {
                Console.WriteLine($"目录无效（{invalid}），连接后将采用主站下发的默认接收目录。");
                Console.WriteLine();
                return string.Empty;
            }

            Directory.CreateDirectory(input);
            Console.WriteLine($"接收目录：{PathHelper.NormalizeDirectory(input)}");
            Console.WriteLine();
            return PathHelper.NormalizeDirectory(input);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"无法使用该目录（{ex.Message}），连接后将采用主站下发的默认接收目录。");
            Console.WriteLine();
            return string.Empty;
        }
    }

    /// <summary>
    /// 主站选择流程：静默模式直接自动扫描连第一个；
    /// 交互模式先请求输入 IP（为空或不可达则自动扫描），
    /// 扫描到 1 个自动连接，多个倒计时 20 秒人工选择，超时连第一个。
    /// </summary>
    private static async Task<MasterBeacon?> SelectMasterAsync(LogService log)
    {
        if (_autoStart)
        {
            return await AutoPickFirstMasterAsync(log).ConfigureAwait(false);
        }

        Console.Write("请输入主站 IP（IP 或 IP:TCP端口，直接回车自动扫描）：");
        var input = Console.ReadLine()?.Trim();
        Console.WriteLine();

        if (!string.IsNullOrWhiteSpace(input))
        {
            var beacon = await ResolveManualInputAsync(input, log).ConfigureAwait(false);
            if (beacon is not null)
            {
                return beacon;
            }

            Write("输入的地址不可达，转入自动扫描…");
        }

        return await ScanAndPickAsync(log).ConfigureAwait(false);
    }

    /// <summary>静默模式主站选择：持续扫描，直接连接发现的第一个主站（无人工输入与倒计时）。</summary>
    private static async Task<MasterBeacon?> AutoPickFirstMasterAsync(LogService log)
    {
        var known = new Dictionary<string, MasterBeacon>(StringComparer.OrdinalIgnoreCase);
        await using var discovery = new SlaveDiscoveryService();

        discovery.MastersChanged += masters =>
        {
            lock (known)
            {
                foreach (var master in masters)
                {
                    known[$"{master.Host}:{master.Port}"] = master;
                }
            }
        };

        discovery.Start(DefaultDiscoveryPort, (int)ScanInterval.TotalSeconds);

        while (true)
        {
            Write($"正在扫描局域网主站（UDP {DefaultDiscoveryPort}，每 {ScanInterval.TotalSeconds:0} 秒一轮，广播无应答时自动网段单播兜底）…");
            await Task.Delay(ScanInterval + TimeSpan.FromSeconds(1)).ConfigureAwait(false);

            List<MasterBeacon> snapshot;
            lock (known)
            {
                snapshot = known.Values.ToList();
            }

            var ranked = await RankMastersAsync(snapshot).ConfigureAwait(false);
            WriteDiscoverySummary(ranked);

            var connectable = ranked.Where(c => c.CanConnect).Select(c => c.Beacon).ToList();
            if (connectable.Count == 0)
            {
                continue;
            }

            var first = connectable[0];
            log.Success($"已发现主站：{first.Name}（{first.Host}:{first.Port}），自动连接。");
            return first;
        }
    }

    /// <summary>解析并探测手动输入的主站地址；不可达返回 null（由调用方转入扫描）。</summary>
    private static async Task<MasterBeacon?> ResolveManualInputAsync(string input, LogService log)
    {
        var parts = input.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var host = parts[0];

        var tcpPort = DefaultTcpPort;
        if (parts.Length > 1 && (!int.TryParse(parts[1], out tcpPort) || tcpPort is <= 0 or > 65535))
        {
            Write($"端口无效：{parts[1]}，使用默认端口 {DefaultTcpPort}。");
            tcpPort = DefaultTcpPort;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            Write($"IP 格式无效：{host}。");
            return null;
        }

        Write($"正在探测 {host}:{tcpPort}…");
        if (!await ProbeTcpAsync(host, tcpPort).ConfigureAwait(false))
        {
            Write($"{host}:{tcpPort} 不可达。");
            return null;
        }

        await using var discovery = new SlaveDiscoveryService();
        var beacon = await discovery.ProbeDirectAsync(
            new IPEndPoint(address, DefaultDiscoveryPort), DefaultDiscoveryPort, TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);

        if (beacon is not null)
        {
            log.Success($"主站可达：{beacon.Name}（{beacon.Host}:{beacon.Port}）");
            return beacon;
        }

        // UDP 发现无应答但 TCP 可达时，直接用输入的地址连接。
        log.Success($"主站 TCP 可达：{host}:{tcpPort}（未收到发现应答，使用直连）");
        return new MasterBeacon
        {
            Host = host,
            Port = tcpPort,
            Name = $"{host}:{tcpPort}",
            LastSeen = DateTime.Now
        };
    }

    /// <summary>持续扫描直到发现主站；1 个自动选择，多个倒计时 20 秒人工选择。</summary>
    private static async Task<MasterBeacon?> ScanAndPickAsync(LogService log)
    {
        var known = new Dictionary<string, MasterBeacon>(StringComparer.OrdinalIgnoreCase);
        await using var discovery = new SlaveDiscoveryService();

        discovery.MastersChanged += masters =>
        {
            lock (known)
            {
                foreach (var master in masters)
                {
                    known[$"{master.Host}:{master.Port}"] = master;
                }
            }
        };

        discovery.Start(DefaultDiscoveryPort, (int)ScanInterval.TotalSeconds);

        while (true)
        {
            Write($"正在扫描局域网主站（UDP {DefaultDiscoveryPort}，每 {ScanInterval.TotalSeconds:0} 秒一轮）…");
            await Task.Delay(ScanInterval + TimeSpan.FromSeconds(1)).ConfigureAwait(false);

            List<MasterBeacon> snapshot;
            lock (known)
            {
                snapshot = known.Values.ToList();
            }

            // UDP 发现可能因多网卡产生同一主站的多条记录；先显示扫描结果，再优先选择 TCP/QUIC 可达的地址。
            var ranked = await RankMastersAsync(snapshot).ConfigureAwait(false);
            WriteDiscoverySummary(ranked);

            var connectable = ranked.Where(c => c.CanConnect).Select(c => c.Beacon).ToList();
            if (connectable.Count == 0)
            {
                continue;
            }

            if (connectable.Count == 1)
            {
                var only = connectable[0];
                log.Success($"扫描到 1 个可用主站：{only.Name}（{only.Host}:{only.Port}），自动连接。");
                return only;
            }

            var picked = await PickWithCountdownAsync(connectable).ConfigureAwait(false);
            if (picked is not null)
            {
                log.Success($"已选择主站：{picked.Name}（{picked.Host}:{picked.Port}）。");
                return picked;
            }
        }
    }

    /// <summary>多主站选择：20 秒倒计时内输入序号选择；超时自动选择第 1 个。</summary>
    private static async Task<MasterBeacon?> PickWithCountdownAsync(IReadOnlyList<MasterBeacon> masters)
    {
        Console.WriteLine();
        Console.WriteLine($"发现 {masters.Count} 个主站，请在 {ManualChoiceSeconds} 秒内输入序号选择（超时自动连接第 1 个）：");

        // 标准输入被重定向（管道/计划任务启动）时 Console.KeyAvailable 会抛异常，直接自动选择第 1 个。
        if (Console.IsInputRedirected)
        {
            Write("标准输入被重定向，无法人工选择，自动连接第 1 个主站。");
            return masters[0];
        }

        for (var i = 0; i < masters.Count; i++)
        {
            var master = masters[i];
            Console.WriteLine($"  [{i + 1}] {master.Name,-20} {master.Host}:{master.Port}");
        }

        for (var left = ManualChoiceSeconds; left > 0; left--)
        {
            Console.Write($"\r{left,2} 秒后自动选择 [1]…    ");
            var secondStart = DateTime.UtcNow;
            while ((DateTime.UtcNow - secondStart).TotalSeconds < 1)
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (char.IsDigit(key.KeyChar))
                    {
                        var index = key.KeyChar - '1';
                        if (index >= 0 && index < masters.Count)
                        {
                            Console.WriteLine();
                            return masters[index];
                        }
                    }
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        Console.WriteLine();
        Write("超时未选择，自动连接第 1 个主站。");
        return masters[0];
    }

    /// <summary>TCP 探测主站端口是否可达（2 秒超时）。</summary>
    private static async Task<bool> ProbeTcpAsync(string host, int port)
    {
        using var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>保存最近一次成功连接的主站，供升级重启后的 --resume-upgrade 流程使用。</summary>
    private static void SaveUpgradeResume(MasterBeacon beacon, string targetDirectory)
    {
        try
        {
            var state = new UpgradeResumeState
            {
                MasterId = beacon.MasterId,
                Name = beacon.Name,
                Host = beacon.Host,
                Port = beacon.Port,
                MachineName = beacon.MachineName,
                SlaveCount = beacon.SlaveCount,
                QuicPort = beacon.QuicPort,
                QuicThumbprint = beacon.QuicThumbprint,
                Hosts = beacon.Hosts?.ToList() ?? [],
                TargetDirectory = targetDirectory ?? string.Empty,
                SavedAtUtc = DateTime.UtcNow
            };

            var path = Path.Combine(AppContext.BaseDirectory, ResumeFileName);
            File.WriteAllText(path, JsonSerializer.Serialize(state));
        }
        catch
        {
            // 恢复信息只是增强体验，保存失败不影响正常连接。
        }
    }

    /// <summary>读取并删除升级恢复信息；超过 10 分钟视为过期。</summary>
    private static MasterBeacon? TryLoadUpgradeResume(out string targetDirectory)
    {
        targetDirectory = string.Empty;
        var path = Path.Combine(AppContext.BaseDirectory, ResumeFileName);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<UpgradeResumeState>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (state is null || string.IsNullOrWhiteSpace(state.Host) || state.Port is <= 0 or > 65535 ||
                DateTime.UtcNow - state.SavedAtUtc > TimeSpan.FromMinutes(10))
            {
                return null;
            }

            targetDirectory = state.TargetDirectory ?? string.Empty;
            return new MasterBeacon
            {
                MasterId = state.MasterId,
                Name = state.Name,
                Host = state.Host,
                Port = state.Port,
                MachineName = state.MachineName,
                SlaveCount = state.SlaveCount,
                QuicPort = state.QuicPort,
                QuicThumbprint = state.QuicThumbprint,
                Hosts = state.Hosts ?? [],
                LastSeen = DateTime.Now
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 删除失败时下次恢复会因过期自动忽略。
            }
        }
    }

    private sealed record MasterCandidate(MasterBeacon Beacon, bool TcpReachable, bool QuicAvailable, bool CanConnect);

    /// <summary>
    /// 一条发现记录展开成多个候选地址：UDP 应答源地址作为兜底，
    /// 主站下发的内网地址优先，用于绕开虚拟网卡/NAT 改写的源地址。
    /// </summary>
    private static IEnumerable<MasterBeacon> ExpandBeaconHosts(MasterBeacon beacon)
    {
        var hosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(beacon.Host))
        {
            hosts.Add(beacon.Host);
        }

        if (beacon.Hosts is not null)
        {
            hosts.AddRange(beacon.Hosts);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
        {
            if (string.IsNullOrWhiteSpace(host) || !seen.Add(host.Trim()))
            {
                continue;
            }

            yield return new MasterBeacon
            {
                MasterId = beacon.MasterId,
                Name = beacon.Name,
                Host = host.Trim(),
                Port = beacon.Port,
                MachineName = beacon.MachineName,
                SlaveCount = beacon.SlaveCount,
                QuicPort = beacon.QuicPort,
                QuicThumbprint = beacon.QuicThumbprint,
                Hosts = beacon.Hosts?.ToList() ?? [],
                LastSeen = beacon.LastSeen
            };
        }
    }

    /// <summary>
    /// 按可连接性整理扫描结果：保留全部发现记录，但把 TCP 可达（或主站提供 QUIC 且本机支持）的地址排在前面，
    /// 并按同一 MasterId 合并多网卡产生的重复记录。这样既能显示“扫到了什么”，也不会误选不可达地址。
    /// </summary>
    private static async Task<List<MasterCandidate>> RankMastersAsync(IEnumerable<MasterBeacon> candidates)
    {
        var all = candidates
            .Where(b => b is not null && b.Port is > 0 and <= 65535)
            .SelectMany(ExpandBeaconHosts)
            .Where(b => !string.IsNullOrWhiteSpace(b.Host))
            .ToList();
        if (all.Count == 0)
        {
            return [];
        }

        var probed = await Task.WhenAll(all.Select(async beacon =>
            (Beacon: beacon,
             TcpReachable: await ProbeTcpAsync(beacon.Host, beacon.Port).ConfigureAwait(false)))).ConfigureAwait(false);

        var ranked = probed
            .Select(p =>
            {
                var quic = p.Beacon.QuicPort > 0 && QuicTransport.IsSupported;
                return new MasterCandidate(p.Beacon, p.TcpReachable, quic, p.TcpReachable || quic);
            })
            .OrderByDescending(c => c.CanConnect ? 1 : 0)
            .ThenByDescending(c => c.TcpReachable ? 1 : 0)
            .ThenByDescending(c => c.QuicAvailable ? 1 : 0)
            .ThenByDescending(c => c.Beacon.LastSeen)
            .ToList();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MasterCandidate>();
        foreach (var item in ranked)
        {
            // 同一主站可能经多个网卡返回多条 beacon；MasterId 为空时退化为端点去重。
            var key = string.IsNullOrWhiteSpace(item.Beacon.MasterId)
                ? item.Beacon.EndpointText
                : item.Beacon.MasterId;
            if (seen.Add(key))
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>打印扫描结果摘要；同一批地址只打印一次，避免每轮扫描刷屏。</summary>
    private static void WriteDiscoverySummary(IReadOnlyList<MasterCandidate> ranked)
    {
        if (ranked.Count == 0)
        {
            return;
        }

        var connectable = ranked.Count(c => c.CanConnect);
        var details = string.Join("、", ranked.Take(5).Select(c =>
            $"{c.Beacon.Name}({c.Beacon.Host}:{c.Beacon.Port}{(c.CanConnect ? string.Empty : "，TCP 不可达")})"));
        var more = ranked.Count > 5 ? " …" : string.Empty;
        var tip = connectable == 0
            ? "；这些地址均无法建立连接，请检查主站 TCP 端口、防火墙或虚拟网卡/NAT 地址"
            : string.Empty;

        var summary = $"扫描到 {ranked.Count} 个主站：{details}{more}；其中 {connectable} 个可连接{tip}。";
        if (string.Equals(summary, _lastDiscoverySummary, StringComparison.Ordinal))
        {
            return;
        }

        _lastDiscoverySummary = summary;
        Write(summary);
    }

    /// <summary>创建从站代理并连接主站；成功返回 true，失败打印原因返回 false。</summary>
    private static async Task<bool> TryConnectAsync(MasterBeacon beacon, string clientName, string targetDirectory,
        LogService log)
    {
        _disconnectSignal = CreateSignal();

        var agent = new SlaveAgent(log)
        {
            TargetDirectory = targetDirectory,
            ClientType = "console",
            AccessKey = _accessKey,
            UpgradeRestartArguments = [ResumeArgument]
        };
        _activeAgent = agent;
        agent.StageChanged += (stage, percent, detail) =>
            Write($"[阶段] {stage} {percent,3:0}% {detail}");
        agent.JobCompleted += (success, message) =>
            Write(success ? $"分发完成：{message}" : $"分发失败：{message}");
        agent.TargetDirectoryChanged += path =>
            Write($"主站已将接收目录设置为：{path}");
        agent.SlaveNameChanged += name =>
            Write($"主站已为本机指定名称：{name}");
        agent.UpgradeReady += newExe =>
        {
            Write($"升级完成，即将退出旧进程以切换到新版本：{newExe}");
            Write("新版本进程已启动，将自动重连主站。");

            // 留出结果报文与日志输出时间，再退出旧进程。
            _ = Task.Run(async () =>
            {
                await Task.Delay(600).ConfigureAwait(false);
                Environment.Exit(0);
            });
        };

        // 必须在连接建立前订阅断开事件：ConnectAsync 返回前接收循环就可能断开/被踢，
        // 否则断开信号丢失导致 WaitDisconnectedAsync 永久挂起。
        // 局部捕获本次连接的信号实例：连接失败的 agent 迟到的 Disconnected 事件
        // 只作用于本次信号，不会污染下一次连接。
        var signal = _disconnectSignal;
        void OnDisconnected(string reason) => signal.TrySetResult(reason);
        agent.Disconnected += OnDisconnected;

        try
        {
            await agent.ConnectAsync(beacon, clientName, targetDirectory).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            agent.Disconnected -= OnDisconnected;
            if (ReferenceEquals(_activeAgent, agent))
            {
                _activeAgent = null;
            }

            await agent.DisposeAsync().ConfigureAwait(false);
            log.Error($"连接 {beacon.Host}:{beacon.Port} 失败：{ex.Message}");
            return false;
        }

        Write($"已连接主站：{agent.MasterName}（{agent.MasterHost}:{agent.MasterPort}），等待分发…");
        Write(string.IsNullOrWhiteSpace(agent.SlaveName)
            ? "本机名称：尚未被主站命名（可在主站侧指定）"
            : $"本机名称：{agent.SlaveName}（由主站指定）");
        SaveUpgradeResume(beacon, targetDirectory);

        // 未指定接收目录时，先给主站下发默认目录留出时间；主站也没有默认目录则回退到本地 tmp 临时目录。
        if (string.IsNullOrWhiteSpace(agent.TargetDirectory))
        {
            for (var i = 0; i < 15 && string.IsNullOrWhiteSpace(agent.TargetDirectory); i++)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(agent.TargetDirectory))
            {
                var fallback = Path.Combine(AppContext.BaseDirectory, "tmp");
                Directory.CreateDirectory(fallback);
                agent.TargetDirectory = fallback;
                await agent.SendNoticeAsync().ConfigureAwait(false);
                Write($"主站未指定默认接收目录，已使用临时目录作为接收目录：{fallback}");
            }
        }

        return true;
    }
}
