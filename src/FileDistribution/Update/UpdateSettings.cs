using System;
using System.IO;
using System.Text.Json;

namespace FileDistribution.Update;

/// <summary>
/// 自动更新相关的持久化设置。单独存 UpdateSettings.json，不进 settings.json：
/// 避免导出业务配置时把更新偏好一起带出去，也避免更新配置损坏牵连主程序启动。
/// 注意：本文件里的开关只对主站生效；从站模式由主站被动升级，从不读取这些设置。
/// </summary>
public class UpdateSettings
{
    /// <summary>启动后自动检查新版本</summary>
    public bool AutoCheck { get; set; } = true;

    /// <summary>发现新版本时自动弹出提示窗口（关闭后只在日志里留痕）</summary>
    public bool AutoPrompt { get; set; } = true;

    /// <summary>用户选择跳过的版本号；为空表示不跳过任何版本</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>上次检查时间：一段时间内不重复请求，避免频繁访问外网</summary>
    public DateTime LastCheckTime { get; set; }

    /// <summary>
    /// 期望的便携包类型：null = 按当前运行的版本自动判断；
    /// true = 自带运行时；false = 不含运行时。
    /// </summary>
    public bool? PreferSelfContained { get; set; }

    /// <summary>两次自动检查之间的最小间隔</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FileDistribution");
    static string SettingsFilePath => Path.Combine(SettingsDir, "UpdateSettings.json");

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public UpdateSettings Clone() => (UpdateSettings)MemberwiseClone();

    public static UpdateSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath)) return new UpdateSettings();
            var settings = JsonSerializer.Deserialize<UpdateSettings>(
                File.ReadAllText(SettingsFilePath), JsonOptions);
            return settings ?? new UpdateSettings();
        }
        catch (Exception ex)
        {
            // 设置损坏只影响更新功能，不能影响主程序启动。
            AppLogger.Exception("加载更新设置失败", ex);
            return new UpdateSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(this, JsonOptions);
            var temp = SettingsFilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Exception("保存更新设置失败", ex);
        }
    }
}
