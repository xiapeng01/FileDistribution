using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Files;
using FileDistribution.Core.Master;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

/// <summary>文件浏览列表中的一行（包装协议 DTO，增加勾选与显示字段）。</summary>
public sealed class FileBrowserEntry : ObservableObject
{
    private bool _isSelected;

    public FileBrowserEntry(FileEntryDto dto)
    {
        Name = dto.Name;
        FullPath = dto.FullPath;
        IsDirectory = dto.IsDirectory;
        Size = dto.Size;
        ModifiedLocal = new DateTime(dto.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime();
    }

    public string Name { get; }

    public string FullPath { get; }

    public bool IsDirectory { get; }

    public long Size { get; }

    public DateTime ModifiedLocal { get; }

    public string Icon => IsDirectory ? "📁" : "📄";

    public string SizeText => IsDirectory ? "—" : DeployPackage.FormatSize(Size);

    public string ModifiedText => ModifiedLocal.ToString("yyyy/MM/dd HH:mm");

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>一侧目录浏览面板（本机或远端）。</summary>
public sealed class FilePaneViewModel : ObservableObject
{
    private readonly Func<string?, CancellationToken, Task<DirectoryListing>> _listAsync;
    private readonly Func<string?, string?>? _pickFolder;
    private readonly CancellationToken _token;
    private List<FileBrowserEntry> _allEntries = new();
    private string _currentPath = string.Empty;
    private string _pathInput = string.Empty;
    private string _filterText = string.Empty;
    private string _statusText = string.Empty;
    private bool _hasError;
    private bool _isLoading;

    public FilePaneViewModel(
        string title,
        string roleText,
        Func<string?, CancellationToken, Task<DirectoryListing>> listAsync,
        Func<string?, string?>? pickFolder,
        CancellationToken token)
    {
        Title = title;
        RoleText = roleText;
        _listAsync = listAsync;
        _pickFolder = pickFolder;
        _token = token;

        UpCommand = new AsyncRelayCommand(UpAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        GoCommand = new AsyncRelayCommand(GoAsync);
        BrowseCommand = new RelayCommand(Browse);
        SelectAllCommand = new RelayCommand(ToggleSelectAll);
    }

    public string Title { get; }

    public string RoleText { get; }

    public bool ShowBrowse => _pickFolder is not null;

    public ObservableCollection<FileBrowserEntry> Entries { get; } = new();

    public string CurrentPath
    {
        get => _currentPath;
        private set => SetProperty(ref _currentPath, value);
    }

    public string PathInput
    {
        get => _pathInput;
        set => SetProperty(ref _pathInput, value);
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                ApplyFilter();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (SetProperty(ref _hasError, value))
            {
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public string StatusBrush => HasError ? "#DC2626" : "#64748B";

    public string ItemCountText => $"{Entries.Count} 项";

    public AsyncRelayCommand UpCommand { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public AsyncRelayCommand GoCommand { get; }

    public RelayCommand BrowseCommand { get; }

    public RelayCommand SelectAllCommand { get; }

    public IReadOnlyList<FileBrowserEntry> SelectedEntries =>
        Entries.Where(entry => entry.IsSelected).ToList();

    public async Task NavigateAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusText = "正在读取目录…";

        try
        {
            var listing = await _listAsync(path, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!listing.Success)
            {
                HasError = true;
                StatusText = string.IsNullOrWhiteSpace(listing.Error) ? "无法读取该目录。" : listing.Error!;
                return;
            }

            CurrentPath = listing.Path;
            PathInput = listing.Path;
            _allEntries = listing.Entries.Select(entry => new FileBrowserEntry(entry)).ToList();
            ApplyFilter();
            HasError = false;
            StatusText = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或连接断开，忽略。
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusText = $"读取目录失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public Task RefreshAsync()
        => string.IsNullOrWhiteSpace(CurrentPath)
            ? Task.CompletedTask
            : NavigateAsync(CurrentPath, _token);

    public async Task GoAsync()
    {
        string path;
        try
        {
            path = FileSystemHelper.Normalize(PathInput);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusText = $"路径格式无效：{ex.Message}";
            return;
        }

        await NavigateAsync(path, _token).ConfigureAwait(true);
    }

    private async Task UpAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentPath))
        {
            return;
        }

        string? parent;
        try
        {
            parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CurrentPath));
        }
        catch
        {
            parent = null;
        }

        if (string.IsNullOrWhiteSpace(parent))
        {
            StatusText = "已经是顶层目录。";
            return;
        }

        await NavigateAsync(parent, _token).ConfigureAwait(true);
    }

    private void Browse()
    {
        var folder = _pickFolder?.Invoke(CurrentPath);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            _ = NavigateAsync(folder, _token);
        }
    }

    private void ToggleSelectAll()
    {
        var select = !Entries.All(entry => entry.IsSelected);
        foreach (var entry in Entries)
        {
            entry.IsSelected = select;
        }
    }

    private void ApplyFilter()
    {
        var filter = FilterText.Trim();
        Entries.Clear();

        foreach (var entry in _allEntries)
        {
            if (filter.Length == 0 || entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                Entries.Add(entry);
            }
        }

        OnPropertyChanged(nameof(ItemCountText));
    }
}

/// <summary>传输任务列表中的一项。</summary>
public sealed class TransferTaskItem : ObservableObject
{
    private double _progress;
    private string _status = "等待中";
    private bool _isFailed;

    public TransferTaskItem(string name, string direction)
    {
        Name = name;
        Direction = direction;
    }

    public string Name { get; }

    public string Direction { get; }

    public double Progress
    {
        get => _progress;
        set
        {
            if (SetProperty(ref _progress, value))
            {
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set
        {
            if (SetProperty(ref _isFailed, value))
            {
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public string StatusBrush => IsFailed ? "#DC2626" : Progress >= 100 ? "#16A34A" : "#374151";

    public void MarkSuccess(string message)
    {
        Progress = 100;
        IsFailed = false;
        Status = string.IsNullOrWhiteSpace(message) ? "完成" : message;
    }

    public void MarkFailed(string message)
    {
        IsFailed = true;
        Status = string.IsNullOrWhiteSpace(message) ? "失败" : message;
    }
}

/// <summary>“文件传输”模态窗口的业务逻辑：双栏浏览与双向复制。</summary>
public sealed class FileTransferViewModel : ObservableObject
{
    private readonly SlaveConnection _slave;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _isTransferring;
    private string _statusText = "选择文件或文件夹，点击下方按钮传送到另一侧当前目录。";

    public FileTransferViewModel(SlaveConnection slave, IDialogService dialogs)
    {
        _slave = slave;

        Local = new FilePaneViewModel(
            "本机",
            "控制端",
            (path, token) => Task.Run(() => FileSystemHelper.List(path), token),
            dialogs.PickFolder,
            _lifetime.Token);

        Remote = new FilePaneViewModel(
            "远端",
            "被控端",
            (path, token) => _slave.ListDirectoryAsync(path, token),
            null,
            _lifetime.Token);

        SendToRemoteCommand = new AsyncRelayCommand(SendToRemoteAsync);
        SendToLocalCommand = new AsyncRelayCommand(SendToLocalAsync);
        RefreshAllCommand = new AsyncRelayCommand(RefreshAllAsync);
    }

    public FilePaneViewModel Local { get; }

    public FilePaneViewModel Remote { get; }

    public ObservableCollection<TransferTaskItem> Tasks { get; } = new();

    public AsyncRelayCommand SendToRemoteCommand { get; }

    public AsyncRelayCommand SendToLocalCommand { get; }

    public AsyncRelayCommand RefreshAllCommand { get; }

    public string HeaderText => $"{_slave.Name}（{_slave.RemoteAddress}）";

    public string HintText => "选择文件或文件夹，点击下方按钮传送到另一侧当前目录。";

    public bool IsTransferring
    {
        get => _isTransferring;
        private set
        {
            if (SetProperty(ref _isTransferring, value))
            {
                OnPropertyChanged(nameof(CanTransfer));
            }
        }
    }

    public bool CanTransfer => !IsTransferring;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string TaskSummary => Tasks.Count == 0 ? "传输任务 · 暂无任务" : $"传输任务 · {Tasks.Count} 项";

    public async Task InitializeAsync()
    {
        var localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var remotePath = string.IsNullOrWhiteSpace(_slave.RemoteTargetDirectory)
            ? Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\"
            : _slave.RemoteTargetDirectory;

        await Task.WhenAll(
            Local.NavigateAsync(localPath, _lifetime.Token),
            Remote.NavigateAsync(remotePath, _lifetime.Token)).ConfigureAwait(true);
    }

    public void SetStatus(string message) => StatusText = message;

    public void Cancel()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch
        {
            // 忽略。
        }
    }

    private async Task RefreshAllAsync()
    {
        await Task.WhenAll(
            Local.NavigateAsync(Local.CurrentPath, _lifetime.Token),
            Remote.NavigateAsync(Remote.CurrentPath, _lifetime.Token)).ConfigureAwait(true);
    }

    private Task SendToRemoteAsync() => TransferAsync(Local.SelectedEntries, toRemote: true);

    private Task SendToLocalAsync() => TransferAsync(Remote.SelectedEntries, toRemote: false);

    private async Task TransferAsync(IReadOnlyList<FileBrowserEntry> items, bool toRemote)
    {
        if (IsTransferring)
        {
            return;
        }

        if (items.Count == 0)
        {
            StatusText = "请先在源面板勾选要传输的文件或文件夹。";
            return;
        }

        var destination = toRemote ? Remote : Local;
        if (string.IsNullOrWhiteSpace(destination.CurrentPath))
        {
            StatusText = "目标目录尚未就绪，请先在目标面板选择目录。";
            return;
        }

        // 发送到远端需要从站空闲；执行中或已断线时直接提示，避免误判成功。
        if (toRemote && !_slave.CanAcceptJob)
        {
            StatusText = "该从站正在执行任务或已断开连接，暂时无法发送。";
            return;
        }

        IsTransferring = true;
        var succeeded = 0;
        var failed = 0;

        try
        {
            foreach (var item in items)
            {
                if (_lifetime.IsCancellationRequested)
                {
                    break;
                }

                var task = new TransferTaskItem(item.Name, toRemote ? "本机 → 远端" : "远端 → 本机");
                Tasks.Insert(0, task);
                OnPropertyChanged(nameof(TaskSummary));

                StatusText = $"正在传输 {item.Name}…";
                var progress = new Progress<FileTransferProgress>(value =>
                {
                    task.Progress = value.Percent;
                    task.Status = value.Status;
                });

                (bool Success, string Message) result;
                if (toRemote)
                {
                    result = await TransferToRemoteAsync(item, destination.CurrentPath, progress)
                        .ConfigureAwait(true);
                }
                else
                {
                    result = await _slave.PullAsync(item.FullPath, item.IsDirectory, destination.CurrentPath,
                        progress, _lifetime.Token).ConfigureAwait(true);
                }

                if (result.Success)
                {
                    task.MarkSuccess(result.Message);
                    succeeded++;
                    item.IsSelected = false;
                }
                else
                {
                    task.MarkFailed(result.Message);
                    failed++;
                }
            }

            StatusText = _lifetime.IsCancellationRequested
                ? "传输已取消。"
                : failed == 0
                    ? $"传输完成：{succeeded} 项成功。"
                    : $"传输结束：成功 {succeeded} 项，失败 {failed} 项。";

            if (!_lifetime.IsCancellationRequested && succeeded > 0)
            {
                await destination.RefreshAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"传输失败：{ex.Message}";
        }
        finally
        {
            IsTransferring = false;
        }
    }

    private async Task<(bool Success, string Message)> TransferToRemoteAsync(FileBrowserEntry item,
        string remoteDirectory, IProgress<FileTransferProgress> progress)
    {
        try
        {
            if (item.IsDirectory)
            {
                var result = await _slave.SendFolderAsync(item.FullPath, item.Name, remoteDirectory, progress,
                    _lifetime.Token).ConfigureAwait(true);
                return (result.Ok, result.Message);
            }
            else
            {
                var info = new FileInfo(item.FullPath);
                var sha256 = await ComputeSha256Async(item.FullPath).ConfigureAwait(true);
                var request = new SingleFileRequest(item.FullPath, item.Name, remoteDirectory, info.Length, sha256);
                var result = await _slave.SendSingleFileAsync(request, _lifetime.Token, progress)
                    .ConfigureAwait(true);
                return (result.Ok, result.Message);
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
