using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileDistribution.Core.Identity;

/// <summary>
/// 从站名称的持久化存储。
///
/// 这个名称是"设备名"：只能由主站指定，从站只负责保存。
/// 与从站本地设置里的客户端名（<c>AppSettings.ClientName</c>）不是一回事——
/// 后者由从站自己改，前者由主站改，从站界面只能查看不能修改。
///
/// 文件刻意放在程序目录之外（%AppData%\FileDistribution）：
/// 从站升级时整个程序目录会被新版本文件覆盖，放在里面的名称就会丢；
/// 放在这里则不受升级影响。
/// </summary>
public static class SlaveNameStore
{
    /// <summary>名称的最大长度（字符）。</summary>
    public const int MaxLength = 64;

    private const string FileName = "slave-name.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>名称文件的完整路径。</summary>
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FileDistribution", FileName);

    /// <summary>读取已保存的名称；未保存过、文件损坏或读取失败时返回空串（表示"尚未命名"）。</summary>
    public static string Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            var state = JsonSerializer.Deserialize<NameState>(File.ReadAllText(path), JsonOptions);
            if (state is null || string.IsNullOrWhiteSpace(state.Name))
            {
                return string.Empty;
            }

            // 文件被手工改坏时按"未命名"处理，不影响从站启动。
            return Validate(state.Name) is null ? state.Name.Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>保存名称；成功返回 true，失败时通过 error 给出原因。</summary>
    public static bool TrySave(string name, out string error)
    {
        error = string.Empty;

        var trimmed = (name ?? string.Empty).Trim();
        var invalid = Validate(trimmed);
        if (invalid is not null)
        {
            error = invalid;
            return false;
        }

        try
        {
            var path = FilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var state = new NameState
            {
                Name = trimmed,
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };

            // 原子写入：先写临时文件再替换，避免中途退出留下半个文件。
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"无法保存名称文件：{ex.Message}";
            return false;
        }
    }

    /// <summary>校验名称是否可用；合法返回 null，否则返回原因说明。</summary>
    public static string? Validate(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "名称不能为空。";
        }

        if (trimmed.Length > MaxLength)
        {
            return $"名称不能超过 {MaxLength} 个字符。";
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return "名称不能包含换行、制表符等控制字符。";
            }
        }

        return null;
    }

    /// <summary>名称文件的保存内容。</summary>
    private sealed class NameState
    {
        public string Name { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}
