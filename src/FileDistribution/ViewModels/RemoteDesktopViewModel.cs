using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileDistribution.Common;
using FileDistribution.Core.Input;
using FileDistribution.Core.Master;
using FileDistribution.Core.Remote;
using FileDistribution.Services;

namespace FileDistribution.ViewModels;

/// <summary>远程桌面窗口的视图模型：显示从站画面并把本地鼠标键盘操作转发过去。</summary>
public sealed class RemoteDesktopViewModel : ObservableObject
{
    private readonly MasterServer _server;
    private readonly SlaveConnection _slave;
    private readonly LogService _log;
    private ushort _sessionId;

    /// <summary>帧率统计用的时钟。</summary>
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();

    /// <summary>上一帧到达时刻（毫秒），用于计算帧率。</summary>
    private long _lastFrameTicks;

    private BitmapSource? _frame;

    /// <summary>分块画面合成器：在后台线程维护画布、合并脏块并绘制远端光标。</summary>
    private readonly RdFrameDecoder _decoder = new();

    /// <summary>H.264 视频流解码器：在收到首帧视频流时按需创建。</summary>
    private RdH264Decoder? _h264Decoder;

    /// <summary>视频流连续解码失败次数（用于提示从站回退）。</summary>
    private int _videoDecodeMiss;

    /// <summary>解码队列：有界且丢弃最旧帧，保证丢帧时不会积压延迟。</summary>
    private readonly Channel<PendingFrame> _frameQueue = Channel.CreateBounded<PendingFrame>(
        new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private CancellationTokenSource? _decodeCts;
    private Task? _decodeTask;

    /// <summary>输入队列：合并过时的鼠标移动，按序发送，避免高频 WM_MOUSEMOVE 造成逐条 TCP 小帧。</summary>
    private readonly LinkedList<RdInputEvent> _inputQueue = new();
    private readonly object _inputGate = new();
    private readonly SemaphoreSlim _inputSignal = new(0);
    private CancellationTokenSource? _inputCts;
    private Task? _inputTask;
    private volatile bool _inputStopping;

    private string _statusText = "正在连接…";
    private string _infoText = string.Empty;
    /// <summary>当前画质档位：默认「低」，与 <see cref="RdQualityPreset.Default"/> 保持一致。</summary>
    private int _qualityIndex = RdQualityPreset.Default.PresetIndex;
    private long _frameBytes;
    private double _fps;
    private bool _controlEnabled = true;

    /// <summary>拖放传送是否进行中（避免重复触发）。</summary>
    private bool _dropInProgress;

    /// <summary>是否正在切换会话（切画质时会先关旧会话再开新会话）。</summary>
    private bool _switchingSession;

    /// <summary>鼠标是否位于远程桌面画面范围内。</summary>
    private bool _mouseOverScreen;

    /// <summary>是否启用系统级键盘屏蔽（拦截本机 Alt+Tab / Win 等系统快捷键）。</summary>
    private bool _keyboardExclusive = true;

    /// <summary>系统级键盘屏蔽是否可用（低级键盘钩子能否成功安装）。</summary>
    private bool _keyboardExclusiveAvailable = true;

    /// <summary>是否启用剪贴板双向同步（默认开启）。</summary>
    private bool _clipboardSyncEnabled = true;

    /// <summary>
    /// 已转发按下、但尚未收到抬起事件的按键。
    ///
    /// 值为该键的"扩展键标志"——抬起事件必须用与按下时相同的标志，
    /// 否则远端注入的抬起会落到另一个键上（例如方向键被当成数字键盘）。
    /// </summary>
    private readonly Dictionary<int, bool> _heldKeys = new();

    public RemoteDesktopViewModel(MasterServer server, SlaveConnection slave, LogService log)
    {
        _server = server;
        _slave = slave;
        _log = log;

        CloseCommand = new RelayCommand(Close);
        ToggleControlCommand = new RelayCommand(ToggleControl);
        QualityCommand = new RelayCommand(ChangeQuality);
        SendTextCommand = new RelayCommand(SendText);
    }

    public SlaveConnection Slave => _slave;

    public string Title => $"远程桌面 — {_slave.DisplayName}（{_slave.MachineName}）";

    /// <summary>画质档位名称列表。</summary>
    public IReadOnlyList<string> QualityNames { get; } = RdQualityPreset.Names;

    /// <summary>当前画面。</summary>
    public BitmapSource? Frame
    {
        get => _frame;
        private set => SetProperty(ref _frame, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>分辨率/带宽/帧率等信息。</summary>
    public string InfoText
    {
        get => _infoText;
        private set => SetProperty(ref _infoText, value);
    }

    /// <summary>当前画质档位序号。</summary>
    public int QualityIndex
    {
        get => _qualityIndex;
        set => SetProperty(ref _qualityIndex, value);
    }

    /// <summary>是否把本地操作转发到从站。</summary>
    public bool ControlEnabled
    {
        get => _controlEnabled;
        private set
        {
            if (SetProperty(ref _controlEnabled, value))
            {
                OnPropertyChanged(nameof(ControlHint));
                OnPropertyChanged(nameof(ControlButtonText));
                NotifyCaptureState();
            }
        }
    }

    public string ControlHint => ControlEnabled ? "正在控制从站桌面" : "已暂停控制（画面仍在接收）";

    /// <summary>控制按钮文字：随状态在「暂停控制」与「恢复控制」之间切换。</summary>
    public string ControlButtonText => ControlEnabled ? "暂停控制" : "恢复控制";

    /// <summary>
    /// 鼠标是否位于远程桌面画面范围内。
    ///
    /// 为 true 时键盘按键才会转发到从站：鼠标停在画面里才表示"正在操作远程桌面"；
    /// 鼠标移开（去点工具栏、文本框等）后按键留在本地，避免误操作远端。
    /// </summary>
    public bool MouseOverScreen
    {
        get => _mouseOverScreen;
        private set
        {
            if (SetProperty(ref _mouseOverScreen, value))
            {
                NotifyCaptureState();
            }
        }
    }

    /// <summary>当前是否正在接管本机键盘（本机按键被吞掉并转发到从站）。</summary>
    public bool IsCapturing { get; private set; }

    /// <summary>接管状态说明：接管中，或未接管的具体原因。</summary>
    public string CaptureStatusText { get; private set; } = "键盘未接管：尚未初始化";

    /// <summary>
    /// 由窗口刷新键盘接管状态。
    ///
    /// "窗口是否为前台""焦点是否落在本机输入控件"这两项只有窗口自己知道，
    /// 由窗口在轮询时一并送进来，界面据此显示接管指示灯与原因。
    /// </summary>
    public void UpdateCaptureState(bool isForeground, bool localInputFocused)
    {
        var reason = KeyboardCapturePolicy.DescribeWhyNot(
            ControlEnabled,
            KeyboardExclusive,
            KeyboardExclusiveAvailable,
            isForeground,
            localInputFocused,
            MouseOverScreen);

        var capturing = reason is null;
        if (capturing != IsCapturing)
        {
            IsCapturing = capturing;
        }

        var text = capturing
            ? "本机键盘已屏蔽（移出画面可恢复），按键发往从站"
            : $"未接管：{reason}（按键留在本机）";
        if (text != CaptureStatusText)
        {
            CaptureStatusText = text;
        }

        OnPropertyChanged(nameof(IsCapturing));
        OnPropertyChanged(nameof(CaptureStatusText));
    }

    /// <summary>接管相关状态变化时统一刷新界面。</summary>
    private void NotifyCaptureState()
    {
        OnPropertyChanged(nameof(IsCapturing));
        OnPropertyChanged(nameof(CaptureStatusText));
    }

    /// <summary>
    /// 是否启用系统级键盘屏蔽。
    ///
    /// 开启后，鼠标位于远程桌面画面范围内时，本机的键盘输入会被系统级钩子拦截：
    /// 既不会作用到本机窗口（包括 Alt+Tab、Win 等系统快捷键），也不会误触发本机按钮；
    /// 按键只会转发给从站。
    ///
    /// 关闭时退回到窗口级转发（本机仍会收到按键，只是不会触发系统快捷键）。
    /// </summary>
    public bool KeyboardExclusive
    {
        get => _keyboardExclusive;
        set
        {
            if (SetProperty(ref _keyboardExclusive, value))
            {
                NotifyCaptureState();

                // 关闭屏蔽时，若此前有键被按下，必须补发抬起，否则远端会残留"按住不放"。
                if (!value)
                {
                    ReleaseHeldKeys();
                }
            }
        }
    }

    /// <summary>
    /// 系统级键盘屏蔽是否可用。
    ///
    /// 低级键盘钩子安装失败时（例如被安全软件拦截），退回到"只转发不屏蔽"模式，
    /// 并在界面上说明，避免用户以为本机键盘已经被屏蔽。
    /// </summary>
    public bool KeyboardExclusiveAvailable
    {
        get => _keyboardExclusiveAvailable;
        private set
        {
            if (SetProperty(ref _keyboardExclusiveAvailable, value))
            {
                NotifyCaptureState();
            }
        }
    }

    /// <summary>
    /// 是否启用剪贴板双向同步。
    ///
    /// 开启后：主站与从站之间的剪贴板内容互相同步——
    /// 文本、文件（文件会连内容一起传过去并在对端落地）以及位图、自定义格式等原始内容都支持。
    /// </summary>
    public bool ClipboardSyncEnabled
    {
        get => _clipboardSyncEnabled;
        set
        {
            if (SetProperty(ref _clipboardSyncEnabled, value))
            {
                OnPropertyChanged(nameof(ClipboardSyncHint));
                _ = ApplyClipboardSyncAsync(value);
            }
        }
    }

    /// <summary>剪贴板同步状态说明。</summary>
    public string ClipboardSyncHint => ClipboardSyncEnabled
        ? "剪贴板双向同步已开启"
        : "剪贴板同步已关闭";

    /// <summary>把剪贴板同步开关应用到当前会话（切换会话时需要重新下发）。</summary>
    private async Task ApplyClipboardSyncAsync(bool enabled)
    {
        try
        {
            await _server.SetClipboardSyncEnabledAsync(_slave, enabled).ConfigureAwait(false);
            _log.Info(enabled
                ? $"已开启与 {_slave.DisplayName} 的剪贴板同步。"
                : $"已关闭与 {_slave.DisplayName} 的剪贴板同步。");
        }
        catch (Exception ex)
        {
            _log.Warn($"设置与 {_slave.DisplayName} 的剪贴板同步失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 设置鼠标是否在画面范围内（由窗口在鼠标移动时调用）。
    /// </summary>
    public void SetMouseOverScreen(bool value) => MouseOverScreen = value;

    /// <summary>由窗口反馈系统级键盘钩子的安装结果。</summary>
    public void SetKeyboardExclusiveAvailable(bool available)
    {
        KeyboardExclusiveAvailable = available;

        if (!available)
        {
            // 装不上钩子就无法真正屏蔽本机键盘，直接把开关置回关闭，避免界面与实际不符。
            KeyboardExclusive = false;
        }
    }

    public ICommand CloseCommand { get; }

    public ICommand ToggleControlCommand { get; }

    /// <summary>切换画质档位（参数为档位序号）。</summary>
    public ICommand QualityCommand { get; }

    /// <summary>向从站发送文本（参数为文本内容）。</summary>
    public ICommand SendTextCommand { get; }

    /// <summary>由窗口在关闭时调用：关闭会话并解绑事件。</summary>
    public async Task ShutdownAsync()
    {
        _server.RemoteDesktopFrameReceived -= OnFrameReceived;
        _server.RemoteDesktopSessionChanged -= OnSessionChanged;
        StopDecodeLoop();

        // 关闭前释放仍按住的键，随后把输入队列排空再停循环。
        ReleaseHeldKeys();
        StopInputLoop();

        try
        {
            await _server.CloseRemoteDesktopAsync(_slave).ConfigureAwait(false);
        }
        catch
        {
            // 忽略关闭异常。
        }
    }

    /// <summary>开启会话并订阅画面事件。</summary>
    public async Task StartAsync()
    {
        StartInputLoop();
        StartDecodeLoop();
        _server.RemoteDesktopFrameReceived += OnFrameReceived;
        _server.RemoteDesktopSessionChanged += OnSessionChanged;

        // 开启过程中主站会先关闭同一从站的旧会话，此时不应提示"会话已结束"。
        _switchingSession = true;
        ushort? sessionId;
        try
        {
            sessionId = await _server.OpenRemoteDesktopAsync(_slave, _qualityIndex).ConfigureAwait(false);
        }
        finally
        {
            _switchingSession = false;
        }

        if (sessionId is null)
        {
            StatusText = "开启远程桌面失败：主站未启用远程桌面画面通道。";
            _log.Warn($"开启 {_slave.DisplayName} 的远程桌面失败。");
            return;
        }

        _sessionId = sessionId.Value;
        StatusText = "正在接收画面…";

        // 会话建立后再下发剪贴板同步开关：此时从站已经有会话号，能把内容关联到正确的会话。
        await ApplyClipboardSyncAsync(_clipboardSyncEnabled).ConfigureAwait(false);
    }

    private void StartDecodeLoop()
    {
        if (_decodeTask is not null)
        {
            return;
        }

        _decodeCts = new CancellationTokenSource();
        _decodeTask = Task.Run(() => DecodeLoopAsync(_decodeCts.Token), CancellationToken.None);
    }

    private void StopDecodeLoop()
    {
        var cts = _decodeCts;
        _decodeCts = null;
        _frameQueue.Writer.TryComplete();

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _decodeTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 忽略。
        }

        _decodeTask = null;
        cts?.Dispose();
        _decoder.Dispose();
        _h264Decoder?.Dispose();
        _h264Decoder = null;
    }

    /// <summary>收到一帧画面：只入队，解码/合成/光标绘制全部在后台线程完成。</summary>
    private void OnFrameReceived(ushort sessionId, SlaveConnection slave, int width, int height, byte[] payload)
    {
        // 用主站侧的权威会话号判断，避免本地副本尚未赋值时把首帧丢掉。
        if (sessionId != _server.GetRdSessionId(_slave) || !ReferenceEquals(slave, _slave))
        {
            return;
        }

        _frameQueue.Writer.TryWrite(new PendingFrame(sessionId, width, height, payload));
    }

    private async Task DecodeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var item = await _frameQueue.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                Bitmap? snapshot;
                long bytes;
                if (item.Payload.Length > 0 && item.Payload[0] == RdScreenFrameCodec.FormatH264)
                {
                    snapshot = DecodeVideoFrame(item.Payload, out bytes);
                }
                else
                {
                    snapshot = _decoder.Decode(item.Payload, out bytes);
                }

                if (snapshot is null)
                {
                    if (item.Payload.Length > 0 && item.Payload[0] == RdScreenFrameCodec.FormatH264
                        && ++_videoDecodeMiss == 30)
                    {
                        UiDispatcher.Post(() =>
                        {
                            StatusText = "视频流解码异常，请等待从站回退分块 JPEG 或重开远程桌面。";
                        });
                        _log.Warn($"解码 {_slave.DisplayName} 的 H.264 视频流连续无输出。");
                    }

                    continue;
                }

                _videoDecodeMiss = 0;

                BitmapSource? bitmap;
                try
                {
                    bitmap = ToBitmapSource(snapshot);
                }
                catch (Exception ex)
                {
                    UiDispatcher.Post(() =>
                    {
                        StatusText = $"画面解码失败：{ex.Message}";
                    });
                    _log.Warn($"解码 {_slave.DisplayName} 的远程桌面画面失败：{ex.Message}");
                    continue;
                }

                UiDispatcher.Post(() =>
                {
                    if (item.SessionId != _server.GetRdSessionId(_slave))
                    {
                        return;
                    }

                    Frame = bitmap;
                    _frameBytes = bytes;
                    UpdateFps();
                    InfoText = $"{item.Width}×{item.Height} · {_frameBytes / 1024.0:F0} KB/帧 · {_fps:F1} fps";
                    StatusText = "画面接收正常";
                });
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (ChannelClosedException)
        {
            // 正常停止。
        }
    }

    /// <summary>解码 H.264 视频帧，裁掉宏块对齐填充并绘制远端光标。</summary>
    private Bitmap? DecodeVideoFrame(byte[] payload, out long bytes)
    {
        bytes = payload.Length;
        if (!RdVideoFrameCodec.TryParse(payload, out var video) || video is null)
        {
            return null;
        }

        _h264Decoder ??= RdH264Decoder.IsSupported
            ? new RdH264Decoder()
            : null;
        if (_h264Decoder is null)
        {
            return null;
        }

        using var raw = _h264Decoder.Decode(video.Bitstream);
        if (raw is null || raw.Width < video.Width || raw.Height < video.Height)
        {
            return null;
        }

        var display = new Bitmap(Math.Max(1, video.Width), Math.Max(1, video.Height),
            System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        try
        {
            using (var graphics = System.Drawing.Graphics.FromImage(display))
            {
                graphics.DrawImage(raw, new System.Drawing.Rectangle(0, 0, display.Width, display.Height),
                    new System.Drawing.Rectangle(0, 0, display.Width, display.Height),
                    System.Drawing.GraphicsUnit.Pixel);
                if (video.HasCursor)
                {
                    var x = video.CursorX / 65535.0f * display.Width;
                    var y = video.CursorY / 65535.0f * display.Height;
                    RdFrameDecoder.DrawCursor(graphics, x, y);
                }
            }

            return display;
        }
        catch
        {
            display.Dispose();
            return null;
        }
    }

    /// <summary>把 GDI 位图转换为冻结的 WPF 位图；转换后立即释放 HBitmap 句柄。</summary>
    private static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        var handle = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(handle);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private readonly record struct PendingFrame(ushort SessionId, int Width, int Height, byte[] Payload);

    /// <summary>更新帧率统计（按实际到达间隔做指数平滑）。</summary>
    private void UpdateFps()
    {
        var now = _fpsClock.ElapsedMilliseconds;
        if (_lastFrameTicks != 0)
        {
            var interval = now - _lastFrameTicks;
            if (interval > 0)
            {
                var instant = 1000.0 / interval;
                _fps = _fps <= 0 ? instant : (_fps * 0.7 + instant * 0.3);
            }
        }

        _lastFrameTicks = now;
    }

    /// <summary>会话状态变化。</summary>
    private void OnSessionChanged(ushort sessionId, SlaveConnection slave, bool opened)
    {
        if (!ReferenceEquals(slave, _slave))
        {
            return;
        }

        if (opened)
        {
            _sessionId = sessionId;
            _decoder.Reset();
            return;
        }

        _decoder.Reset();

        // 切换画质时会先关旧会话再开新会话，此时不应提示"会话已结束"。
        if (_switchingSession)
        {
            return;
        }

        UiDispatcher.Post(() =>
        {
            if (sessionId == _sessionId)
            {
                StatusText = "远程桌面会话已结束。";
            }
        });
    }

    /// <summary>切换是否转发本地操作。</summary>
    private void ToggleControl()
    {
        ControlEnabled = !ControlEnabled;

        // 暂停控制时释放仍按住的键，否则远端会残留"按住不放"的状态。
        if (!ControlEnabled)
        {
            ReleaseHeldKeys();
        }

        StatusText = ControlEnabled ? "画面接收正常" : "已暂停控制（画面仍在接收）";
    }

    /// <summary>切换画质档位：重新开启会话即可让从站按新参数推流。</summary>
    private async void ChangeQuality(object? parameter)
    {
        var index = parameter switch
        {
            int value => value,
            string text when int.TryParse(text, out var parsed) => parsed,
            _ => -1
        };

        if (index < 0 || index >= QualityNames.Count || index == _qualityIndex)
        {
            return;
        }

        _qualityIndex = index;
        OnPropertyChanged(nameof(QualityIndex));

        // 自动档位没有对应的固定预设，直接用下拉项名称显示。
        StatusText = $"正在切换到「{QualityNames[index]}」画质…";

        // 会话重建：期间旧会话的关闭事件不应提示"会话已结束"。
        _switchingSession = true;
        try
        {
            var sessionId = await _server.OpenRemoteDesktopAsync(_slave, index).ConfigureAwait(false);
            if (sessionId is null)
            {
                StatusText = "切换画质失败。";
                return;
            }

            _sessionId = sessionId.Value;
        }
        finally
        {
            _switchingSession = false;
        }

        // 会话重建后剪贴板同步要重新下发：新会话的会话号与旧的不同。
        await ApplyClipboardSyncAsync(_clipboardSyncEnabled).ConfigureAwait(false);
    }

    /// <summary>向从站发送一段文本。</summary>
    private void SendText(object? parameter)
    {
        var text = parameter as string;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        EnqueueInput(RdInputEvent.TextEvent(text));
    }

    /// <summary>转发一个鼠标/键盘事件到从站。</summary>
    public void Forward(RdInputEvent input)
    {
        if (!ControlEnabled)
        {
            return;
        }

        EnqueueInput(input);
    }

    private void StartInputLoop()
    {
        if (_inputTask is not null)
        {
            return;
        }

        _inputStopping = false;
        _inputCts = new CancellationTokenSource();
        _inputTask = Task.Run(() => InputLoopAsync(_inputCts.Token), CancellationToken.None);
    }

    private void StopInputLoop()
    {
        _inputStopping = true;
        _inputSignal.Release();

        try
        {
            _inputTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略。
        }

        _inputTask = null;
        _inputCts?.Dispose();
        _inputCts = null;
        _inputSignal.Dispose();
    }

    private void EnqueueInput(RdInputEvent input)
    {
        if (_inputStopping)
        {
            return;
        }

        lock (_inputGate)
        {
            // 连续鼠标移动只保留最新位置：旧坐标已无意义，合并后显著降低 TCP 帧数。
            if (input.Type == RdInputTypes.Move && _inputQueue.Last is { Value.Type: RdInputTypes.Move } last)
            {
                last.Value = input;
            }
            else
            {
                _inputQueue.AddLast(input);
            }
        }

        try
        {
            _inputSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // 窗口正在关闭。
        }
    }

    private async Task InputLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _inputSignal.WaitAsync(cancellationToken).ConfigureAwait(false);

                // 鼠标移动给 6ms 合并窗口；按键/点击不等待，保持操作即时响应。
                var trailingMove = false;
                lock (_inputGate)
                {
                    trailingMove = _inputQueue.Last?.Value.Type == RdInputTypes.Move;
                }

                if (trailingMove && !_inputStopping)
                {
                    await Task.Delay(6, cancellationToken).ConfigureAwait(false);
                }

                List<RdInputEvent> batch;
                lock (_inputGate)
                {
                    batch = new List<RdInputEvent>(_inputQueue);
                    _inputQueue.Clear();
                }

                // 消费唤醒信号，避免循环空转。
                while (_inputSignal.Wait(0))
                {
                }

                foreach (var input in batch)
                {
                    await _server.SendRemoteDesktopInputAsync(_slave, input, cancellationToken).ConfigureAwait(false);
                }

                if (_inputStopping)
                {
                    lock (_inputGate)
                    {
                        if (_inputQueue.Count == 0)
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (ObjectDisposedException)
        {
            // 正常停止。
        }
    }

    /// <summary>
    /// 转发一次按键按下，并记录该键。
    ///
    /// 记录是为了处理"按下时鼠标在画面内、抬起时鼠标已移出"的场景：
    /// 若抬起事件被丢弃，远端会一直认为该键处于按下状态（例如 Ctrl 卡住不放）。
    /// </summary>
    public void ForwardKeyDown(int virtualKey, bool extended)
    {
        if (!ControlEnabled)
        {
            return;
        }

        _heldKeys[virtualKey] = extended;
        EnqueueInput(RdInputEvent.KeyEvent(virtualKey, true, extended));
    }

    /// <summary>
    /// 转发一次按键抬起。
    ///
    /// 只要该键此前按下并已转发，抬起事件就必须补发——即使此刻鼠标已移出画面，
    /// 否则远端会残留一个"按住不放"的键。
    /// </summary>
    /// <returns>是否实际转发了抬起事件。</returns>
    public bool ForwardKeyUp(int virtualKey, bool extended)
    {
        if (!_heldKeys.Remove(virtualKey, out var wasExtended))
        {
            // 该键的按下事件没有转发过（可能按下时鼠标不在画面内），抬起也无需转发。
            return false;
        }

        // 抬起必须沿用按下时的扩展标志，保证远端释放的是同一个键。
        EnqueueInput(RdInputEvent.KeyEvent(virtualKey, false, wasExtended || extended));
        return true;
    }

    /// <summary>释放所有仍被按住的键（会话关闭或控制暂停时调用，避免远端卡键）。</summary>
    public void ReleaseHeldKeys()
    {
        if (_heldKeys.Count == 0)
        {
            return;
        }

        foreach (var (virtualKey, extended) in _heldKeys)
        {
            EnqueueInput(RdInputEvent.KeyEvent(virtualKey, false, extended));
        }

        _heldKeys.Clear();
    }

    /// <summary>窗口关闭。</summary>
    private void Close()
    {
        _ = ShutdownAsync();
    }

    /// <summary>
    /// 处理拖入的文件/文件夹：逐个传送到从站。
    /// 复用既有的单文件/文件夹传输通道，因此拖放传的是真实文件，不是屏幕上的模拟操作。
    ///
    /// dropX/dropY 是画面上的落点归一化坐标（-1 表示无有效落点）：
    /// 从站据此探测落点位置上的窗口当前打开的目录，文件落进去；
    /// 探测不到则回退到从站的接收目录。
    /// </summary>
    public async Task HandleDropAsync(IEnumerable<string> paths, double dropX = -1, double dropY = -1)
    {
        if (_dropInProgress)
        {
            StatusText = "已有文件正在传送，请稍候。";
            return;
        }

        var items = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (items.Count == 0)
        {
            return;
        }

        _dropInProgress = true;
        var succeeded = 0;
        var failed = 0;

        // 先解析落点目录：解析成功时，本次所有条目都落到该目录。
        var dropDirectory = string.Empty;
        if (dropX >= 0 && dropY >= 0)
        {
            try
            {
                dropDirectory = await _server.ResolveDropDirectory(_slave, dropX, dropY).ConfigureAwait(true);
                if (!string.IsNullOrEmpty(dropDirectory))
                {
                    StatusText = $"落点目录：{dropDirectory}";
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"解析拖放落点目录失败，将落到接收目录：{ex.Message}");
            }
        }

        try
        {
            foreach (var path in items)
            {
                var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(name))
                {
                    name = path;
                }

                try
                {
                    StatusText = $"正在传送 {name}…";
                    var (ok, message) = await TransferAsync(path, name, dropDirectory).ConfigureAwait(true);
                    if (ok)
                    {
                        succeeded++;
                        StatusText = $"已传送 {name}";
                    }
                    else
                    {
                        failed++;
                        StatusText = $"传送 {name} 失败：{message}";
                        _log.Warn($"拖放传送 {name} 到 {_slave.DisplayName} 失败：{message}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    StatusText = $"传送 {name} 失败：{ex.Message}";
                    _log.Warn($"拖放传送 {name} 到 {_slave.DisplayName} 失败：{ex.Message}");
                }
            }
        }
        finally
        {
            _dropInProgress = false;
        }

        StatusText = failed == 0
            ? $"已传送 {succeeded} 个项目到 {_slave.DisplayName}"
            : $"传送完成：成功 {succeeded} 个，失败 {failed} 个";
    }

    /// <summary>
    /// 把一个文件或文件夹传到从站。
    /// targetDirectory 非空时落到该目录（拖放落点目录），否则用从站的默认接收目录。
    /// </summary>
    private async Task<(bool Ok, string Message)> TransferAsync(string path, string name, string? targetDirectory)
    {
        if (Directory.Exists(path))
        {
            return await _slave.SendFolderAsync(path, name, targetDirectory, null, CancellationToken.None).ConfigureAwait(false);
        }

        if (!File.Exists(path))
        {
            return (false, "源文件不存在。");
        }

        var info = new FileInfo(path);
        var sha = await ComputeSha256Async(path).ConfigureAwait(false);

        var request = new SingleFileRequest(path, name, targetDirectory, info.Length, sha);
        return await _slave.SendSingleFileAsync(request, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
