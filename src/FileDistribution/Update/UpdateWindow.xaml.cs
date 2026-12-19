using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace FileDistribution.Update;

/// <summary>
/// 升级对话框需要宿主在下载完成后做的事：停止服务、保存配置、关闭主窗口，
/// 让升级助手能拿到文件锁。由 MainViewModel 实现（仅主站模式会用到）。
/// </summary>
public interface IUpdateHost
{
    Task PrepareForUpgradeAndExitAsync();
}

/// <summary>
/// 新版本提示与升级对话框：展示版本差异与更新说明，下载便携包后由升级助手覆盖完成升级。
/// 仅由主站模式触发；从站模式不会创建本窗口。
/// </summary>
public partial class UpdateWindow : Window
{
    readonly IUpdateHost _host;
    UpdateInfo _info;
    CancellationTokenSource? _cts;
    bool _busy;

    public UpdateWindow(IUpdateHost host, UpdateInfo updateInfo)
    {
        InitializeComponent();
        _host = host;
        _info = updateInfo;

        txtCurrent.Text = UpdateService.CurrentVersion.ToString();
        txtNew.Text = _info.Version.ToString();

        cmbKind.ItemsSource = new[]
        {
            new ChoiceOption { Text = "不含运行时（需已安装 .NET 10 桌面运行时，约 2 MB）", Value = false },
            new ChoiceOption { Text = "自带运行时（无需安装 .NET，约 64 MB）", Value = true },
        };
        cmbKind.SelectedValue = _info.SelfContained;

        txtAssetTitle.Text = "便携包";
        var method = UpdateService.CurrentUpgradeMethod;
        if (method == UpdateService.UpgradeMethod.None)
        {
            txtWarn.Text = "当前程序目录不可写，无法自动替换程序文件。将为你打开发布页面，请手动下载。";
            txtWarn.Visibility = Visibility.Visible;
            btnUpgrade.Content = "打开发布页面";
        }
        else if (_info.AssetUrl.Length == 0)
        {
            txtWarn.Text = "未能自动定位到便携包（发布资产命名可能不一致），请手动下载。";
            txtWarn.Visibility = Visibility.Visible;
            btnUpgrade.Content = "打开发布页面";
        }
        else if (method == UpdateService.UpgradeMethod.Installer)
        {
            txtWarn.Text = "将下载便携包并覆盖安装目录；覆盖系统目录下的文件需要管理员权限，届时请确认系统弹窗。";
            txtWarn.Visibility = Visibility.Visible;
        }
        else
        {
            txtWarn.Text = "便携部署：将下载便携包并覆盖当前程序目录，无需管理员权限。";
            txtWarn.Visibility = Visibility.Visible;
        }

        RefreshNotes();
        RefreshMeta();
    }

    void RefreshNotes()
    {
        var notes = StripMarkdown(_info.Notes);
        if (notes.Length == 0)
        {
            txtNotes.Visibility = Visibility.Collapsed;
            txtNoNotes.Text = "该版本没有提供更新说明，可点击下方按钮查看发布页面。";
            txtNoNotes.Visibility = Visibility.Visible;
            return;
        }
        txtNotes.Text = notes;
    }

    /// <summary>把 Markdown 粗略转成纯文本：发布说明只是给人看的，不需要完整渲染</summary>
    static string StripMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var text = markdown.Replace("\r\n", "\n");
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            line = line.TrimStart('#').Trim();
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\[([^\]]*)\]\([^)]*\)", "$1");
            lines[i] = line;
        }
        var joined = string.Join("\n", lines).Trim();
        return System.Text.RegularExpressions.Regex.Replace(joined, @"\n{3,}", "\n\n");
    }

    void RefreshMeta()
    {
        var parts = new System.Collections.Generic.List<string>();
        if (_info.AssetSize > 0)
            parts.Add($"便携包 {_info.AssetSize / 1024.0 / 1024.0:0.0} MB");
        if (_info.AssetName.Length > 0)
            parts.Add(_info.AssetName);
        parts.Add(_info.Sha256 is null ? "无可用校验和" : "已提供 SHA-256 校验");
        txtSize.Text = string.Join("　·　", parts);
    }

    async void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (cmbKind.SelectedValue is not bool selfContained) return;
        if (selfContained == _info.SelfContained) return;
        try
        {
            txtStatus.Text = "正在切换下载内容…";
            _info = await UpdateService.ResolveVariantAsync(_info, selfContained, default);
            RefreshMeta();
            RefreshNotes();
            txtStatus.Text = "";
        }
        catch (Exception ex)
        {
            txtStatus.Text = $"切换下载内容失败：{ex.Message}";
        }
    }

    void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_info.ReleaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            txtStatus.Text = $"打开发布页面失败：{ex.Message}";
        }
    }

    void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        Close();
    }

    async void Upgrade_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var method = UpdateService.CurrentUpgradeMethod;
        if (_info.AssetUrl.Length == 0 || method == UpdateService.UpgradeMethod.None)
        {
            ReleasePage_Click(sender, e);
            return;
        }

        _busy = true;
        btnUpgrade.IsEnabled = false;
        btnLater.IsEnabled = false;
        btnUpgrade.Content = "正在下载…";
        panelProgress.Visibility = Visibility.Visible;
        barProgress.IsIndeterminate = false;
        barProgress.Value = 0;
        txtStatus.Text = "";
        txtProgress.Text = "正在下载便携包…";

        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<double>(p =>
            {
                barProgress.Value = p;
                txtProgress.Text = $"正在下载便携包… {p * 100:0}%";
            });
            var path = await UpdateService.DownloadAsync(_info, progress, _cts.Token);

            txtProgress.Text = "正在校验…";
            UpdateService.UnblockFile(path);
            if (!string.IsNullOrWhiteSpace(_info.Sha256))
            {
                if (!UpdateService.VerifySha256(path, _info.Sha256))
                {
                    txtProgress.Text = "";
                    txtStatus.Text = "校验失败：下载内容与发布方提供的校验和不符，已中止升级。";
                    AppLogger.Error("下载内容 SHA-256 校验失败，已中止升级", nameof(Upgrade_Click));
                    ResetButtons();
                    return;
                }
            }
            else
            {
                txtStatus.Text = "未取得校验和，已跳过完整性校验。";
            }

            txtProgress.Text = method == UpdateService.UpgradeMethod.Installer
                ? "正在准备重启，请在系统弹窗中允许管理员权限…"
                : "正在准备重启…";
            var staging = Path.Combine(Path.GetTempPath(), "FileDistribution", "update",
                _info.Version.ToString(), "staging");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            UpdateService.ExtractZip(path, staging);

            // 助手等待本进程退出后再覆盖文件并拉起新版本
            UpdateService.LaunchUpdateHelper(staging, UpdateService.AppDirectory);
            Close();
            await _host.PrepareForUpgradeAndExitAsync();
        }
        catch (OperationCanceledException)
        {
            txtProgress.Text = "";
            txtStatus.Text = "已取消下载。";
            ResetButtons();
        }
        catch (UpdatePermissionException ex)
        {
            txtProgress.Text = "";
            txtStatus.Text = ex.Message;
            AppLogger.Error($"升级失败：{ex.Message}", nameof(Upgrade_Click));
            ResetButtons();
        }
        catch (Exception ex)
        {
            txtProgress.Text = "";
            txtStatus.Text = $"升级失败：{ex.Message}";
            AppLogger.Exception("自动升级失败", ex, nameof(Upgrade_Click));
            ResetButtons();
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _busy = false;
        }
    }

    void ResetButtons()
    {
        btnUpgrade.IsEnabled = true;
        btnLater.IsEnabled = true;
        btnUpgrade.Content = "立即升级";
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        try { _cts?.Cancel(); } catch { }
    }
}
