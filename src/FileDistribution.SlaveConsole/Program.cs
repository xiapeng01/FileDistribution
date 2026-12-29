using System.Diagnostics;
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
/// 启动过程没有任何人工交互，完全兼容以系统服务方式运行：
/// 不带参数：后台扫描局域网主站，连接第一个扫描到的主站；接收目录由主站指定，
/// 主站未指定时回退到程序目录下的 tmp。此行为保持不变。
/// 带参启动使用具名参数：dir=&lt;目录&gt;、host=&lt;地址&gt;、port=&lt;端口&gt;、reg（注册计划任务）。
/// 参数名支持 --、-、/ 三种前导符（也可不带），值可用空格或 = 分隔；-- 之后的内容按位置参数处理。
/// 指定的主机或端口连不上时，回退到扫描并连接第一个扫描到的主站。
/// 其它参数：access-key &lt;密钥&gt;、upload &lt;路径&gt;、admin（UAC 提权）、listen-port &lt;端口&gt;（监听主站主动连接）、resume-upgrade（升级重启内部参数）。
/// 拖到 exe 上启动的文件/文件夹会被识别出来，连上主站后自动上传。
/// </summary>
internal static class Program
{
    private const int DefaultTcpPort = 5177;
    private const int DefaultDiscoveryPort = 5178;

    /// <summary>参数前导符：-- 为长选项，- 为短选项，/ 为 Windows 风格选项；不带前导符也兼容。</summary>
    private const string LongOptionPrefix = "--";
    private const string ShortOptionPrefix = "-";
    private const string SlashOptionPrefix = "/";

    private const string ResumeArgument = "resume-upgrade";
    private const string AdminArgument = "admin";
    private const string AutoArgument = "auto";

    /// <summary>显式指定要上传到主站的文件/文件夹（可重复使用）。</summary>
    private const string UploadArgument = "upload";

    /// <summary>具名参数：dir &lt;目录&gt;、host &lt;地址&gt;、port &lt;端口&gt;、reg。</summary>
    private const string DirArgument = "dir";
    private const string HostArgument = "host";
    private const string PortArgument = "port";
    private const string ListenPortArgument = "listen-port";
    private const string RegArgument = "reg";

    /// <summary>控制台从站开机自启动计划任务名（与 GUI 的任务名区分）。</summary>
    private const string ScheduledTaskName = "FileDistribution SlaveConsole AutoStart";

    private const string ResumeFileName = "upgrade-resume.json";

    /// <summary>连续重连失败多少次后放弃当前主站，转入扫描流程。</summary>
    private const int MaxReconnectFallbackFailures = 3;

    /// <summary>访问密钥参数名：access-key &lt;密钥&gt;。</summary>
    private const string AccessKeyArgument = "access-key";

    private const string HelpArgument = "help";
    private const string HelpShortArgument = "h";
    private const string HelpQuestionArgument = "?";

    /// <summary>已知参数名（不带前导符）：判断下一个令牌是参数还是值时使用。</summary>
    private static readonly HashSet<string> OptionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        DirArgument, HostArgument, PortArgument, ListenPortArgument, RegArgument,
        UploadArgument, AccessKeyArgument, AdminArgument, AutoArgument, ResumeArgument,
        HelpArgument, HelpShortArgument, HelpQuestionArgument
    };
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReScanDelayAfterKick = TimeSpan.FromSeconds(60);

    private static readonly object ConsoleLock = new();
    private static readonly object SessionLock = new();
    private static TaskCompletionSource<string> _disconnectSignal = CreateSignal();
    private static SlaveAgent? _activeAgent;
    private static LogService? _log;
    private static bool _incomingBusy;
    private static bool _incomingSession;
    private static CancellationTokenSource? _connectAttemptCts;
    private const string IncomingConnectedReason = "主站主动连接已建立";
    private static bool _resumeUpgrade;
    private static string? _lastDiscoverySummary;
    private static string _accessKey = string.Empty;

    /// <summary>启动参数里指定的主机已经连不上：之后一律走扫描流程，不再重试该地址。</summary>
    private static bool _masterFallback;

    /// <summary>
    /// 当前使用的接收目录。启动参数未指定时为空，连接后由主站下发；
    /// 主站下发或回退到本地 tmp 后都会更新到这里，重连时沿用。
    /// </summary>
    private static string _targetDirectory = string.Empty;

    /// <summary>启动参数解析结果。</summary>
    private sealed class StartupOptions
    {
        /// <summary>工作目录（接收目录）；为空表示由主站指定。</summary>
        public string WorkingDirectory { get; set; } = string.Empty;

        /// <summary>指定的主机地址；为空表示不指定，直接扫描主站。</summary>
        public string MasterHost { get; set; } = string.Empty;

        /// <summary>指定的主机端口；0 表示使用默认端口。</summary>
        public int MasterPort { get; set; }

        /// <summary>从站监听端口（供主站主动连接）；0 表示不启用。</summary>
        public int ListenPort { get; set; }

        /// <summary>拖到 exe 上启动而待上传的文件/文件夹。</summary>
        public List<string> UploadPaths { get; } = new();

        /// <summary>是否只注册计划任务而不启动从站。</summary>
        public bool RegisterScheduledTask { get; set; }
    }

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

    /// <summary>读取 access-key 参数；未提供时返回空字符串（不校验）。</summary>
    private static string ReadAccessKeyArgument(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!IsOption(args[i], AccessKeyArgument, out var inline))
            {
                continue;
            }

            if (inline is not null)
            {
                return inline;
            }

            if (i + 1 < args.Length && !IsOptionToken(args[i + 1]))
            {
                return args[i + 1];
            }

            Write($"参数 {OptionDisplay(AccessKeyArgument)} 缺少密钥值。");
            return string.Empty;
        }

        return string.Empty;
    }

    /// <summary>
    /// 解析具名启动参数：
    ///   dir &lt;路径&gt;    工作目录（接收目录），未指定时由主站下发；
    ///   host &lt;地址&gt;   主站 IP 或域名（可带 :端口）；
    ///   port &lt;端口&gt;   主站 TCP 端口，默认 5177；
    ///   reg              把自身注册为计划任务开机启动（管理员为 SYSTEM 方式）。
    /// 参数名接受 --、-、/ 三种前导符或不带前导符，值可用空格或 = 分隔；-- 之后按位置参数处理。
    /// 无参启动时全部留空，行为保持不变：后台扫描并连接第一个主站。
    /// 拖到 exe 上启动的文件/文件夹按位置参数识别为待上传项。
    /// </summary>
    private static StartupOptions ParseStartupOptions(string[] args)
    {
        var options = new StartupOptions();
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            // 通用的结束标记：之后的令牌一律作为位置参数（拖入的文件路径等）。
            if (IsEndOfOptions(arg))
            {
                for (var j = i + 1; j < args.Length; j++)
                {
                    if (!string.IsNullOrWhiteSpace(args[j]))
                    {
                        positional.Add(args[j].Trim());
                    }
                }

                break;
            }

            if (IsOption(arg, AccessKeyArgument, out var accessKeyValue))
            {
                // 值由 Main 单独读取，这里跳过同行/下一令牌，以免被当成位置参数。
                if (accessKeyValue is null && i + 1 < args.Length && !IsOptionToken(args[i + 1]))
                {
                    i++;
                }

                continue;
            }

            if (IsOption(arg, UploadArgument, out var uploadValue))
            {
                if (uploadValue is null && i + 1 < args.Length && !IsOptionToken(args[i + 1]))
                {
                    uploadValue = args[i + 1];
                    i++;
                }

                if (uploadValue is not null)
                {
                    AddUploadPath(options, uploadValue);
                }
                else
                {
                    Write($"参数 {OptionDisplay(UploadArgument)} 缺少路径。");
                }

                continue;
            }

            if (IsOption(arg, AutoArgument, out _))
            {
                Write($"参数 {OptionDisplay(AutoArgument)} 已废弃，当前启动方式默认即为无人值守模式。");
                continue;
            }

            if (IsOption(arg, ResumeArgument, out _) || IsOption(arg, AdminArgument, out _))
            {
                continue;
            }

            // 具名参数：dir / host / port / reg，前导符 --、-、/ 均可，也可不带。
            if (TryNamedValue(args, ref i, arg, DirArgument, out var dirValue))
            {
                options.WorkingDirectory = dirValue;
                continue;
            }

            if (TryNamedValue(args, ref i, arg, HostArgument, out var hostValue))
            {
                var (host, port) = SplitHostPort(hostValue.Trim().Trim('"'));
                options.MasterHost = host;
                if (port > 0)
                {
                    options.MasterPort = port;
                }

                continue;
            }

            if (TryNamedValue(args, ref i, arg, PortArgument, out var portValue))
            {
                if (int.TryParse(portValue.Trim(), out var parsedPort) && parsedPort is > 0 and <= 65535)
                {
                    options.MasterPort = parsedPort;
                }
                else
                {
                    Write($"参数 {PortArgument} 的值无效：{portValue}");
                }

                continue;
            }

            if (TryNamedValue(args, ref i, arg, ListenPortArgument, out var listenPortValue))
            {
                if (int.TryParse(listenPortValue.Trim(), out var parsedListenPort) &&
                    (parsedListenPort == 0 || parsedListenPort is >= 1024 and <= 65535))
                {
                    options.ListenPort = parsedListenPort;
                }
                else
                {
                    Write($"参数 {ListenPortArgument} 的值无效：{listenPortValue}（须为 0 或 1024 - 65535）");
                }

                continue;
            }

            if (IsOption(arg, RegArgument, out _))
            {
                options.RegisterScheduledTask = true;
                continue;
            }

            positional.Add(arg.Trim());
        }

        // 拖到 exe 上启动的文件/文件夹：作为待上传项，具名参数不再从位置推断。
        foreach (var arg in positional)
        {
            if (IsExistingPath(arg))
            {
                AddUploadPath(options, arg);
                continue;
            }

            Write($"无法识别的参数，已忽略：{arg}（启动参数请使用 dir / host / port，可带 --、-、/ 前导符）");
        }

        if (options.MasterPort > 0 && options.MasterHost.Length == 0)
        {
            Write($"只给了端口 {options.MasterPort} 而没有主机地址，已忽略端口，改为自动扫描主站。");
            options.MasterPort = 0;
        }

        return options;
    }

    /// <summary>
    /// 识别具名参数并取出值。支持 --name value、-name value、/name value、name value，
    /// 以及带 = 的同名写法。值来自下一令牌时推进 i，且不会把下一个参数误当值。
    /// </summary>
    private static bool TryNamedValue(string[] args, ref int i, string arg, string name, out string value)
    {
        value = string.Empty;
        if (!IsOption(arg, name, out var inline))
        {
            return false;
        }

        if (inline is not null)
        {
            value = inline;
            return true;
        }

        if (i + 1 < args.Length && !IsOptionToken(args[i + 1]))
        {
            value = args[i + 1];
            i++;
            return true;
        }

        Write($"参数 {OptionDisplay(name)} 缺少值。");
        return true;
    }

    /// <summary>
    /// 去掉一个（且仅一个）参数前导符 -- / - / /，再按 = 拆分参数名与同行值。
    /// 不带前导符的写法保持兼容；---name、//name 这类多前导符不会被误认成参数。
    /// </summary>
    private static bool TryGetOptionKey(string arg, out string key, out string? inlineValue)
    {
        key = string.Empty;
        inlineValue = null;
        if (string.IsNullOrWhiteSpace(arg))
        {
            return false;
        }

        var token = arg.Trim();
        if (token.StartsWith(LongOptionPrefix, StringComparison.Ordinal))
        {
            token = token[LongOptionPrefix.Length..];
        }
        else if (token.StartsWith(ShortOptionPrefix, StringComparison.Ordinal) ||
                 token.StartsWith(SlashOptionPrefix, StringComparison.Ordinal))
        {
            token = token[1..];
        }

        if (token.Length == 0)
        {
            return false;
        }

        var equals = token.IndexOf('=');
        key = equals >= 0 ? token[..equals] : token;
        if (equals >= 0)
        {
            inlineValue = token[(equals + 1)..];
        }

        return true;
    }

    /// <summary>判断令牌是否是指定的参数，并取出等号后的值（没有等号时为 null）。</summary>
    private static bool IsOption(string arg, string name, out string? inlineValue)
    {
        inlineValue = null;
        if (!TryGetOptionKey(arg, out var key, out var inline) ||
            !key.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        inlineValue = inline;
        return true;
    }

    /// <summary>令牌是否是已知参数或 -- 终止符（用于判断它后面的令牌是不是该参数的值）。</summary>
    private static bool IsOptionToken(string arg)
        => IsEndOfOptions(arg) ||
           (TryGetOptionKey(arg, out var key, out _) && OptionNames.Contains(key));

    /// <summary>-- 单独出现表示其后都是位置参数。</summary>
    private static bool IsEndOfOptions(string arg) => arg == LongOptionPrefix;

    private static bool HasOptionPrefix(string arg)
        => arg.StartsWith(LongOptionPrefix, StringComparison.Ordinal) ||
           arg.StartsWith(ShortOptionPrefix, StringComparison.Ordinal) ||
           arg.StartsWith(SlashOptionPrefix, StringComparison.Ordinal);

    /// <summary>帮助参数：help / ? 可带任意前导符（help 也可不带），h 必须带前导符。</summary>
    private static bool IsHelpArgument(string arg)
        => IsOption(arg, HelpArgument, out _) ||
           (HasOptionPrefix(arg) &&
            (IsOption(arg, HelpQuestionArgument, out _) || IsOption(arg, HelpShortArgument, out _)));

    /// <summary>提示文案里统一使用 -- 作为示例前导符。</summary>
    private static string OptionDisplay(string name) => $"{LongOptionPrefix}{name}";

    /// <summary>拆分主机与端口；主机部分不含端口时端口为 0。</summary>
    private static (string Host, int Port) SplitHostPort(string text)
    {
        var index = text.LastIndexOf(':');
        if (index > 0 && index < text.Length - 1 && IsPortNumber(text[(index + 1)..]))
        {
            return (text[..index], int.Parse(text[(index + 1)..]));
        }

        return (text, 0);
    }

    /// <summary>把待上传路径记入启动参数（转绝对路径；路径不存在时忽略）。</summary>
    private static void AddUploadPath(StartupOptions options, string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            if (File.Exists(full) || Directory.Exists(full))
            {
                options.UploadPaths.Add(full);
                return;
            }
        }
        catch
        {
            // 路径非法时忽略。
        }

        Write($"路径不存在，已忽略：{path}");
    }

    /// <summary>路径是否指向已存在的文件或文件夹。</summary>
    private static bool IsExistingPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) || Directory.Exists(full);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>是否是合法端口号。</summary>
    private static bool IsPortNumber(string text)
        => int.TryParse(text, out var port) && port is > 0 and <= 65535;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 帮助参数优先处理：不触发任何副作用（不提权、不注册、不连接主站）。
        if (args.Any(IsHelpArgument))
        {
            ShowHelp();
            return 0;
        }

        // 远程桌面：尽早启用 Per-Monitor DPI 感知，否则采集到的画面会被降采样。
        RdScreenCapture.EnsureDpiAwareness();

        _resumeUpgrade = args.Any(arg => IsOption(arg, ResumeArgument, out _));

        // access-key <密钥>：主站设置了访问密钥时必须提供，否则连接会被拒绝。
        _accessKey = ReadAccessKeyArgument(args);

        // 启动参数：工作目录 / 主机地址 / 主机端口，外加拖到 exe 上启动的待上传路径。
        var options = ParseStartupOptions(args);

        // admin：以管理员权限运行。脚本由本进程派生的 cmd.exe 执行，会继承本进程的访问令牌，
        // 因此从站提权后主站下发的脚本即拥有管理员权限。已是管理员时直接继续运行。
        if (args.Any(arg => IsOption(arg, AdminArgument, out _)) &&
            !IdentityHelper.IsAdministrator)
        {
            Write("正在请求管理员权限（请在 UAC 弹窗中允许）…");
            if (IdentityHelper.TryRelaunchElevated())
            {
                return 0;
            }

            Write("未能取得管理员权限，将以当前权限继续运行；主站下发的脚本也不会拥有管理员权限。");
        }

        // reg：只做开机自启动登记，随后退出；管理员权限注册为 SYSTEM 方式，否则注册为当前用户方式。
        // 放在 admin 提权之后：带 admin reg 时会在提权后的进程里注册 SYSTEM 任务。
        if (options.RegisterScheduledTask)
        {
            var ok = RegisterScheduledTask(args, out var message);
            Write(ok ? message : $"注册计划任务失败：{message}");
            return ok ? 0 : 1;
        }

        // 清理上次运行残留在 exe 目录 tmp 下的过期临时文件。
        TempPaths.CleanStale();

        var log = new LogService();
        _log = log;
        log.EntryAdded += entry =>
        {
            lock (ConsoleLock)
            {
                Console.WriteLine($"[{entry.TimeText}] [{entry.LevelText}] {entry.Message}");
            }
        };

        WriteBanner();
        WriteUsage();

        _targetDirectory = ResolveWorkingDirectory(options.WorkingDirectory);
        var clientName = Environment.MachineName;
        Console.WriteLine($"本机名称：{clientName}");
        Console.WriteLine();

        if (options.UploadPaths.Count > 0)
        {
            Write($"检测到拖入的 {options.UploadPaths.Count} 个项目，连接主站后将上传：");
            foreach (var path in options.UploadPaths)
            {
                Write($"  {path}");
            }
        }

        MasterBeacon? lastBeacon = null;
        if (_resumeUpgrade)
        {
            lastBeacon = TryLoadUpgradeResume(out var savedTargetDirectory);
            if (!string.IsNullOrWhiteSpace(savedTargetDirectory))
            {
                _targetDirectory = savedTargetDirectory;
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

        await using var listener = StartIncomingListener(options.ListenPort, log);

        var reconnectFailures = 0;
        while (true)
        {
            // 主站主动连入期间暂停自身的扫描/连接流程，避免同一从站抢占出双会话。
            if (_incomingSession)
            {
                var incomingReason = await WaitDisconnectedAsync().ConfigureAwait(false);
                Write($"主站主动连接已断开：{incomingReason}");
                await UploadDroppedOnceAsync(options).ConfigureAwait(false);
                await FinishIncomingSessionAsync().ConfigureAwait(false);
                lastBeacon = null;
                continue;
            }

            MasterBeacon? beacon = null;
            if (lastBeacon is not null)
            {
                // 断线后进入重连流程：优先只尝试刚才的主站，但使用恢复信息中的全部地址择优连接。
                Write($"连接已断开，{ReconnectDelay.TotalSeconds:0} 秒后重连原主站（恢复记录 {lastBeacon.Host}:{lastBeacon.Port}）…");
                await Task.Delay(ReconnectDelay).ConfigureAwait(false);

                while (true)
                {
                    if (_incomingSession)
                    {
                        beacon = null;
                        break;
                    }

                    var ranked = await RankMastersAsync(new[] { lastBeacon }).ConfigureAwait(false);
                    var target = ranked.FirstOrDefault(c => c.CanConnect)?.Beacon ?? lastBeacon;
                    Write($"正在重连 {target.Host}:{target.Port}…");
                    if (await TryConnectAsync(target, clientName, log).ConfigureAwait(false))
                    {
                        beacon = target;
                        reconnectFailures = 0;
                        break;
                    }

                    reconnectFailures++;
                    if (reconnectFailures >= MaxReconnectFallbackFailures)
                    {
                        Write($"连续 {MaxReconnectFallbackFailures} 次重连失败，转入自动扫描主站…");
                        _resumeUpgrade = false;

                        // 指定的主机连不上：之后一律走扫描流程，不再重试该地址。
                        if (options.MasterHost.Length > 0)
                        {
                            _masterFallback = true;
                        }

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
                var selected = await SelectMasterAsync(log, options).ConfigureAwait(false);
                if (selected is null || _incomingSession)
                {
                    continue;
                }

                if (!await TryConnectAsync(selected, clientName, log).ConfigureAwait(false))
                {
                    if (_incomingSession)
                    {
                        continue;
                    }

                    Write("连接失败，重新进入主站选择流程…");

                    // 指定的主机连不上：不再重试该地址，后续一律走扫描流程。
                    if (options.MasterHost.Length > 0)
                    {
                        _masterFallback = true;
                        Write($"指定的主机 {options.MasterHost} 无法连接，已切换为自动扫描主站。");
                    }

                    continue;
                }

                beacon = selected;
            }

            // 拖放入口：把文件/文件夹拖到 exe 上启动时，路径会作为参数传进来，
            // 连上主站后立即把它们传过去。
            await UploadDroppedOnceAsync(options).ConfigureAwait(false);

            var reason = await WaitDisconnectedAsync().ConfigureAwait(false);
            if (_incomingSession)
            {
                // 主站主动连入打断了本次等待，由循环顶部继续等待主动会话结束。
                continue;
            }

            Write($"连接已断开：{reason}");

            if (_activeAgent is { WasKicked: true })
            {
                // 无人值守：被主站剔除后稍后自动重新扫描主站，不等待人工确认。
                Write($"已被主站移出分发列表，{ReScanDelayAfterKick.TotalSeconds:0} 秒后重新扫描主站…");
                await Task.Delay(ReScanDelayAfterKick).ConfigureAwait(false);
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

    /// <summary>用法提示：无参即服务化运行，带参使用具名参数。</summary>
    private static void WriteUsage()
    {
        Console.WriteLine("用法：FileDistribution.SlaveConsole [具名参数] [选项] [文件或文件夹…]");
        Console.WriteLine("  dir <路径>    接收目录；未指定时由主站下发，主站也未指定则用程序目录下的 tmp。");
        Console.WriteLine("  host <地址>   主站 IP 或域名（可带 :端口）；连不上时自动改为扫描并连接第一个主站。");
        Console.WriteLine("  port <端口>   主站 TCP 端口，默认 5177。");
        Console.WriteLine("  listen-port <端口>  从站监听端口（0 禁用，默认 0）；启用后主站可按此端口主动连接本机。");
        Console.WriteLine("  reg           把自身注册为计划任务开机启动后立即退出；管理员权限注册为 SYSTEM 方式，");
        Console.WriteLine("                否则注册为当前用户方式。注册时会带上本次的 dir/host/port 参数。");
        Console.WriteLine("  upload <路径>    指定要上传到主站的文件/文件夹（可重复使用）。");
        Console.WriteLine("  access-key <密钥>  主站设置了访问密钥时必须提供。");
        Console.WriteLine("  admin 以管理员权限启动（弹出 UAC）；主站下发的脚本随之以管理员权限执行。");
        Console.WriteLine("  文件…  把文件或文件夹拖到本 exe 上启动即可，连接主站后自动上传。");
        Console.WriteLine("  说明：参数名可带 --、-、/ 前导符（如 --dir、-dir、/dir），也可不带；值可用空格或 = 分隔；");
        Console.WriteLine("        无参启动时全程无人交互，后台扫描并连接第一个主站，可直接作为系统服务运行。");
        Console.WriteLine($"        更多说明与示例：{OptionDisplay(HelpArgument)}（也支持 -h、/?）。");
        Console.WriteLine();
    }

    /// <summary>输出完整帮助：支持的参数、说明、示例。</summary>
    private static void ShowHelp()
    {
        WriteBanner();
        Console.WriteLine("目录分发工具 - 从站控制台：无人值守接收主站分发的文件与脚本。");
        Console.WriteLine();
        Console.WriteLine("用法：");
        Console.WriteLine("  FileDistribution.SlaveConsole [具名参数] [选项] [文件或文件夹…]");
        Console.WriteLine();
        Console.WriteLine("无参启动（推荐用于服务化部署）：");
        Console.WriteLine("  后台扫描局域网主站，连接第一个可连接的主站；接收目录以主站下发的为准，");
        Console.WriteLine("  主站未下发时使用程序目录下的 tmp。全程无人交互，无需任何输入。");
        Console.WriteLine();
        Console.WriteLine("具名参数（前导符 --、-、/ 均可，也可不带；值可用空格或 = 分隔；-- 之后按位置参数处理）：");
        Console.WriteLine("  dir <路径>       工作目录（接收目录）；不存在会自动创建。");
        Console.WriteLine("                   未指定或无效时改由主站下发目录，主站也未指定则用程序目录 tmp。");
        Console.WriteLine("  host <地址>      主站 IP 或域名，可写成 IP:端口；默认端口 5177。");
        Console.WriteLine("                   连不上时自动回退为扫描并连接第一个可连接主站。");
        Console.WriteLine("  port <端口>      主站 TCP 端口（1-65535），需与 host 一起使用。");
        Console.WriteLine("  listen-port <端口>  从站监听端口（0 表示禁用，或 1024-65535，默认 0）。启用后主站可主动");
        Console.WriteLine("                   连接本机，连上后自动暂停主动扫描；断开后恢复扫描。需放行入站 TCP。");
        Console.WriteLine("  reg              把自身注册为计划任务开机启动后立即退出，不启动从站。");
        Console.WriteLine("                   管理员权限：SYSTEM 账户、系统启动时运行（无需登录）；");
        Console.WriteLine("                   普通权限：当前用户、登录时运行。");
        Console.WriteLine("                   任务命令会带上本次的 dir/host/port 与 access-key，");
        Console.WriteLine("                   但不带 reg 本身，避免开机时再次注册。");
        Console.WriteLine();
        Console.WriteLine("其它选项：");
        Console.WriteLine("  upload <路径>      显式指定待上传的文件/文件夹，可重复使用（前导符同样支持 -、/）。");
        Console.WriteLine("  access-key <密钥>  主站设置了访问密钥时必须提供。");
        Console.WriteLine("  admin              请求 UAC 提权后以管理员身份运行；与 reg 组合可注册 SYSTEM 任务。");
        Console.WriteLine("  auto               已废弃（保留兼容）：现在默认即为无人值守模式。");
        Console.WriteLine("  resume-upgrade     升级重启内部参数，由升级程序自动传入，一般无需手动指定。");
        Console.WriteLine("  --help /help -help help -h /h -? /?  显示本帮助并退出（大小写不敏感）。");
        Console.WriteLine();
        Console.WriteLine("位置参数（没有参数名的项）：");
        Console.WriteLine("  已存在的文件或文件夹视为待上传项，连接主站后自动上传；");
        Console.WriteLine("  把文件拖到本 exe 上启动即走此方式。");
        Console.WriteLine();
        Console.WriteLine("示例：");
        Console.WriteLine("  1) 无参启动，后台扫描并连接第一个主站：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe");
        Console.WriteLine("  2) 指定工作目录 + 主站地址 + 端口：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe dir D:\\work host 192.168.1.10 port 5177");
        Console.WriteLine("  3) 等价写法（-- 前导符 + = 分隔，或 - / / 前导符 + 空格）：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe --dir=D:\\work --host=192.168.1.10 --port=5177");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe -dir D:\\work /host 192.168.1.10 -port 5177");
        Console.WriteLine("  4) 只指定主机，目录由主站下发：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe /host master.local");
        Console.WriteLine("  5) 注册为开机自启动（管理员权限时为 SYSTEM 方式）：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe -admin reg dir D:\\work host 192.168.1.10");
        Console.WriteLine("  6) 启动并上传拖入的文件：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe D:\\a.txt D:\\report.pdf");
        Console.WriteLine("  7) 主站启用了访问密钥：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe /access-key mysecret dir D:\\work");
        Console.WriteLine("  8) 启用从站监听端口，允许主站主动连接：");
        Console.WriteLine("     FileDistribution.SlaveConsole.exe --listen-port=5180 dir D:\\work");
        Console.WriteLine();
        Console.WriteLine("更多说明见 README.md。");
        Console.WriteLine();
    }

    /// <summary>
    /// 把自身注册为计划任务开机启动。
    /// 管理员权限：SYSTEM 账户、系统启动时运行（无需登录，等价于系统服务方式）；
    /// 普通权限：当前用户、登录时运行（LIMITED，不请求提升）。
    /// 任务命令保留本次的 dir/host/port 参数（去掉 reg 本身，避免任务启动时再次注册）。
    /// </summary>
    private static bool RegisterScheduledTask(string[] args, out string message)
    {
        message = string.Empty;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            message = "无法获取当前程序路径。";
            return false;
        }

        var system = IdentityHelper.IsAdministrator;
        var schtasksArguments = BuildScheduledTaskArguments(exePath, args, system);
        return RunSchtasks(schtasksArguments, out message);
    }

    /// <summary>构造 schtasks /Create 的命令行；单独抽出便于验证。</summary>
    private static string BuildScheduledTaskArguments(string exePath, string[] args, bool system)
    {
        // 去掉 reg 参数本身；admin 保留无副作用（SYSTEM/普通用户任务都不需要 UAC），但去掉更清晰。
        var passthrough = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (IsOption(arg, RegArgument, out _) || IsOption(arg, AdminArgument, out _))
            {
                continue;
            }

            if (IsOption(arg, AccessKeyArgument, out var inline))
            {
                // 访问密钥的值要原样带上，否则任务连不上有密钥的主站。
                passthrough.Add(arg);
                if (inline is null && i + 1 < args.Length && !IsOptionToken(args[i + 1]))
                {
                    passthrough.Add(args[i + 1]);
                    i++;
                }

                continue;
            }

            passthrough.Add(arg);
        }

        // 与 AutoStartHelper 一致：/TR 的值用引号包住，其中的 exe 路径用 \" 转义。
        // 进程参数被 Windows 解析后，schtasks 收到的 /TR 值为 "<exe>" <args>。
        var inner = $"\\\"{exePath}\\\"";
        if (passthrough.Count > 0)
        {
            inner += " " + string.Join(" ", passthrough.Select(QuoteTaskArgument));
        }

        var tr = $"/TR \"{inner}\"";
        var schedule = system
            ? "/SC ONSTART /RU SYSTEM /RL HIGHEST"
            : "/SC ONLOGON /RL LIMITED /IT";
        return $"/Create /TN \"{ScheduledTaskName}\" {tr} {schedule} /F";
    }

    /// <summary>计划任务 /TR 里的参数：含空格时用引号包住。</summary>
    private static string QuoteTaskArgument(string arg)
        => arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg;

    private static bool RunSchtasks(string arguments, out string error)
    {
        error = string.Empty;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe")
            {
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
            {
                error = "无法启动 schtasks.exe。";
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            var errors = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode == 0)
            {
                return true;
            }

            error = string.IsNullOrWhiteSpace(errors) ? output.Trim() : errors.Trim();
            if (string.IsNullOrWhiteSpace(error))
            {
                error = $"schtasks.exe 退出码 {process.ExitCode}。";
            }

            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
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
    /// 解析启动参数里指定的工作目录：
    /// 未指定返回空字符串（连接后以主站下发的目录为准）；
    /// 指定但无效或无法创建时同样回退为空，由主站决定接收目录。
    /// </summary>
    private static string ResolveWorkingDirectory(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return string.Empty;
        }

        try
        {
            var invalid = DirectoryInstaller.ValidateTargetDirectory(workingDirectory);
            if (invalid is not null)
            {
                Write($"接收目录无效（{invalid}），连接后将采用主站下发的接收目录。");
                return string.Empty;
            }

            var full = PathHelper.NormalizeDirectory(workingDirectory);
            Directory.CreateDirectory(full);
            Write($"接收目录：{full}");
            return full;
        }
        catch (Exception ex)
        {
            Write($"无法使用该接收目录（{ex.Message}），连接后将采用主站下发的接收目录。");
            return string.Empty;
        }
    }

    /// <summary>
    /// 主站选择流程（全程无人交互）：
    /// 启动参数指定了主机就优先连它，指定的主机/端口连不上时回退到扫描流程；
    /// 未指定主机时直接扫描并连接第一个扫描到的主站。
    /// </summary>
    private static async Task<MasterBeacon?> SelectMasterAsync(LogService log, StartupOptions options)
    {
        if (!_masterFallback && options.MasterHost.Length > 0)
        {
            var beacon = await ResolveMasterHostAsync(options.MasterHost, options.MasterPort, log).ConfigureAwait(false);
            if (beacon is not null)
            {
                return beacon;
            }

            _masterFallback = true;
            Write("指定的主机或端口无法连接，转入自动扫描主站…");
        }

        return await AutoPickFirstMasterAsync(log).ConfigureAwait(false);
    }

    /// <summary>
    /// 解析并探测启动参数指定的主机地址：支持 IP 与域名，可带端口。
    /// TCP 可达则优先用 UDP 发现应答补全主站信息；不可达返回 null（由调用方转入扫描）。
    /// </summary>
    private static async Task<MasterBeacon?> ResolveMasterHostAsync(string host, int port, LogService log)
    {
        var (hostName, hostPort) = SplitHostPort(host);
        var tcpPort = port > 0 ? port : hostPort > 0 ? hostPort : DefaultTcpPort;

        Write($"正在探测指定的主站 {hostName}:{tcpPort}…");
        if (!await ProbeTcpAsync(hostName, tcpPort).ConfigureAwait(false))
        {
            Write($"{hostName}:{tcpPort} 不可达。");
            return null;
        }

        // 域名先解析成 IPv4，再向发现端口要主站信息（拿到名字与真实端口）。
        IPAddress? address = null;
        if (IPAddress.TryParse(hostName, out var parsed))
        {
            address = parsed;
        }
        else
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(hostName).ConfigureAwait(false);
                address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch
            {
                address = null;
            }
        }

        if (address is not null)
        {
            await using var discovery = new SlaveDiscoveryService();
            var beacon = await discovery.ProbeDirectAsync(
                new IPEndPoint(address, DefaultDiscoveryPort), DefaultDiscoveryPort, TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);

            if (beacon is not null)
            {
                log.Success($"主站可达：{beacon.Name}（{beacon.Host}:{beacon.Port}）");

                // 用户显式指定了端口时以用户为准，否则沿用主站应答的端口。
                if (port > 0)
                {
                    beacon.Port = port;
                }

                return beacon;
            }
        }

        // UDP 发现无应答但 TCP 可达时，直接用指定地址连接。
        log.Success($"主站 TCP 可达：{hostName}:{tcpPort}（未收到发现应答，使用直连）");
        return new MasterBeacon
        {
            Host = hostName,
            Port = tcpPort,
            Name = $"{hostName}:{tcpPort}",
            LastSeen = DateTime.Now
        };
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

    /// <summary>按参数启动从站监听端口（0 表示禁用），供主站主动连入。</summary>
    private static SlaveListener? StartIncomingListener(int listenPort, LogService log)
    {
        if (listenPort <= 0)
        {
            return null;
        }

        var listener = new SlaveListener(log);
        listener.ClientAccepted += HandleIncomingMasterAsync;
        try
        {
            listener.Start(listenPort);
            Write($"从站监听已启用：TCP {listenPort}，等待主站主动连接…");
            return listener;
        }
        catch (Exception ex)
        {
            listener.ClientAccepted -= HandleIncomingMasterAsync;
            log.Error($"从站监听端口 {listenPort} 启用失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 处理主站主动发起的入站连接：与扫描/手动连接共用同一个 SlaveAgent 事件与消息循环，
    /// 保证主动连接上的从站与被动连接上的从站功能完全一致。
    /// </summary>
    private static async Task HandleIncomingMasterAsync(TcpClient client)
    {
        TaskCompletionSource<string> signal;
        var previousSignal = _disconnectSignal;
        lock (SessionLock)
        {
            if (_incomingBusy || _incomingSession || _activeAgent is { IsConnected: true })
            {
                Write($"拒绝主站主动连接（{client.Client.RemoteEndPoint}）：本机已有活跃会话。");
                client.Close();
                return;
            }

            var pendingConnect = _connectAttemptCts;
            if (pendingConnect is not null)
            {
                Write("收到主站主动连接，打断当前扫描/连接尝试并响应主站…");
                try
                {
                    pendingConnect.Cancel();
                }
                catch
                {
                    // 忽略。
                }
            }

            _incomingBusy = true;
            _incomingSession = true;
            signal = _disconnectSignal = CreateSignal();
        }

        // 唤醒主循环（它可能正在等待旧会话的断开信号），再等待本次主动会话结束。
        previousSignal.TrySetResult(IncomingConnectedReason);

        var log = _log ?? new LogService();
        var agent = CreateSlaveAgent(log, signal);
        try
        {
            await agent.AcceptAsync(client, Environment.MachineName, _targetDirectory).ConfigureAwait(false);
            Write($"已接受主站 {agent.MasterName} 的主动连接（{client.Client.RemoteEndPoint}），等待分发…");
            Write(string.IsNullOrWhiteSpace(agent.SlaveName)
                ? "本机名称：尚未被主站命名（可在主站侧指定）"
                : $"本机名称：{agent.SlaveName}（由主站指定）");
            await ApplyTargetDirectoryFallbackAsync(agent).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (SessionLock)
            {
                if (ReferenceEquals(_activeAgent, agent))
                {
                    _activeAgent = null;
                }

                _incomingSession = false;
            }

            await agent.DisposeAsync().ConfigureAwait(false);
            log.Warn($"主站主动连接握手失败：{ex.Message}");
            signal.TrySetResult($"握手失败：{ex.Message}");
        }
        finally
        {
            _incomingBusy = false;
        }
    }

    /// <summary>主站主动连接结束后清理会话并恢复自动扫描/连接流程。</summary>
    private static async Task FinishIncomingSessionAsync()
    {
        var agent = _activeAgent;
        if (_activeAgent is { WasKicked: true })
        {
            Write($"已被主站移出分发列表，{ReScanDelayAfterKick.TotalSeconds:0} 秒后重新扫描主站…");
            await Task.Delay(ReScanDelayAfterKick).ConfigureAwait(false);
        }

        lock (SessionLock)
        {
            if (ReferenceEquals(_activeAgent, agent))
            {
                _activeAgent = null;
            }

            _incomingSession = false;
            _disconnectSignal = CreateSignal();
        }

        if (agent is not null)
        {
            await agent.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>拖入的文件/文件夹只上传一次，主动/被动连接都生效。</summary>
    private static async Task UploadDroppedOnceAsync(StartupOptions options)
    {
        if (options.UploadPaths.Count == 0 || _activeAgent is not { IsConnected: true } agent)
        {
            return;
        }

        Write($"正在向主站传送拖入的 {options.UploadPaths.Count} 个项目…");
        var (accepted, message) = await agent
            .UploadDroppedFilesAsync(options.UploadPaths, -1, -1)
            .ConfigureAwait(false);
        Write(accepted ? $"拖放上传完成：{message}" : $"拖放上传未完成：{message}");

        // 只传一次：重连时不重复上传同一批文件。
        options.UploadPaths.Clear();
    }

    /// <summary>构造从站代理并订阅全部事件；主动连接与被动连接共用。</summary>
    private static SlaveAgent CreateSlaveAgent(LogService log, TaskCompletionSource<string> signal)
    {
        var agent = new SlaveAgent(log)
        {
            TargetDirectory = _targetDirectory,
            ClientType = "console",
            AccessKey = _accessKey,
            UpgradeRestartArguments = [OptionDisplay(ResumeArgument)]
        };
        _activeAgent = agent;
        agent.StageChanged += (stage, percent, detail) =>
            Write($"[阶段] {stage} {percent,3:0}% {detail}");
        agent.JobCompleted += (success, message) =>
            Write(success ? $"分发完成：{message}" : $"分发失败：{message}");
        agent.TargetDirectoryChanged += path =>
        {
            // 主站下发的目录要记下来：重连时沿用，避免又回到空目录状态。
            _targetDirectory = path;
            Write($"接收目录已切换为：{path}");
        };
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

        // 必须在连接建立前订阅断开事件：握手返回前接收循环就可能断开/被踢，
        // 否则断开信号丢失导致 WaitDisconnectedAsync 永久挂起。
        agent.Disconnected += reason => signal.TrySetResult(reason);
        return agent;
    }

    /// <summary>未指定接收目录时等待主站下发；主站也无默认目录则回退到本地 tmp。</summary>
    private static async Task ApplyTargetDirectoryFallbackAsync(SlaveAgent agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.TargetDirectory))
        {
            return;
        }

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

        // 记下最终生效的接收目录（可能是主站下发的，也可能是回退的 tmp），重连时沿用。
        _targetDirectory = agent.TargetDirectory;
    }

    /// <summary>创建从站代理并连接主站；成功返回 true，失败打印原因返回 false。</summary>
    private static async Task<bool> TryConnectAsync(MasterBeacon beacon, string clientName, LogService log)
    {
        var signal = CreateSignal();
        _disconnectSignal = signal;
        var agent = CreateSlaveAgent(log, signal);
        using var attemptCts = new CancellationTokenSource();
        lock (SessionLock)
        {
            _connectAttemptCts = attemptCts;
        }

        try
        {
            await agent.ConnectAsync(beacon, clientName, _targetDirectory, attemptCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_activeAgent, agent))
            {
                _activeAgent = null;
            }

            await agent.DisposeAsync().ConfigureAwait(false);
            if (_incomingSession || attemptCts.IsCancellationRequested)
            {
                log.Info($"主动连接 {beacon.Host}:{beacon.Port} 已被主站主动连接打断。");
                return false;
            }

            log.Error($"连接 {beacon.Host}:{beacon.Port} 失败：{ex.Message}");
            return false;
        }
        finally
        {
            lock (SessionLock)
            {
                if (ReferenceEquals(_connectAttemptCts, attemptCts))
                {
                    _connectAttemptCts = null;
                }
            }
        }

        Write($"已连接主站：{agent.MasterName}（{agent.MasterHost}:{agent.MasterPort}），等待分发…");
        Write(string.IsNullOrWhiteSpace(agent.SlaveName)
            ? "本机名称：尚未被主站命名（可在主站侧指定）"
            : $"本机名称：{agent.SlaveName}（由主站指定）");
        SaveUpgradeResume(beacon, _targetDirectory);
        await ApplyTargetDirectoryFallbackAsync(agent).ConfigureAwait(false);
        return true;
    }
}
