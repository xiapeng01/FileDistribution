using System.Net;
using System.Net.Sockets;
using FileDistribution.Common;
using FileDistribution.Core;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Discovery;
using FileDistribution.Core.Slave;
using FileDistribution.Services;

namespace FileDistribution.SlaveConsole;

/// <summary>
/// 从站控制台版：完整从站功能，但不持久化参数。
/// 不带参数：交互模式——输入接收目录与主站 IP；为空或不可达则自动扫描；
/// 仅一个主站自动连接，多个主站倒计时 20 秒人工选择（超时连第一个）；断开后定时自动重连并打印提示。
/// --auto：静默模式——跳过全部人工输入，自动连接扫描到的第一个主站；
/// 接收目录以主站下发的为准，主站未下发时回退程序目录下的 tmp；被主站移出后自动重新扫描（适合计划任务/服务运行）。
/// </summary>
internal static class Program
{
    private const int DefaultTcpPort = 5177;
    private const int DefaultDiscoveryPort = 5178;
    private const int ManualChoiceSeconds = 20;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReScanDelayAfterKick = TimeSpan.FromSeconds(60);

    private static readonly object ConsoleLock = new();
    private static TaskCompletionSource<string> _disconnectSignal = CreateSignal();
    private static SlaveAgent? _activeAgent;
    private static bool _autoStart;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        _autoStart = args.Any(arg => arg.Equals("--auto", StringComparison.OrdinalIgnoreCase));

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
        while (true)
        {
            MasterBeacon beacon;
            if (lastBeacon is not null)
            {
                // 断线后进入重连流程：只尝试刚才的主站。
                Write($"连接已断开，{ReconnectDelay.TotalSeconds:0} 秒后自动重连 {lastBeacon.Host}:{lastBeacon.Port}…");
                await Task.Delay(ReconnectDelay).ConfigureAwait(false);

                while (true)
                {
                    Write($"正在重连 {lastBeacon.Host}:{lastBeacon.Port}…");
                    if (await TryConnectAsync(lastBeacon, clientName, targetDirectory, log).ConfigureAwait(false))
                    {
                        break;
                    }

                    Write($"重连失败，{ReconnectDelay.TotalSeconds:0} 秒后再次尝试…");
                    await Task.Delay(ReconnectDelay).ConfigureAwait(false);
                }

                beacon = lastBeacon;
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
        Console.WriteLine("用法：FileDistribution.SlaveConsole [--auto]");
        Console.WriteLine("  --auto  静默启动：跳过全部人工输入，自动连接扫描到的第一个主站；");
        Console.WriteLine("          接收目录以主站下发的为准，主站未下发时使用程序目录下的 tmp。");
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

            MasterBeacon? first;
            lock (known)
            {
                first = known.Values.OrderByDescending(m => m.LastSeen).FirstOrDefault();
            }

            if (first is null)
            {
                continue;
            }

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
                snapshot = known.Values
                    .OrderByDescending(m => m.LastSeen)
                    .ToList();
            }

            if (snapshot.Count == 0)
            {
                continue;
            }

            if (snapshot.Count == 1)
            {
                var only = snapshot[0];
                log.Success($"扫描到 1 个主站：{only.Name}（{only.Host}:{only.Port}），自动连接。");
                return only;
            }

            var picked = await PickWithCountdownAsync(snapshot).ConfigureAwait(false);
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

    /// <summary>创建从站代理并连接主站；成功返回 true，失败打印原因返回 false。</summary>
    private static async Task<bool> TryConnectAsync(MasterBeacon beacon, string clientName, string targetDirectory,
        LogService log)
    {
        _disconnectSignal = CreateSignal();

        var agent = new SlaveAgent(log) { TargetDirectory = targetDirectory, ClientType = "console" };
        _activeAgent = agent;
        agent.StageChanged += (stage, percent, detail) =>
            Write($"[阶段] {stage} {percent,3:0}% {detail}");
        agent.JobCompleted += (success, message) =>
            Write(success ? $"分发完成：{message}" : $"分发失败：{message}");
        agent.TargetDirectoryChanged += path =>
            Write($"主站已将接收目录设置为：{path}");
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
