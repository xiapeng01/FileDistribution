using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileDistribution.Common;

namespace FileDistribution.Services;

public enum RunRole
{
    Master,
    Slave
}

/// <summary>持久化到 %AppData%\FileDistribution\settings.json 的配置。</summary>
public sealed class AppSettings : ObservableObject
{
    /// <summary>远程桌面端口：自动协商（主站自行挑选空闲 UDP 端口）。</summary>
    public const int RemoteDesktopPortAuto = -1;

    /// <summary>远程桌面端口：禁用。</summary>
    public const int RemoteDesktopPortDisabled = 0;

    /// <summary>远程桌面端口自动协商的起始端口（依次向上扫描）。</summary>
    public const int RemoteDesktopPortScanStart = 5179;

    /// <summary>从站主动连接监听的默认端口：避开主站 TCP（5177）、发现（5178）、远程桌面（5179 起）。</summary>
    public const int DefaultSlaveListenPort = 5180;

    private RunRole _role = RunRole.Slave;
    private int _tcpPort = 5177;
    private string _advertisedHost = string.Empty;
    private bool _enableDiscovery = true;
    private int _discoveryPort = 5178;
    private int _slaveListenPort = DefaultSlaveListenPort;
    private int _remoteDesktopPort = RemoteDesktopPortAuto;
    private string _accessKey = string.Empty;
    private string _sourceDirectory = string.Empty;
    private List<SourceDirectorySetting> _sourceDirectories = new();
    private string _targetDirectory = string.Empty;
    private int _scanIntervalSeconds = 8;
    private string _clientName = Environment.MachineName;
    private string _rememberedMasterId = string.Empty;
    private string _rememberedMasterHost = string.Empty;
    private int _rememberedMasterPort;
    private string _defaultSlaveTargetDirectory = string.Empty;
    private string _singleFileTargetDirectory = string.Empty;
    private string _extraMasterEndpoints = string.Empty;
    private string _preDeployScript = string.Empty;
    private string _postDeployScript = string.Empty;
    private string _postDeployExecutable = string.Empty;
    private string _killProcessPattern = string.Empty;
    private bool _runAsAdmin;
    private bool _clearTargetBeforeDeploy;
    private bool _autoStartOnBoot;
    private bool _autoUpdateEnabled;
    private List<CommandScriptSetting> _commandScripts = new();

    public RunRole Role
    {
        get => _role;
        set => SetProperty(ref _role, value);
    }

    public int TcpPort
    {
        get => _tcpPort;
        set => SetProperty(ref _tcpPort, value);
    }

    /// <summary>
    /// 主站：对外域名或主机名，写入 UDP 发现应答的 hosts，供从站优先直连。
    /// 留空时只下发本机 IPv4 地址。
    /// </summary>
    public string AdvertisedHost
    {
        get => _advertisedHost;
        set => SetProperty(ref _advertisedHost, value);
    }

    /// <summary>主站：是否响应从站的 UDP 发现扫描；关闭后从站只能靠手动地址直连。</summary>
    public bool EnableDiscovery
    {
        get => _enableDiscovery;
        set => SetProperty(ref _enableDiscovery, value);
    }

    public int DiscoveryPort
    {
        get => _discoveryPort;
        set => SetProperty(ref _discoveryPort, value);
    }

    /// <summary>
    /// 从站监听端口：主站可按此端口主动连接从站；0 表示不启用主动连接监听。
    /// 仅在 Role == Slave 时监听；默认 5180，避免与主站 TCP（5177）、发现（5178）、远程桌面（5179 起）冲突。
    /// </summary>
    public int SlaveListenPort
    {
        get => _slaveListenPort;
        set => SetProperty(ref _slaveListenPort, value);
    }

    /// <summary>
    /// 主站：远程桌面的独立 UDP 端口。
    /// 0 = 禁用；-1 = 自动协商（从 <see cref="RemoteDesktopPortScanStart"/> 起扫描空闲端口）；
    /// &gt; 0 = 固定端口。实际使用的端口会通过握手应答下发给从站。
    /// </summary>
    public int RemoteDesktopPort
    {
        get => _remoteDesktopPort;
        set => SetProperty(ref _remoteDesktopPort, value);
    }

    /// <summary>
    /// 主站：从站连接时必须出示的访问密钥；为空表示不校验。
    /// 未设置密钥时，局域网内任何能连上 TCP 端口的程序都可以冒充从站连接，
    /// 开启远程桌面后更可接管从站桌面——生产环境建议务必设置。
    /// </summary>
    public string AccessKey
    {
        get => _accessKey;
        set => SetProperty(ref _accessKey, value ?? string.Empty);
    }

    /// <summary>主站：需要分发的目录。</summary>
    public string SourceDirectory
    {
        get => _sourceDirectory;
        set => SetProperty(ref _sourceDirectory, value);
    }

    /// <summary>主站：可切换的分发目录列表（名称 + 路径），随配置持久化。</summary>
    [JsonConverter(typeof(SourceDirectoryListConverter))]
    public List<SourceDirectorySetting> SourceDirectories
    {
        get => _sourceDirectories;
        set => SetProperty(ref _sourceDirectories, value ?? new List<SourceDirectorySetting>());
    }

    /// <summary>从站：接收并替换的目标目录。</summary>
    public string TargetDirectory
    {
        get => _targetDirectory;
        set => SetProperty(ref _targetDirectory, value);
    }

    public int ScanIntervalSeconds
    {
        get => _scanIntervalSeconds;
        set => SetProperty(ref _scanIntervalSeconds, value);
    }

    public string ClientName
    {
        get => _clientName;
        set => SetProperty(ref _clientName, value);
    }

    public string RememberedMasterId
    {
        get => _rememberedMasterId;
        set => SetProperty(ref _rememberedMasterId, value);
    }

    public string RememberedMasterHost
    {
        get => _rememberedMasterHost;
        set => SetProperty(ref _rememberedMasterHost, value);
    }

    public int RememberedMasterPort
    {
        get => _rememberedMasterPort;
        set => SetProperty(ref _rememberedMasterPort, value);
    }

    /// <summary>主站：下发给从站的默认接收目录（只做格式校验，不校验是否存在）。</summary>
    public string DefaultSlaveTargetDirectory
    {
        get => _defaultSlaveTargetDirectory;
        set => SetProperty(ref _defaultSlaveTargetDirectory, value);
    }

    /// <summary>主站：单文件传送的目标目录；为空时使用从站自己的接收目录。</summary>
    public string SingleFileTargetDirectory
    {
        get => _singleFileTargetDirectory;
        set => SetProperty(ref _singleFileTargetDirectory, value);
    }

    /// <summary>从站：附加扫描的主站地址，每行一个 IP 或 IP:端口。</summary>
    public string ExtraMasterEndpoints
    {
        get => _extraMasterEndpoints;
        set => SetProperty(ref _extraMasterEndpoints, value);
    }

    /// <summary>主站：分发前在从站上用 cmd 执行的批处理内容，为空则跳过。</summary>
    public string PreDeployScript
    {
        get => _preDeployScript;
        set => SetProperty(ref _preDeployScript, value);
    }

    /// <summary>主站：分发成功后在从站上用 cmd 执行的批处理内容，为空则跳过。</summary>
    public string PostDeployScript
    {
        get => _postDeployScript;
        set => SetProperty(ref _postDeployScript, value);
    }

    /// <summary>主站：分发完成后在从站上启动的可执行文件；相对路径相对从站接收目录，为空则跳过。</summary>
    public string PostDeployExecutable
    {
        get => _postDeployExecutable;
        set => SetProperty(ref _postDeployExecutable, value);
    }

    /// <summary>主站：分发前要结束的进程名称关键字，从站结束所有名称包含该关键字的进程，为空则跳过。</summary>
    public string KillProcessPattern
    {
        get => _killProcessPattern;
        set => SetProperty(ref _killProcessPattern, value);
    }

    /// <summary>从站：开启后应用以从站方式启动时自动请求管理员权限（UAC）；未提权时以当前用户权限运行。</summary>
    public bool RunAsAdmin
    {
        get => _runAsAdmin;
        set => SetProperty(ref _runAsAdmin, value);
    }

    /// <summary>主站：CMD 脚本列表（逐条/批量下发），随配置持久化，下次启动自动载入。</summary>
    public List<CommandScriptSetting> CommandScripts
    {
        get => _commandScripts;
        set => SetProperty(ref _commandScripts, value);
    }

    /// <summary>主站：分发时清空从站目标目录内容（从站接收完成并校验通过后、解压替换前）。</summary>
    public bool ClearTargetBeforeDeploy
    {
        get => _clearTargetBeforeDeploy;
        set => SetProperty(ref _clearTargetBeforeDeploy, value);
    }

    /// <summary>从站（GUI）：开机自启动。变化时自动写入/移除当前用户注册表 Run 键。</summary>
    public bool AutoStartOnBoot
    {
        get => _autoStartOnBoot;
        set => SetProperty(ref _autoStartOnBoot, value);
    }

    /// <summary>
    /// 主站：启动后自动检查 GitHub Releases 上的新版本并提示升级。
    /// 仅在 Role == Master 时生效；从站由主站被动升级，从不读取本开关。
    /// </summary>
    public bool AutoUpdateEnabled
    {
        get => _autoUpdateEnabled;
        set => SetProperty(ref _autoUpdateEnabled, value);
    }

    [JsonIgnore]
    public string RoleText => Role == RunRole.Master ? "主站" : "从站";

    public AppSettings Clone() => new()
    {
        Role = Role,
        TcpPort = TcpPort,
        AdvertisedHost = AdvertisedHost,
        EnableDiscovery = EnableDiscovery,
        DiscoveryPort = DiscoveryPort,
        SlaveListenPort = SlaveListenPort,
        RemoteDesktopPort = RemoteDesktopPort,
        AccessKey = AccessKey,
        SourceDirectory = SourceDirectory,
        SourceDirectories = SourceDirectories.Select(item => item.Clone()).ToList(),
        TargetDirectory = TargetDirectory,
        ScanIntervalSeconds = ScanIntervalSeconds,
        ClientName = ClientName,
        RememberedMasterId = RememberedMasterId,
        RememberedMasterHost = RememberedMasterHost,
        RememberedMasterPort = RememberedMasterPort,
        DefaultSlaveTargetDirectory = DefaultSlaveTargetDirectory,
        SingleFileTargetDirectory = SingleFileTargetDirectory,
        ExtraMasterEndpoints = ExtraMasterEndpoints,
        PreDeployScript = PreDeployScript,
        PostDeployScript = PostDeployScript,
        PostDeployExecutable = PostDeployExecutable,
        KillProcessPattern = KillProcessPattern,
        RunAsAdmin = RunAsAdmin,
        ClearTargetBeforeDeploy = ClearTargetBeforeDeploy,
        AutoStartOnBoot = AutoStartOnBoot,
        AutoUpdateEnabled = AutoUpdateEnabled,
        CommandScripts = CommandScripts.Select(s => s.Clone()).ToList()
    };

    public void CopyFrom(AppSettings other)
    {
        Role = other.Role;
        TcpPort = other.TcpPort;
        AdvertisedHost = other.AdvertisedHost;
        EnableDiscovery = other.EnableDiscovery;
        DiscoveryPort = other.DiscoveryPort;
        SlaveListenPort = other.SlaveListenPort;
        RemoteDesktopPort = other.RemoteDesktopPort;
        AccessKey = other.AccessKey;
        SourceDirectory = other.SourceDirectory;
        SourceDirectories = other.SourceDirectories.Select(item => item.Clone()).ToList();
        TargetDirectory = other.TargetDirectory;
        ScanIntervalSeconds = other.ScanIntervalSeconds;
        ClientName = other.ClientName;
        RememberedMasterId = other.RememberedMasterId;
        RememberedMasterHost = other.RememberedMasterHost;
        RememberedMasterPort = other.RememberedMasterPort;
        DefaultSlaveTargetDirectory = other.DefaultSlaveTargetDirectory;
        SingleFileTargetDirectory = other.SingleFileTargetDirectory;
        ExtraMasterEndpoints = other.ExtraMasterEndpoints;
        PreDeployScript = other.PreDeployScript;
        PostDeployScript = other.PostDeployScript;
        PostDeployExecutable = other.PostDeployExecutable;
        KillProcessPattern = other.KillProcessPattern;
        RunAsAdmin = other.RunAsAdmin;
        ClearTargetBeforeDeploy = other.ClearTargetBeforeDeploy;
        AutoStartOnBoot = other.AutoStartOnBoot;
        AutoUpdateEnabled = other.AutoUpdateEnabled;
        CommandScripts = other.CommandScripts.Select(s => s.Clone()).ToList();
        OnPropertyChanged(nameof(RoleText));
    }
}

/// <summary>主站脚本列表中的一条 CMD 脚本（配置持久化模型）。</summary>
public sealed class CommandScriptSetting
{
    public string Text { get; set; } = string.Empty;

    /// <summary>本条执行完成后等待的间隔（秒）。</summary>
    public string IntervalText { get; set; } = "1";

    public CommandScriptSetting Clone() => new()
    {
        Text = Text,
        IntervalText = IntervalText
    };
}

/// <summary>主站目录列表中的一项：显示名称 + 目录路径（配置持久化模型）。</summary>
public sealed class SourceDirectorySetting
{
    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public SourceDirectorySetting Clone() => new()
    {
        Name = Name,
        Path = Path
    };
}

/// <summary>
/// 兼容旧配置：SourceDirectories 早期是纯字符串数组，这里同时接受
/// <c>["D:\\a"]</c> 与 <c>[{"Name":"Debug","Path":"D:\\a"}]</c> 两种格式。
/// </summary>
public sealed class SourceDirectoryListConverter : JsonConverter<List<SourceDirectorySetting>>
{
    public override List<SourceDirectorySetting> Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        var list = new List<SourceDirectorySetting>();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return list;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return list;
        }

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.EndArray:
                    return list;
                case JsonTokenType.String:
                    var legacyPath = reader.GetString() ?? string.Empty;
                    list.Add(new SourceDirectorySetting
                    {
                        Path = legacyPath,
                        Name = PathHelper.SuggestName(legacyPath)
                    });
                    break;
                case JsonTokenType.StartObject:
                    var item = JsonSerializer.Deserialize<SourceDirectorySetting>(ref reader, options);
                    if (item is not null)
                    {
                        list.Add(item);
                    }

                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<SourceDirectorySetting> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(SourceDirectorySetting.Name), item.Name);
            writer.WriteString(nameof(SourceDirectorySetting.Path), item.Path);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}

public sealed class SettingsService
{
    private const string FileName = "settings.json";

    /// <summary>保存串行化锁：UI 线程与后台防抖线程可能并发调用 Save。</summary>
    private static readonly object SaveGate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly LogService? _log;

    /// <summary>
    /// 本次运行实际读写的配置文件。应用目录可写时用它（配置随程序携带），
    /// 不可写时用 %AppData% 兜底。读写必须锁定同一个文件：安装版程序位于
    /// Program Files（普通权限不可写），若保存进兜底文件、加载却读应用目录的
    /// 旧配置，用户勾选的开关就会出现“保存不了”。
    /// </summary>
    private readonly string _activeFilePath;
    private readonly string _directory;
    private readonly string _fallbackFilePath;

    public SettingsService(LogService? log = null)
        : this(log, AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FileDistribution", FileName))
    {
    }

    /// <summary>可注入路径的构造，供回归测试模拟“应用目录不可写”场景。</summary>
    public SettingsService(LogService? log, string directory, string fallbackFilePath)
    {
        _log = log;
        _directory = directory;
        _fallbackFilePath = fallbackFilePath;
        _activeFilePath = IsWritable(FilePath) ? FilePath : FallbackFilePath;
        if (_activeFilePath != FilePath)
        {
            _log?.Warn($"应用目录不可写，配置统一读写到：{_activeFilePath}");
        }
    }

    /// <summary>配置保存在应用所在目录，与程序一起携带。</summary>
    public string Directory => _directory;

    public string FilePath => Path.Combine(Directory, FileName);

    /// <summary>应用目录不可写时的兜底位置。</summary>
    public string FallbackFilePath => _fallbackFilePath;

    /// <summary>本次运行实际使用的配置文件路径。</summary>
    public string ActiveFilePath => _activeFilePath;

    public bool Exists => File.Exists(FilePath) || File.Exists(FallbackFilePath);

    public AppSettings Load()
    {
        // 优先读实际写入的路径，再读另一处兼容历史配置；两者都缺失才用默认配置。
        // 顺序必须与 Save 一致，否则安装版（应用目录不可写）保存后重开会读回旧值。
        var first = _activeFilePath;
        var second = first == FilePath ? FallbackFilePath : FilePath;
        foreach (var path in new[] { first, second })
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                var json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings is not null)
                {
                    settings.SourceDirectory = PathHelper.NormalizeDirectory(settings.SourceDirectory);
                    settings.TargetDirectory = PathHelper.NormalizeDirectory(settings.TargetDirectory);
                    settings.DefaultSlaveTargetDirectory =
                        PathHelper.NormalizeDirectory(settings.DefaultSlaveTargetDirectory);
                    settings.SingleFileTargetDirectory =
                        PathHelper.NormalizeDirectory(settings.SingleFileTargetDirectory);

                    // 目录列表：规范化、去空、去重（保留用户原始顺序）；名称留空时用目录名。
                    settings.SourceDirectories = settings.SourceDirectories
                        .Where(item => !string.IsNullOrWhiteSpace(item.Path))
                        .Select(item => new SourceDirectorySetting
                        {
                            Name = item.Name?.Trim() ?? string.Empty,
                            Path = PathHelper.NormalizeDirectory(item.Path)
                        })
                        .Where(item => item.Path.Length > 0)
                        .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First())
                        .ToList();

                    return settings;
                }
            }
            catch (Exception ex)
            {
                _log?.Warn($"读取配置文件失败（{path}）：{ex.Message}");
            }
        }

        _log?.Info("未找到参数文件，按默认配置启动（角色：从站）。");
        return new AppSettings();
    }

    public bool Save(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);

        lock (SaveGate)
        {
            // 优先写与 Load 相同的实际路径，确保“保存后能读回来”。
            if (TryWriteAtomic(_activeFilePath, json, out var error))
            {
                return true;
            }

            // 运行中权限发生变化时的兜底：写另一处，Load 的 second 顺序也能读回。
            var other = _activeFilePath == FilePath ? FallbackFilePath : FilePath;
            _log?.Warn($"实际配置路径无法写入（{error}），改存到 {other}。");

            if (TryWriteAtomic(other, json, out error))
            {
                return true;
            }

            _log?.Error($"保存配置失败：{error}");
            return false;
        }
    }

    /// <summary>用一次探针写入判断目录是否可写，决定配置落在应用目录还是 %AppData%。</summary>
    private static bool IsWritable(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(probe);
            }
            catch
            {
                // 忽略探针清理失败。
            }

            return false;
        }
    }

    /// <summary>原子写入：先写临时文件再替换目标文件，进程中断不会留下截断的配置。</summary>
    private bool TryWriteAtomic(string path, string json, out string error)
    {
        var tempPath = path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
            }

            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // 忽略临时文件清理失败。
            }

            return false;
        }
    }
}
