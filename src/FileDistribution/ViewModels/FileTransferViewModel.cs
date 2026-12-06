using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using FileDistribution.Common;
using FileDistribution.Core.Deployment;
using FileDistribution.Core.Files;
using FileDistribution.Core.Master;
using FileDistribution.Core.Protocol;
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

    /// <summary>扩展名（含点，统一小写）；目录或没有扩展名的文件显示“—”。</summary>
    public string ExtensionText
    {
        get
        {
            if (IsDirectory)
            {
                return "—";
            }

            var extension = Path.GetExtension(Name);
            return string.IsNullOrEmpty(extension) ? "—" : extension.ToLowerInvariant();
        }
    }

    public string ModifiedText => ModifiedLocal.ToString("yyyy/MM/dd HH:mm");

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>快捷位置按钮：常用目录（桌面/文档/下载等）或驱动器根目录。</summary>
public sealed class FilePlace
{
    public FilePlace(string name, string path, string kind)
    {
        Name = name;
        Path = path;
        Kind = kind;
    }

    public string Name { get; }

    public string Path { get; }

    public string Kind { get; }

    public string Icon => string.Equals(Kind, "drive", StringComparison.OrdinalIgnoreCase) ? "💾" : "📁";
}

/// <summary>当前拥有键盘焦点的浏览面板；用于决定显示哪一个传输按钮。</summary>
public enum TransferPane
{
    None,
    Local,
    Remote
}

/// <summary>一侧目录浏览面板（本机或远端）。</summary>
public sealed class FilePaneViewModel : ObservableObject
{
    private const int MaxHistory = 50;

    private readonly Func<string?, CancellationToken, Task<DirectoryListing>> _listAsync;
    private readonly Func<string?, string?>? _pickFolder;
    private readonly CancellationToken _token;
    private readonly List<string> _history = new();
    private List<FileBrowserEntry> _allEntries = new();
    private string _currentPath = string.Empty;
    private string _pathInput = string.Empty;
    private string _filterText = string.Empty;
    private string _statusText = string.Empty;
    private bool _hasError;
    private bool _isLoading;
    private bool _suppressSelectionChanged;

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
        BackCommand = new AsyncRelayCommand(GoBackAsync, () => _history.Count > 0);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        GoCommand = new AsyncRelayCommand(GoAsync);
        BrowseCommand = new RelayCommand(Browse);
        SelectAllCommand = new RelayCommand(ToggleSelectAll);
        OpenPlaceCommand = new AsyncRelayCommand(p => OpenPlaceAsync(p as FilePlace));
    }

    public string Title { get; }

    public string RoleText { get; }

    public bool ShowBrowse => _pickFolder is not null;

    public ObservableCollection<FileBrowserEntry> Entries { get; } = new();

    /// <summary>常用目录与驱动器快捷入口，加载完成后填充。</summary>
    public ObservableCollection<FilePlace> Places { get; } = new();

    /// <summary>列表中有勾选项时触发（用于决定是否显示传输按钮）。</summary>
    public event Action? SelectionChanged;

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

    /// <summary>返回上一次所在的目录。</summary>
    public AsyncRelayCommand BackCommand { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public AsyncRelayCommand GoCommand { get; }

    public RelayCommand BrowseCommand { get; }

    public RelayCommand SelectAllCommand { get; }

    /// <summary>点击快捷位置（常用目录 / 驱动器）跳转。</summary>
    public AsyncRelayCommand OpenPlaceCommand { get; }

    public bool HasSelection => Entries.Any(entry => entry.IsSelected);

    public IReadOnlyList<FileBrowserEntry> SelectedEntries =>
        Entries.Where(entry => entry.IsSelected).ToList();

    /// <summary>填充快捷位置列表（常用目录与驱动器）。</summary>
    public void SetPlaces(IEnumerable<FilePlace> places)
    {
        Places.Clear();
        foreach (var place in places)
        {
            Places.Add(place);
        }
    }

    public async Task NavigateAsync(string? path, CancellationToken cancellationToken = default,
        bool addHistory = true)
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

            // 记录来到新目录之前的位置，供「←」返回。
            if (addHistory && !string.IsNullOrEmpty(CurrentPath) &&
                !string.Equals(CurrentPath, listing.Path, StringComparison.OrdinalIgnoreCase))
            {
                _history.Add(CurrentPath);
                if (_history.Count > MaxHistory)
                {
                    _history.RemoveAt(0);
                }

                BackCommand.RaiseCanExecuteChanged();
            }

            CurrentPath = listing.Path;
            PathInput = listing.Path;
            _allEntries = listing.Entries.Select(entry => new FileBrowserEntry(entry)).ToList();
            foreach (var entry in _allEntries)
            {
                entry.PropertyChanged += OnEntryPropertyChanged;
            }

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

    private async Task GoBackAsync()
    {
        if (_history.Count == 0)
        {
            return;
        }

        var path = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        BackCommand.RaiseCanExecuteChanged();

        // 返回时不把当前目录再压栈，否则会来回跳转。
        await NavigateAsync(path, _token, addHistory: false).ConfigureAwait(true);
    }

    private Task OpenPlaceAsync(FilePlace? place)
        => place is null ? Task.CompletedTask : NavigateAsync(place.Path, _token);

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileBrowserEntry.IsSelected))
        {
            RaiseSelectionChanged();
        }
    }

    private void RaiseSelectionChanged()
    {
        if (_suppressSelectionChanged)
        {
            return;
        }

        OnPropertyChanged(nameof(HasSelection));
        SelectionChanged?.Invoke();
    }

    private void ToggleSelectAll()
    {
        var select = !Entries.All(entry => entry.IsSelected);
        _suppressSelectionChanged = true;
        try
        {
            foreach (var entry in Entries)
            {
                entry.IsSelected = select;
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        RaiseSelectionChanged();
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
        RaiseSelectionChanged();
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

    /// <summary>用户选择重试：清掉失败标记，进度归零后重新开始。</summary>
    public void MarkRetrying(int attempt)
    {
        IsFailed = false;
        Progress = 0;
        Status = attempt <= 1 ? "正在重试…" : $"正在第 {attempt} 次重试…";
    }

    /// <summary>用户选择跳过（或自动跳过）：保留失败原因，标记为已跳过。</summary>
    public void MarkSkipped()
    {
        IsFailed = true;
        Status = string.IsNullOrWhiteSpace(Status) ? "已跳过" : $"已跳过：{Status}";
    }
}

/// <summary>“文件传输”模态窗口的业务逻辑：双栏浏览与双向复制。</summary>
public sealed class FileTransferViewModel : ObservableObject
{
    /// <summary>同一批次允许用户手动完整重传的最大次数，避免无限循环。</summary>
    private const int MaxFullRetransfers = 3;

    private readonly SlaveConnection _slave;
    private readonly CancellationTokenSource _lifetime = new();
    private TransferPane _activePane = TransferPane.None;
    private bool _isTransferring;
    private string _statusText = "勾选文件或文件夹后，下方会出现对应方向的传输按钮。";
    private TaskCompletionSource<FailureDecision>? _failureDecision;
    private bool _autoSkipFailures;
    private bool _batchTransferEnabled;
    private string _failureItemName = string.Empty;
    private string _failureMessage = string.Empty;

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
        RetryFailureCommand = new RelayCommand(() => ResolveFailure(FailureDecision.Retry));
        SkipFailureCommand = new RelayCommand(() => ResolveFailure(FailureDecision.Skip));
        RetransferAllCommand = new RelayCommand(() => ResolveFailure(FailureDecision.RetransferAll));

        Local.SelectionChanged += OnPaneSelectionChanged;
        Remote.SelectionChanged += OnPaneSelectionChanged;
    }

    public FilePaneViewModel Local { get; }

    public FilePaneViewModel Remote { get; }

    public ObservableCollection<TransferTaskItem> Tasks { get; } = new();

    public AsyncRelayCommand SendToRemoteCommand { get; }

    public AsyncRelayCommand SendToLocalCommand { get; }

    public AsyncRelayCommand RefreshAllCommand { get; }

    /// <summary>失败决策：再试一次当前项。</summary>
    public RelayCommand RetryFailureCommand { get; }

    /// <summary>失败决策：放弃当前项，继续传输后面的项。</summary>
    public RelayCommand SkipFailureCommand { get; }

    /// <summary>失败决策：从批次第一项开始完整重传。</summary>
    public RelayCommand RetransferAllCommand { get; }

    /// <summary>勾选后不再逐次询问，遇到失败直接跳过并继续，直到批次结束。</summary>
    public bool AutoSkipFailures
    {
        get => _autoSkipFailures;
        set
        {
            if (!SetProperty(ref _autoSkipFailures, value))
            {
                return;
            }

            // 正在等待决策时勾选，立即按“跳过”处理当前失败项。
            if (value)
            {
                ResolveFailure(FailureDecision.Skip);
            }
        }
    }

    /// <summary>
    /// 多选时是否把所选内容打成一个压缩包一次传输（到对端再解压）。
    /// 单项文件或单个文件夹仍走各自的直传通道，不额外打包。
    /// </summary>
    public bool BatchTransferEnabled
    {
        get => _batchTransferEnabled;
        set => SetProperty(ref _batchTransferEnabled, value);
    }

    /// <summary>是否正等待用户为失败的项选择处理方式。</summary>
    public bool IsAwaitingDecision => _failureDecision is not null;

    public string FailurePromptText => string.IsNullOrEmpty(_failureItemName)
        ? "传输出错，请选择处理方式。"
        : string.IsNullOrWhiteSpace(_failureMessage)
            ? $"「{_failureItemName}」传输失败，请选择处理方式。"
            : $"「{_failureItemName}」传输失败：{_failureMessage}";

    /// <summary>当前（或最近）拥有键盘焦点的面板。</summary>
    public TransferPane ActivePane => _activePane;

    /// <summary>仅当焦点在左侧本机面板且本机有勾选项时显示「发送到远端」。</summary>
    public bool ShowSendToRemote => _activePane == TransferPane.Local && Local.HasSelection;

    /// <summary>仅当焦点在右侧远端面板且远端有勾选项时显示「发送到本机」。</summary>
    public bool ShowSendToLocal => _activePane == TransferPane.Remote && Remote.HasSelection;

    /// <summary>由窗口的焦点事件调用，切换当前聚焦的面板（都不在时为 None）。</summary>
    public void SetActivePane(TransferPane pane)
    {
        if (_activePane == pane)
        {
            return;
        }

        _activePane = pane;
        OnPropertyChanged(nameof(ActivePane));
        OnPropertyChanged(nameof(ShowSendToRemote));
        OnPropertyChanged(nameof(ShowSendToLocal));
    }

    private void OnPaneSelectionChanged()
    {
        OnPropertyChanged(nameof(ShowSendToRemote));
        OnPropertyChanged(nameof(ShowSendToLocal));
    }


    public string HeaderText => $"{_slave.DisplayName}（{_slave.RemoteAddress}）";

    public string HintText =>
        "在左侧勾选文件或文件夹后传送到远端当前目录；在右侧勾选后传送到本机当前目录。传输失败时可选择重试当前项、跳过继续或完整重传。";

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

        // 快捷位置在后台加载：从站离线时最长等待超时，不阻塞目录列表显示。
        _ = LoadPlacesAsync();

        await Task.WhenAll(
            Local.NavigateAsync(localPath, _lifetime.Token),
            Remote.NavigateAsync(remotePath, _lifetime.Token)).ConfigureAwait(true);
    }

    /// <summary>加载两侧快捷位置：本机与从站的常用目录及已就绪驱动器。</summary>
    private async Task LoadPlacesAsync()
    {
        var localTask = Task.Run(FilePlaces.Collect, _lifetime.Token);
        var remoteTask = _slave.GetPlacesAsync(_lifetime.Token);

        try
        {
            var localPlaces = await localTask.ConfigureAwait(true);
            Local.SetPlaces(localPlaces.Select(ToPlace).ToList());
        }
        catch (Exception)
        {
            // 本机快捷位置读取失败时只不显示，不影响目录浏览。
        }

        try
        {
            var remotePlaces = await remoteTask.ConfigureAwait(true);
            Remote.SetPlaces(remotePlaces.Select(ToPlace).ToList());
        }
        catch (Exception)
        {
            // 从站离线或超时：右侧仅保留路径输入与目录列表。
        }
    }

    private static FilePlace ToPlace(FilePlaceDto dto) => new(dto.Name, dto.Path, dto.Kind);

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
        var source = items.ToList();
        var succeeded = 0;
        var failed = 0;
        var round = 0;

        // “必要时打包”：只有多选时才值得打成一个压缩包；单项文件/文件夹沿用各自的直传通道。
        var packageBatch = BatchTransferEnabled && source.Count > 1;

        try
        {
            while (true)
            {
                var run = packageBatch
                    ? await RunBatchPackageAsync(source, toRemote, destination, round, _lifetime.Token)
                        .ConfigureAwait(true)
                    : await RunBatchAsync(source, toRemote, destination, round, _lifetime.Token)
                        .ConfigureAwait(true);

                succeeded += run.Succeeded;
                failed += run.Failed;

                if (run.Outcome != BatchOutcome.RetransferAll)
                {
                    break;
                }

                // 完整重传：已成功的项也要重新覆盖，因此计数清零后从第一项再来。
                round++;
                succeeded = 0;
                failed = 0;

                if (round > MaxFullRetransfers)
                {
                    StatusText = $"已完整重传 {MaxFullRetransfers} 次仍未全部成功，本次传输结束。";
                    return;
                }

                StatusText = $"正在从第一项开始完整重传（第 {round} 次）…";
            }

            StatusText = _lifetime.IsCancellationRequested
                ? "传输已取消。"
                : failed == 0
                    ? $"传输完成：{succeeded} 项成功。"
                    : $"传输结束：成功 {succeeded} 项，失败或跳过 {failed} 项。";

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
            // 窗口关闭或异常退出时，确保不会遗留无人应答的决策等待。
            ResolveFailure(FailureDecision.Skip);
            IsTransferring = false;
        }
    }

    /// <summary>按勾选顺序逐项传输；失败时等待用户决定重试、跳过或整批重传。</summary>
    private async Task<BatchRunResult> RunBatchAsync(IReadOnlyList<FileBrowserEntry> items, bool toRemote,
        FilePaneViewModel destination, int round, CancellationToken token)
    {
        var succeeded = 0;
        var failed = 0;
        var direction = BuildDirection(toRemote, round);

        foreach (var item in items)
        {
            if (token.IsCancellationRequested)
            {
                return new BatchRunResult(BatchOutcome.Cancelled, succeeded, failed);
            }

            var task = new TransferTaskItem(item.Name, direction);
            Tasks.Insert(0, task);
            OnPropertyChanged(nameof(TaskSummary));

            var outcome = await RunItemWithDecisionAsync(item.Name, task,
                (progress, ct) => TransferItemAsync(item, toRemote, destination.CurrentPath, progress, ct),
                token).ConfigureAwait(true);

            switch (outcome)
            {
                case ItemAttemptOutcome.Succeeded:
                    succeeded++;
                    item.IsSelected = false;
                    break;
                case ItemAttemptOutcome.Skipped:
                    failed++;
                    break;
                case ItemAttemptOutcome.RetransferAll:
                    return new BatchRunResult(BatchOutcome.RetransferAll, succeeded, failed);
                default:
                    return new BatchRunResult(BatchOutcome.Cancelled, succeeded, failed);
            }
        }

        return new BatchRunResult(BatchOutcome.Completed, succeeded, failed);
    }

    /// <summary>整批打包模式：把本次所有勾选项打成一个压缩包，一次传输、对端一次解压。</summary>
    private async Task<BatchRunResult> RunBatchPackageAsync(IReadOnlyList<FileBrowserEntry> items, bool toRemote,
        FilePaneViewModel destination, int round, CancellationToken token)
    {
        var direction = BuildDirection(toRemote, round);
        var task = new TransferTaskItem($"整批打包（{items.Count} 项）", direction);
        Tasks.Insert(0, task);
        OnPropertyChanged(nameof(TaskSummary));

        var batchItems = ToBatchItems(items);
        var outcome = await RunItemWithDecisionAsync("整批内容", task,
            (progress, ct) => toRemote
                ? _slave.SendBatchAsync(batchItems, destination.CurrentPath, progress, ct)
                : _slave.PullBatchAsync(batchItems, destination.CurrentPath, progress, ct),
            token).ConfigureAwait(true);

        switch (outcome)
        {
            case ItemAttemptOutcome.Succeeded:
                foreach (var item in items)
                {
                    item.IsSelected = false;
                }

                return new BatchRunResult(BatchOutcome.Completed, items.Count, 0);
            case ItemAttemptOutcome.Skipped:
                return new BatchRunResult(BatchOutcome.Completed, 0, items.Count);
            case ItemAttemptOutcome.RetransferAll:
                return new BatchRunResult(BatchOutcome.RetransferAll, 0, 0);
            default:
                return new BatchRunResult(BatchOutcome.Cancelled, 0, 0);
        }
    }

    private static string BuildDirection(bool toRemote, int round)
    {
        var direction = toRemote ? "本机 → 远端" : "远端 → 本机";
        return round > 0 ? direction + $"·第{round + 1}轮" : direction;
    }

    /// <summary>
    /// 一次传输（单项或整批）加失败决策循环：失败后由用户选择重试、跳过或整批重传。
    /// </summary>
    private async Task<ItemAttemptOutcome> RunItemWithDecisionAsync(string displayName, TransferTaskItem task,
        Func<IProgress<FileTransferProgress>, CancellationToken, Task<(bool Success, string Message)>> transfer,
        CancellationToken token)
    {
        var attempt = 0;
        while (true)
        {
            StatusText = attempt == 0
                ? $"正在传输 {displayName}…"
                : $"正在重试 {displayName}（第 {attempt} 次）…";

            // 本次尝试结束后才排到 UI 队列的进度回调，不应覆盖失败或成功等结论性文字。
            var settled = false;
            var progress = new Progress<FileTransferProgress>(value =>
            {
                if (settled)
                {
                    return;
                }

                task.Progress = value.Percent;
                task.Status = value.Status;
            });

            var result = await transfer(progress, token).ConfigureAwait(true);
            settled = true;

            if (result.Success)
            {
                task.MarkSuccess(result.Message);
                return ItemAttemptOutcome.Succeeded;
            }

            task.MarkFailed(result.Message);

            if (token.IsCancellationRequested)
            {
                return ItemAttemptOutcome.Cancelled;
            }

            var decision = await RequestFailureDecisionAsync(displayName, result.Message, token)
                .ConfigureAwait(true);

            if (decision == FailureDecision.Retry)
            {
                attempt++;
                task.MarkRetrying(attempt);
                continue;
            }

            if (decision == FailureDecision.RetransferAll)
            {
                return ItemAttemptOutcome.RetransferAll;
            }

            task.MarkSkipped();
            return ItemAttemptOutcome.Skipped;
        }
    }

    private static List<BatchItem> ToBatchItems(IReadOnlyList<FileBrowserEntry> items)
    {
        return items
            .Select(item => new BatchItem
            {
                Name = item.Name,
                Path = item.FullPath,
                IsDirectory = item.IsDirectory
            })
            .ToList();
    }

    private Task<(bool Success, string Message)> TransferItemAsync(FileBrowserEntry item, bool toRemote,
        string targetDirectory, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        return toRemote
            ? TransferToRemoteAsync(item, targetDirectory, progress)
            : _slave.PullAsync(item.FullPath, item.IsDirectory, targetDirectory, progress, token);
    }

    /// <summary>等待用户为失败项选择处理方式；自动跳过开启或已取消时直接按跳过处理。</summary>
    private async Task<FailureDecision> RequestFailureDecisionAsync(string displayName, string message,
        CancellationToken token)
    {
        if (_autoSkipFailures || token.IsCancellationRequested)
        {
            return FailureDecision.Skip;
        }

        _failureItemName = displayName;
        _failureMessage = message;
        var source = new TaskCompletionSource<FailureDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _failureDecision = source;
        StatusText = $"「{displayName}」传输失败，请选择处理方式。";
        OnPropertyChanged(nameof(IsAwaitingDecision));
        OnPropertyChanged(nameof(FailurePromptText));

        using var registration = token.Register(() => source.TrySetResult(FailureDecision.Skip));
        try
        {
            return await source.Task.ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_failureDecision, source))
            {
                _failureDecision = null;
            }

            OnPropertyChanged(nameof(IsAwaitingDecision));
        }
    }

    /// <summary>由决策条按钮调用；没有待决项时忽略，避免重复点击产生串扰。</summary>
    private void ResolveFailure(FailureDecision decision)
    {
        var source = Interlocked.Exchange(ref _failureDecision, null);
        if (source is null)
        {
            return;
        }

        OnPropertyChanged(nameof(IsAwaitingDecision));
        source.TrySetResult(decision);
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

/// <summary>某一项传输失败时，用户选择的处理方式。</summary>
public enum FailureDecision
{
    /// <summary>重新传输当前项。</summary>
    Retry,

    /// <summary>放弃当前项，继续传输后面的项。</summary>
    Skip,

    /// <summary>丢弃本轮进度，从批次第一项开始完整重传。</summary>
    RetransferAll
}

/// <summary>一轮批次传输的结束原因。</summary>
public enum BatchOutcome
{
    Completed,
    RetransferAll,
    Cancelled
}

/// <summary>单项（或整批包）一次尝试后的最终结果。</summary>
public enum ItemAttemptOutcome
{
    Succeeded,
    Skipped,
    RetransferAll,
    Cancelled
}

/// <summary>一轮批次传输的统计结果。</summary>
public readonly record struct BatchRunResult(BatchOutcome Outcome, int Succeeded, int Failed);
