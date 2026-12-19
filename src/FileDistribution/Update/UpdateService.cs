using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using FileDistribution.Core;

namespace FileDistribution.Update;

/// <summary>版本检查的结果</summary>
public sealed class UpdateInfo
{
    /// <summary>发布标签，如 v1.0.9848.14499（带 v 前缀，拼 URL 时直接可用）</summary>
    public string Tag { get; init; } = "";
    /// <summary>解析出的版本号</summary>
    public Version Version { get; init; } = new(0, 0);
    /// <summary>便携包下载地址；为空表示没定位到便携包（只能提示手动下载）</summary>
    public string AssetUrl { get; init; } = "";
    /// <summary>便携包文件名</summary>
    public string AssetName { get; init; } = "";
    /// <summary>便携包大小（字节），未知为 0</summary>
    public long AssetSize { get; init; }
    /// <summary>期望的 SHA-256（小写十六进制）；为空表示没有可用的校验和</summary>
    public string? Sha256 { get; init; }
    /// <summary>发布说明页面</summary>
    public string ReleaseUrl { get; init; } = "";
    /// <summary>更新说明（纯文本，可能为空）</summary>
    public string Notes { get; init; } = "";
    /// <summary>是否使用自带运行时的便携包</summary>
    public bool SelfContained { get; init; }
}

/// <summary>版本检查的状态</summary>
public enum UpdateCheckState
{
    Unknown,
    /// <summary>未联网（或无法访问 GitHub）</summary>
    Offline,
    /// <summary>已是最新版本</summary>
    UpToDate,
    /// <summary>发现新版本</summary>
    UpdateAvailable,
    /// <summary>检查过程出错</summary>
    Failed
}

/// <summary>无法访问 GitHub（多半是没联网）</summary>
sealed class UpdateOfflineException : Exception
{
    public UpdateOfflineException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>权限不足导致升级无法执行（如 UAC 被拒、被安全策略拦截）</summary>
public sealed class UpdatePermissionException : Exception
{
    public UpdatePermissionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// 自动升级服务：从 GitHub Releases 检测新版本、下载便携包、校验后由升级助手覆盖程序目录完成升级。
///
/// 版本检测刻意不走 GitHub API（未认证配额只有 60 次/小时且按出口 IP 计），
/// 而是请求 releases/latest 并读取 302 跳转里的标签，该路径不限流；
/// API 只作为取发布说明与旧版资产列表的补充，取不到也不影响升级。
///
/// 重要：本服务只应由主站模式调用。从站由主站通过 deployBegin{Upgrade=true} 被动升级，
/// 从不运行这里的任何代码。
/// </summary>
public static class UpdateService
{
    const string Owner = "xiapeng01";
    const string Repo = "FileDistribution";
    const string UserAgent = "FileDistribution";

    /// <summary>便携包名：解压即用，不写注册表（CI 固定命名）</summary>
    const string FdZip = "Portable-FD.zip";
    /// <summary>自带运行时的便携包名（CI 固定命名）</summary>
    const string ScZip = "Portable-SC.zip";
    /// <summary>校验和文件（CI 固定命名）</summary>
    const string SumsAsset = "SHA256SUMS.txt";
    /// <summary>程序主文件名（发布产物与安装包内一致）</summary>
    public const string AppExeName = "FileDistribution.exe";

    static readonly string ReleasesBase = $"https://github.com/{Owner}/{Repo}/releases";
    /// <summary>发布订阅源：携带发布说明正文，且不受 GitHub API 的每小时配额限制</summary>
    static readonly string AtomFeed = $"https://github.com/{Owner}/{Repo}/releases.atom";

    /// <summary>检测版本用：不跟随重定向，靠 302 的 Location 拿到最新标签</summary>
    static readonly HttpClient TagClient = CreateClient(allowRedirect: false, timeout: TimeSpan.FromSeconds(15));
    /// <summary>下载用：跟随重定向（GitHub 资产地址会 302 到对象存储），超时给足</summary>
    static readonly HttpClient DownloadClient = CreateClient(allowRedirect: true, timeout: TimeSpan.FromMinutes(15));

    static HttpClient CreateClient(bool allowRedirect, TimeSpan timeout) => new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = allowRedirect,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    })
    { Timeout = timeout };

    /// <summary>当前程序版本（与程序集版本一致，即发布版本）</summary>
    public static Version CurrentVersion { get; } = ReadCurrentVersion();

    static Version ReadCurrentVersion()
    {
        if (Version.TryParse(BuildInfo.Version, out var v)) return v;
        return typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0);
    }

    /// <summary>本机安装信息</summary>
    sealed class InstallInfo
    {
        public string? Location;
        public bool SelfContained;
        public bool Installed;
    }

    static InstallInfo? installInfo;

    /// <summary>读取本机安装信息（注册表 → 目录内容）；读取失败时按「未安装」处理</summary>
    static InstallInfo GetInstallInfo()
    {
        if (installInfo is not null) return installInfo;
        var info = new InstallInfo();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var sub = hk.OpenSubKey(UninstallKey);
                if (sub is null) continue;
                var loc = sub.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                {
                    info.Location = loc;
                    info.Installed = true;
                    var kind = sub.GetValue("InstallKind") as string;
                    if (!string.IsNullOrWhiteSpace(kind))
                        info.SelfContained = kind.Trim().Equals("SC", StringComparison.OrdinalIgnoreCase);
                    else
                        info.SelfContained = File.Exists(Path.Combine(loc, "System.Private.CoreLib.dll"));
                    installInfo = info;
                    return info;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warning($"读取安装信息失败：{ex.Message}", nameof(GetInstallInfo));
            }
        }
        installInfo = info;
        return info;
    }

    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FileDistribution";

    /// <summary>
    /// 当前运行的这个实例是否就是「注册表记录的那份安装」。
    /// 装过安装包的用户再解压一份便携包使用时，那份便携副本不是安装态，升级时不需要提权。
    /// </summary>
    static bool RunningFromInstallLocation()
    {
        var info = GetInstallInfo();
        if (!info.Installed || string.IsNullOrEmpty(info.Location)) return false;
        try
        {
            var app = Path.GetFullPath(AppDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var loc = Path.GetFullPath(info.Location).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(app, loc, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AppLogger.Warning($"判断部署方式失败：{ex.Message}", nameof(RunningFromInstallLocation));
            return false;
        }
    }

    /// <summary>当前运行的这个实例是否处于安装态（即从注册表记录的安装目录启动）</summary>
    public static bool IsInstalled => RunningFromInstallLocation();

    /// <summary>当前运行的这个实例是否自带运行时</summary>
    public static bool UsesSelfContained =>
        File.Exists(Path.Combine(AppDirectory, "System.Private.CoreLib.dll"));

    /// <summary>程序所在目录（便携部署时，用户解压出来的那个目录）</summary>
    public static string AppDirectory
    {
        get
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            return string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir;
        }
    }

    /// <summary>程序目录是否可写（便携部署的特征）</summary>
    public static bool AppDirectoryWritable
    {
        get
        {
            try
            {
                var dir = AppDirectory;
                if (!Directory.Exists(dir)) return false;
                var probe = Path.Combine(dir, $".wtest-{Environment.ProcessId}.tmp");
                using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                    fs.WriteByte(0);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>升级时的操作方式</summary>
    public enum UpgradeMethod
    {
        /// <summary>无法自动升级（程序目录不可写，且无法提权）</summary>
        None,
        /// <summary>安装态：用 ZIP 解压覆盖，助手需提权（弹一次 UAC）</summary>
        Installer,
        /// <summary>便携态：用 ZIP 解压覆盖，目录可写，不需要管理员权限</summary>
        Portable,
    }

    /// <summary>当前可用的升级方式</summary>
    public static UpgradeMethod CurrentUpgradeMethod
    {
        get
        {
            if (IsInstalled) return UpgradeMethod.Installer;
            if (AppDirectoryWritable) return UpgradeMethod.Portable;
            return UpgradeMethod.None;
        }
    }

    /// <summary>检查是否有新版本。preferSelfContained 为 null 时按本机安装情况自动判断。</summary>
    public static async Task<(UpdateCheckState State, UpdateInfo? Info)> CheckAsync(
        bool? preferSelfContained, CancellationToken ct)
    {
        try
        {
            var tag = await GetLatestTagAsync(ct).ConfigureAwait(false);
            if (tag is null) return (UpdateCheckState.Failed, null);
            var version = ParseTagVersion(tag);
            if (version is null)
            {
                AppLogger.Warning($"无法解析发布标签：{tag}", nameof(CheckAsync));
                return (UpdateCheckState.Failed, null);
            }
            if (version <= CurrentVersion)
            {
                AppLogger.Info($"检查新版本：已是最新（当前 {CurrentVersion}，线上 {version}）", nameof(CheckAsync));
                return (UpdateCheckState.UpToDate, null);
            }

            var selfContained = preferSelfContained ?? UsesSelfContained;
            var info = await ResolveAsync(tag, version, selfContained, ct).ConfigureAwait(false);
            AppLogger.Info($"发现新版本 {version}（当前 {CurrentVersion}）", nameof(CheckAsync));
            return (UpdateCheckState.UpdateAvailable, info);
        }
        catch (UpdateOfflineException ex)
        {
            AppLogger.Info($"检查新版本失败（可能未联网）：{ex.Message}", nameof(CheckAsync));
            return (UpdateCheckState.Offline, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Exception("检查新版本失败", ex);
            return (UpdateCheckState.Failed, null);
        }
    }

    /// <summary>
    /// 取最新发布标签：请求 releases/latest 并读取 302 跳转目标。
    /// 该接口不限流，且比 API 轻得多。
    /// </summary>
    internal static async Task<string?> GetLatestTagAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, $"{ReleasesBase}/latest");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await TagClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.Found && resp.StatusCode != HttpStatusCode.MovedPermanently)
            {
                AppLogger.Warning($"获取最新版本失败：HTTP {(int)resp.StatusCode}", nameof(GetLatestTagAsync));
                return null;
            }
            var loc = resp.Headers.Location;
            if (loc is null) return null;
            var segments = loc.Segments;
            if (segments.Length == 0) return null;
            var last = segments[^1].TrimEnd('/');
            if (last.Length == 0) return null;
            var tag = NormalizeTag(last);
            AppLogger.Info($"获取最新发布标签：{tag}", nameof(GetLatestTagAsync));
            return tag;
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateOfflineException(ex.Message, ex);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateOfflineException("连接 GitHub 超时", new TimeoutException());
        }
    }

    /// <summary>归一化发布标签：统一带 v 前缀（小写）</summary>
    internal static string NormalizeTag(string tag)
    {
        var text = tag.Trim();
        if (text.Length == 0) return text;
        return text.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "v" + text[1..] : "v" + text;
    }

    /// <summary>把发布标签解析成版本号（标签形如 v1.0.9848.14499，也可不带 v）</summary>
    internal static Version? ParseTagVersion(string tag)
    {
        var text = tag.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
        if (Version.TryParse(text, out var v)) return v;

        // 同一秒重复推送时 CI 会给标签追加运行号（v1.0.9849.14620.3），
        // 变成 5 段而 Version.TryParse 只接受 2-4 段。截掉末段再解析，
        // 保证"同秒重推"的发布仍能被识别为有效版本、不误判为检查失败。
        var parts = text.Split('.');
        if (parts.Length > 4)
        {
            var shortened = string.Join('.', parts.Take(4));
            if (Version.TryParse(shortened, out v)) return v;
        }
        return null;
    }

    /// <summary>自动升级统一使用便携 ZIP：部署方式只决定覆盖时是否需要提权</summary>
    static string PreferredAssetName(bool selfContained) => selfContained ? ScZip : FdZip;

    /// <summary>候选资产顺序：只包含便携 ZIP，绝不回退到安装包</summary>
    internal static List<string> AssetCandidates(bool selfContained)
    {
        return new List<string>(selfContained
            ? new[] { ScZip, FdZip }
            : new[] { FdZip, ScZip });
    }

    /// <summary>定位便携包并收集校验和与发布说明</summary>
    internal static async Task<UpdateInfo> ResolveAsync(string tag, Version version, bool selfContained, CancellationToken ct)
    {
        tag = NormalizeTag(tag);
        var assetName = PreferredAssetName(selfContained);
        var url = $"{ReleasesBase}/download/{tag}/{assetName}";
        long size = 0;
        string? digest = null;
        var notes = "";
        var apiQueried = false;

        var sums = await FetchSumsAsync(tag, ct).ConfigureAwait(false);
        var candidates = AssetCandidates(selfContained);

        var listed = false;
        foreach (var name in candidates)
        {
            if (sums is not null && sums.TryGetValue(name, out var hash))
            {
                assetName = name;
                url = $"{ReleasesBase}/download/{tag}/{name}";
                digest = hash;
                listed = true;
                break;
            }
        }

        if (listed)
        {
            var (_, probeSize) = await ProbeAssetAsync(url, ct).ConfigureAwait(false);
            size = probeSize;
        }
        else
        {
            var api = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
            apiQueried = true;
            notes = api?.Notes ?? "";
            var asset = api is null ? null : PickAsset(api.Assets, selfContained);
            if (asset is null)
            {
                AppLogger.Warning($"未能定位便携包：{tag}", nameof(ResolveAsync));
                url = "";
                assetName = "";
            }
            else
            {
                url = asset.Url;
                assetName = asset.Name;
                size = asset.Size;
                digest = asset.Digest;
            }
        }

        if (notes.Length == 0)
        {
            notes = await FetchNotesFromAtomAsync(tag, ct).ConfigureAwait(false);
            if (notes.Length == 0 && !apiQueried)
            {
                var api2 = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
                notes = api2?.Notes ?? "";
            }
        }

        return new UpdateInfo
        {
            Tag = tag,
            Version = version,
            AssetUrl = url,
            AssetName = assetName,
            AssetSize = size,
            Sha256 = digest,
            ReleaseUrl = $"{ReleasesBase}/tag/{tag}",
            Notes = notes,
            SelfContained = selfContained,
        };
    }

    /// <summary>探测资产是否存在，并取回文件大小</summary>
    static async Task<(bool Exists, long Size)> ProbeAssetAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                AppLogger.Warning($"探测便携包失败：HTTP {(int)resp.StatusCode} {url}", nameof(ProbeAssetAsync));
                return (false, 0);
            }
            return (true, resp.Content.Headers.ContentLength ?? 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warning($"探测便携包失败：{ex.Message} {url}", nameof(ProbeAssetAsync));
            return (false, 0);
        }
    }

    internal sealed class AssetApi
    {
        public string Name = "";
        public string Url = "";
        public long Size;
        public string? Digest;
    }

    internal sealed class ReleaseApi
    {
        public List<AssetApi> Assets = new();
        public string Notes = "";
    }

    /// <summary>从 releases.atom 取指定标签的发布说明（不受 API 配额限制）</summary>
    internal static async Task<string> FetchNotesFromAtomAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AtomFeed);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await TagClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "";
            var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var doc = System.Xml.Linq.XDocument.Parse(xml);
            System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
            foreach (var entry in doc.Descendants(atom + "entry"))
            {
                var link = entry.Element(atom + "link")?.Attribute("href")?.Value;
                if (link is null) continue;
                var linkTag = link.Split('/').LastOrDefault() ?? "";
                if (!linkTag.Equals(NormalizeTag(tag), StringComparison.OrdinalIgnoreCase)) continue;

                var content = entry.Element(atom + "content")?.Value ?? "";
                return System.Net.WebUtility.HtmlDecode(StripHtml(content)).Trim();
            }
            return "";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warning($"获取发布说明失败：{ex.Message}", nameof(FetchNotesFromAtomAsync));
            return "";
        }
    }

    /// <summary>去掉 HTML 标签，只保留可读文本（换行保留为换行）</summary>
    static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var sb = new System.Text.StringBuilder(html.Length);
        var inTag = false;
        foreach (var ch in html)
        {
            if (ch == '<') { inTag = true; continue; }
            if (ch == '>') { inTag = false; sb.Append(' '); continue; }
            if (!inTag) sb.Append(ch);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"[ \t]+", " ");
    }

    /// <summary>查询 Release 详情（资产列表 + 发布说明）。失败返回 null，不影响主流程。</summary>
    internal static async Task<ReleaseApi?> QueryReleaseAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Owner}/{Repo}/releases/tags/{NormalizeTag(tag)}");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await TagClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var result = new ReleaseApi
            {
                Notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : ""
            };
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assets.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = item.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                    string? digest = item.TryGetProperty("digest", out var d) ? d.GetString() : null;
                    if (!string.IsNullOrEmpty(digest) &&
                        digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        digest = digest[7..];
                    long size = item.TryGetProperty("size", out var s) &&
                                s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                    result.Assets.Add(new AssetApi
                    {
                        Name = name,
                        Url = url,
                        Size = size,
                        Digest = digest,
                    });
                }
            }
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warning($"查询 Release 详情失败：{ex.Message}", nameof(QueryReleaseAsync));
            return null;
        }
    }

    /// <summary>从资产列表里挑出对应类型的便携包（只认 ZIP，不认安装包）</summary>
    static AssetApi? PickAsset(List<AssetApi> assets, bool selfContained)
    {
        foreach (var name in AssetCandidates(selfContained))
        {
            var hit = assets.FirstOrDefault(a =>
                a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 取 SHA256SUMS.txt 的全部条目（文件名 → 校验和）。
    /// 用它做「资产是否存在」的判据比 HEAD 探测可靠：HEAD 一次网络抖动就会误判。
    /// </summary>
    internal static async Task<Dictionary<string, string>?> FetchSumsAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesBase}/download/{tag}/{SumsAsset}");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await DownloadClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode != 404)
                    AppLogger.Warning($"获取校验和清单失败：HTTP {(int)resp.StatusCode} {req.RequestUri}", nameof(FetchSumsAsync));
                return null;
            }
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var hash = parts[0].Trim();
                var name = parts[1].Trim().TrimStart('*');
                if (hash.Length == 0 || name.Length == 0) continue;
                map[name] = hash.ToLowerInvariant();
            }
            return map.Count > 0 ? map : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warning($"获取校验和清单失败：{ex.Message}", nameof(FetchSumsAsync));
            return null;
        }
    }

    /// <summary>切换便携包类型时使用：只换包名、地址与校验和，不重新查发布说明</summary>
    internal static async Task<UpdateInfo> ResolveVariantAsync(
        UpdateInfo source, bool selfContained, CancellationToken ct)
    {
        var tag = NormalizeTag(source.Tag);
        var assetName = PreferredAssetName(selfContained);
        var url = $"{ReleasesBase}/download/{tag}/{assetName}";
        long size = 0;
        string? digest = null;

        var sums = await FetchSumsAsync(tag, ct).ConfigureAwait(false);
        var candidates = AssetCandidates(selfContained);
        foreach (var name in candidates)
        {
            if (sums is null || !sums.TryGetValue(name, out var hash)) continue;
            assetName = name;
            url = $"{ReleasesBase}/download/{tag}/{name}";
            digest = hash;
            var (_, probeSize) = await ProbeAssetAsync(url, ct).ConfigureAwait(false);
            size = probeSize;
            break;
        }

        return new UpdateInfo
        {
            Tag = tag,
            Version = source.Version,
            AssetUrl = url,
            AssetName = assetName,
            AssetSize = size,
            Sha256 = digest,
            ReleaseUrl = source.ReleaseUrl,
            Notes = source.Notes,
            SelfContained = selfContained,
        };
    }

    /// <summary>下载便携包到临时目录，返回本地路径</summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (info.AssetUrl.Length == 0) throw new InvalidOperationException("未定位到便携包地址");
        var dir = Path.Combine(Path.GetTempPath(), "FileDistribution", "update", info.Version.ToString());
        Directory.CreateDirectory(dir);
        var fileName = info.AssetName.Length > 0 ? info.AssetName : "Portable-FD.zip";
        var path = Path.Combine(dir, fileName);

        using var req = new HttpRequestMessage(HttpMethod.Get, info.AssetUrl);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new IOException($"下载失败：HTTP {(int)resp.StatusCode}");

        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            progress?.Report(total > 0 ? (double)done / total : 0);
        }
        progress?.Report(1);
        return path;
    }

    /// <summary>校验文件 SHA-256</summary>
    public static bool VerifySha256(string path, string expected)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        var hash = sha.ComputeHash(fs);
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(hex, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool DeleteFileW(string lpFileName);

    /// <summary>去掉下载文件的“来自互联网”标记，避免 SmartScreen 拦截助手</summary>
    public static void UnblockFile(string path)
    {
        try
        {
            DeleteFileW(path + ":Zone.Identifier");
        }
        catch (Exception ex)
        {
            AppLogger.Warning($"去除下载标记失败：{ex.Message}", nameof(UnblockFile));
        }
    }

    /// <summary>
    /// 把便携包解压到暂存目录。
    /// 解压产物不能直接解压到程序目录：运行中的 exe/dll 被占用，会写入失败或写坏文件。
    /// </summary>
    public static string ExtractZip(string zipPath, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
            var root = Path.GetFullPath(targetDir);
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"压缩包条目路径非法：{entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(dest);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }
        return targetDir;
    }

    /// <summary>
    /// 把暂存目录的文件复制到程序目录（覆盖旧文件）。只在主程序退出后由升级助手调用。
    ///
    /// 与模板的一个关键差异：本项目的 settings.json 就放在程序目录里（与分发配置一体携带），
    /// 而发布包里可能也带了一份默认 settings.json。若不加排除，升级会把主站当前配置
    /// （尤其是 Role、访问密钥、分发目录）覆盖回默认值，导致主站重启后变成从站。
    /// 因此明确跳过业务配置与临时目录；从站的被动升级链路本来就有同样的跳过规则。
    /// </summary>
    static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json",
        "settings.json.tmp",
        "UpdateSettings.json",
        "UpdateSettings.json.tmp",
    };

    public static int CopyOverDirectory(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(sourceDir)) throw new DirectoryNotFoundException(sourceDir);
        Directory.CreateDirectory(targetDir);
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // 保护业务配置与临时目录，不参与自升级覆盖
            if (parts.Any(p => p.Equals("tmp", StringComparison.OrdinalIgnoreCase))) continue;
            if (ProtectedNames.Contains(Path.GetFileName(file))) continue;

            var dest = Path.Combine(targetDir, rel);
            var destDir = Path.GetDirectoryName(dest);
            if (destDir is not null) Directory.CreateDirectory(destDir);
            File.Copy(file, dest, overwrite: true);
            count++;
        }
        return count;
    }

    /// <summary>
    /// 启动升级助手：它会等待本进程退出后覆盖程序目录，并拉起新版本。
    /// 便携部署目录可写，助手普通启动即可；安装态目录在 Program Files 下，
    /// 需要以 runas 启动助手（弹一次 UAC）才能覆盖。
    /// UAC 被拒时抛出 <see cref="UpdatePermissionException"/>，由界面给出中文提示。
    /// </summary>
    public static void LaunchUpdateHelper(string stagingDir, string targetDir)
    {
        var elevated = CurrentUpgradeMethod == UpgradeMethod.Installer;
        var psi = BuildHelperStartInfo(stagingDir, targetDir, elevated);
        try
        {
            using var process = Process.Start(psi);
            AppLogger.Info($"已启动升级助手：{psi.FileName}（{stagingDir} -> {targetDir}，提权={elevated}）",
                nameof(LaunchUpdateHelper));
        }
        catch (Win32Exception ex)
        {
            AppLogger.Error($"启动升级助手失败：{ex.Message}", nameof(LaunchUpdateHelper));
            throw new UpdatePermissionException(
                ex.NativeErrorCode == 1223
                    ? "已取消管理员授权，升级未执行。程序目录位于 Program Files，覆盖文件需要管理员权限。"
                    : "无法启动升级助手（需要管理员权限）。若被安全软件拦截，请允许其运行后再试。",
                ex);
        }
    }

    /// <summary>
    /// 构造升级助手的启动参数。单独拆出来便于断言「安装态必须 runas、便携态不提权」。
    /// 助手必须用「暂存目录里的新版 exe」启动，不能用当前程序：
    /// 运行中的 exe/dll 会被系统锁定，从程序目录启动的助手自己就占着那些文件，
    /// 等主程序退出后照样覆盖失败。
    /// </summary>
    internal static ProcessStartInfo BuildHelperStartInfo(
        string stagingDir, string targetDir, bool elevated)
    {
        var exe = Path.Combine(stagingDir, AppExeName);
        if (!File.Exists(exe))
            throw new IOException($"便携包缺少主程序 {AppExeName}，无法完成升级");

        var self = Environment.ProcessId;
        var arguments = $"{UpdateHelper.ArgName} \"{stagingDir}\" \"{targetDir}\" {self}";
        if (elevated) arguments += " " + UpdateHelper.ElevatedArg;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            UseShellExecute = elevated,
            WorkingDirectory = stagingDir,
            CreateNoWindow = true,
        };
        if (elevated) psi.Verb = "runas";
        return psi;
    }
}
