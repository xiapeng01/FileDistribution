using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FileDistribution.Core.Input;
using FileDistribution.Core.Remote;
using FileDistribution.ViewModels;

namespace FileDistribution.Views;

/// <summary>
/// 远程桌面窗口：显示从站画面，并把本机的鼠标键盘操作按归一化坐标转发给从站。
/// </summary>
public partial class RemoteDesktopWindow : Window
{
    private const int WmMouseMove = 0x0200;

    /// <summary>鼠标离开窗口时由系统投递的消息。</summary>
    private const int WmMouseLeave = 0x02A3;

    /// <summary><c>TrackMouseEvent</c> 的 <c>TME_LEAVE</c> 标志：订阅"鼠标离开窗口"通知。</summary>
    private const int TmeLeave = 0x00000002;

    /// <summary>鼠标捕获状态的兜底刷新间隔（毫秒）。</summary>
    private const int MousePollIntervalMs = 250;

    private readonly RemoteDesktopViewModel _viewModel;

    /// <summary>
    /// 系统级低级键盘钩子。
    ///
    /// 用于"键盘转发到从站的同时屏蔽本机输入"：
    /// 低级钩子运行在按键进入消息队列之前，被吞掉的按键既不会到达本窗口，
    /// 也不会触发系统快捷键（Alt+Tab、Win、Ctrl+Esc 等由外壳直接处理，不经过窗口消息循环）。
    /// </summary>
    private readonly LowLevelKeyboardHook _keyboardHook = new();

    /// <summary>
    /// 已被本窗口吞掉的"按下"对应的虚拟键码。
    ///
    /// 用于按下/抬起配对：按下被吞掉后，抬起也必须一并吞掉并转发给从站，
    /// 否则本机会收到一个"孤立"的抬起（修饰键会卡住），远端也会残留按住状态。
    /// </summary>
    private readonly HashSet<int> _swallowedKeys = new();

    /// <summary>
    /// 兜底轮询：定期按实时位置刷新鼠标捕获状态。
    ///
    /// 事件驱动总会漏掉一些情况（鼠标移出窗口后不再有 WM_MOUSEMOVE、
    /// 窗口失焦时光标位置变化等），而键盘转发的正确性依赖这个状态，
    /// 因此用低频轮询兜底，确保状态不会滞留。
    /// </summary>
    private readonly DispatcherTimer _mousePollTimer;

    /// <summary>
    /// 最近一次鼠标移动的屏幕坐标（物理像素）。
    /// 由 <c>WM_MOUSEMOVE</c> 消息更新，是判定"鼠标是否在画面内"的权威依据。
    /// 为 null 表示尚未收到过鼠标消息。
    /// </summary>
    private Point? _lastMouseScreenPoint;

    /// <summary>鼠标是否还在本窗口内（由 WM_MOUSELEAVE 置否）。</summary>
    private bool _mouseInsideWindow = true;

    /// <summary>本窗口的窗口句柄（用于判断本窗口是否为前台窗口）。</summary>
    private IntPtr _windowHandle;

    /// <summary>
    /// 钩子重装间隔。
    ///
    /// WH_KEYBOARD_LL 钩子若因回调超时（UI 线程繁忙超过 1 秒）被系统摘除，
    /// 不会自动恢复，而且句柄仍然"有效"——不重装就会一直失去屏蔽能力，
    /// 表现为"用着用着 Alt+Tab 突然就不生效了"。
    /// </summary>
    private static readonly TimeSpan HookReinstallInterval = TimeSpan.FromSeconds(15);

    /// <summary>钩子最近一次成功安装的时刻。</summary>
    private DateTime _lastHookInstallUtc = DateTime.MinValue;

    public RemoteDesktopWindow(RemoteDesktopViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        _mousePollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(MousePollIntervalMs)
        };

        _mousePollTimer.Tick += OnMousePollTick;

        InitializeComponent();

        // 画面区域独占鼠标：否则 WPF 控件会先吃掉事件。
        ScreenImage.MouseMove += OnScreenMouseMove;
        ScreenImage.MouseLeftButtonDown += OnScreenMouseDown;
        ScreenImage.MouseLeftButtonUp += OnScreenMouseUp;
        ScreenImage.MouseRightButtonDown += OnScreenMouseDown;
        ScreenImage.MouseRightButtonUp += OnScreenMouseUp;
        ScreenImage.MouseWheel += OnScreenMouseWheel;
        ScreenImage.MouseDown += OnScreenMouseDown;
        ScreenImage.MouseUp += OnScreenMouseUp;

        // 底层鼠标消息：跟踪"鼠标是否在画面范围内"。
        // 画面控件的 MouseMove 只在命中画面时触发，鼠标移出后状态就再也更新不到，
        // 键盘转发会一直卡在"已捕获"。WM_MOUSEMOVE 是 Win32 层的消息，
        // 只要鼠标在本窗口内移动就一定会到达，与命中测试无关。
        SourceInitialized += OnSourceInitialized;

        // 拖放：把文件/文件夹拖到画面上即传送到从站。
        ScreenImage.AllowDrop = true;
        ScreenImage.DragOver += OnScreenDragOver;
        ScreenImage.DragLeave += OnScreenDragLeave;
        ScreenImage.Drop += OnScreenDrop;

        Loaded += OnLoaded;
        Closed += OnClosed;

        // 窗口级键盘监听：画面控件本身不接收键盘焦点，事件要挂在窗口上。
        PreviewKeyDown += OnWindowKeyDown;
        PreviewKeyUp += OnWindowKeyUp;

        // 本机输入控件的焦点判定改为按当前键盘焦点实时查询（见 IsLocalInputFocused），
        // 不再逐个控件注册 GotFocus/LostFocus——漏掉的控件会导致按键被误吞。

        // 键盘屏蔽开关变化时需要安装/卸载系统级钩子。
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>把 WPF 键值换算为 Win32 虚拟键码（从站按虚拟键码注入）。</summary>
    private static int ToVirtualKey(Key key) => KeyInterop.VirtualKeyFromKey(key);

    /// <summary>
    /// 功能键、方向键等在远端需要扩展标志。
    ///
    /// 与系统级钩子共用 <see cref="ExtendedKeys.IsExtended"/> 判定，
    /// 保证同一个物理按键无论走钩子还是走 WPF 事件，给从站的扩展标志都一致。
    /// </summary>
    private static bool NeedsExtendedKey(Key key) => ExtendedKeys.IsExtended(KeyInterop.VirtualKeyFromKey(key));

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (!ShouldForwardKeyboard(e))
        {
            return;
        }

        var key = ToVirtualKey(e.Key);
        if (key == 0)
        {
            return;
        }

        _viewModel.ForwardKeyDown(key, NeedsExtendedKey(e.Key));
        e.Handled = true;
    }

    private void OnWindowKeyUp(object sender, KeyEventArgs e)
    {
        var key = ToVirtualKey(e.Key);
        if (key == 0)
        {
            return;
        }

        // 抬起事件不看鼠标位置：只要按下时转发过，抬起就必须补发，
        // 否则远端会残留一个"按住不放"的键（例如 Ctrl 卡住）。
        if (_viewModel.ForwardKeyUp(key, NeedsExtendedKey(e.Key)))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// 判断当前按键是否应转发到从站。
    ///
    /// 条件：
    /// 1. 正在控制从站——暂停控制时按键留给本地；
    /// 2. 焦点不在本地文本框——否则会把字符重复送到远端；
    /// 3. 鼠标位于远程桌面画面范围内——鼠标停在画面里才表示正在操作远程桌面。
    ///    鼠标移出去（例如去点工具栏、输入框）后按键留在本地，避免误操作远端。
    ///
    /// 注意：这里用的是 <see cref="RemoteDesktopViewModel.MouseOverScreen"/>，
    /// 与系统级钩子的判定条件完全一致——两者共用同一个数据源，
    /// 不会出现"钩子转发了一次、WPF 又转发一次"的双发。
    /// </summary>
    private bool ShouldForwardKeyboard(KeyEventArgs e)
    {
        if (!_viewModel.ControlEnabled)
        {
            return false;
        }

        if (e.OriginalSource is System.Windows.Controls.TextBox)
        {
            return false;
        }

        return _viewModel.MouseOverScreen;
    }

    #region 系统级键盘屏蔽

    /// <summary>
    /// 系统级钩子的按键过滤器：返回 true 表示吞掉该按键。
    ///
    /// 判定条件全部满足时，按键只会发给从站，本机既收不到按键、
    /// 也不会触发 Alt+Tab / Win 这类系统快捷键：
    /// 1. 正在控制从站（未暂停）；
    /// 2. 本窗口是前台窗口——否则会吞掉用户在别的程序里的输入；
    /// 3. 焦点不在本机的输入控件上（文本框、下拉框等）；
    /// 4. 鼠标位于远程桌面画面范围内。
    /// </summary>
    private bool OnKeyboardFilter(LowLevelKeyEvent e)
    {
        try
        {
            if (e.IsKeyDown)
            {
                if (!ShouldCaptureLocalKeyboard())
                {
                    return false;
                }

                _swallowedKeys.Add(e.VirtualKey);
                _viewModel.ForwardKeyDown(e.VirtualKey, e.IsExtended);
                return true;
            }

            // 抬起事件必须与被吞掉的按下配对：否则本机会收到一个"孤立"的抬起
            //（修饰键会卡住），远端也会残留按住状态。
            if (!_swallowedKeys.Remove(e.VirtualKey))
            {
                return false;
            }

            _viewModel.ForwardKeyUp(e.VirtualKey, e.IsExtended);
            return true;
        }
        catch
        {
            // 钩子回调里绝不能抛异常，否则会影响整个输入系统。
            return false;
        }
    }

    /// <summary>判断该"按下"按键是否应由本窗口接管（转发到从站并屏蔽本机输入）。</summary>
    private bool ShouldCaptureLocalKeyboard()
    {
        // 判定条件集中到策略类，界面显示的"为什么没接管"与实际行为用的是同一套条件。
        return KeyboardCapturePolicy.ShouldCapture(
            _viewModel.ControlEnabled,
            _viewModel.KeyboardExclusive,
            _viewModel.KeyboardExclusiveAvailable,
            IsForegroundWindow(),
            IsLocalInputFocused(),
            _viewModel.MouseOverScreen);
    }

    /// <summary>按需安装/卸载系统级键盘钩子。</summary>
    private void ApplyKeyboardHook()
    {
        if (_viewModel.KeyboardExclusive)
        {
            if (_keyboardHook.IsInstalled)
            {
                return;
            }

            InstallKeyboardHook();
        }
        else
        {
            _keyboardHook.Uninstall();
            _keyboardHook.Filter = null;
            _swallowedKeys.Clear();
        }
    }

    /// <summary>安装系统级键盘钩子；失败时把开关置回关闭并提示用户。</summary>
    private void InstallKeyboardHook()
    {
        _keyboardHook.Filter = OnKeyboardFilter;
        if (!_keyboardHook.Install())
        {
            _keyboardHook.Filter = null;
            _viewModel.SetKeyboardExclusiveAvailable(false);
            return;
        }

        _lastHookInstallUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// 重装系统级键盘钩子。
    ///
    /// 钩子被系统摘除后句柄仍显示有效，必须重装才能恢复屏蔽能力。
    /// 重装会打断按下/抬起的配对关系，因此先把远端仍按住的键释放掉，避免远端卡键。
    /// </summary>
    private void ReinstallKeyboardHook()
    {
        _viewModel.ReleaseHeldKeys();
        _swallowedKeys.Clear();

        _keyboardHook.Uninstall();
        InstallKeyboardHook();
    }

    /// <summary>焦点是否落在本机的输入控件上（此时按键归本机所有）。</summary>
    private static bool IsLocalInputFocused()
        => LocalInputFocus.IsLocalInputElement(Keyboard.FocusedElement);

    /// <summary>本窗口是否是当前的前台窗口（唯一能接收键盘输入的窗口）。</summary>
    private bool IsForegroundWindow()
        => _windowHandle != IntPtr.Zero && GetForegroundWindow() == _windowHandle;

    /// <summary>视图模型属性变化（用于响应键盘屏蔽开关）。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteDesktopViewModel.KeyboardExclusive))
        {
            ApplyKeyboardHook();
        }
    }

    #endregion
    /// <summary>
    /// 鼠标当前是否落在远程桌面画面范围内。
    ///
    /// 复用与鼠标点击完全相同的换算逻辑，保证键盘与鼠标的"画面范围"始终一致
    /// （包括 <c>Stretch="Uniform"</c> 造成的上下留白——留白处点击本就不转发）。
    ///
    /// 光标位置优先取自最近一次 <c>WM_MOUSEMOVE</c> 消息携带的屏幕坐标——
    /// 那是系统给出的权威值；没有消息时退回 <c>GetCursorPos</c>。
    /// </summary>
    private bool IsMouseOverScreen()
    {
        // 鼠标已离开本窗口：肯定不在画面范围内。
        if (!_mouseInsideWindow)
        {
            return false;
        }

        var point = _lastMouseScreenPoint ?? GetCursorScreenPoint();
        if (point is null)
        {
            return false;
        }

        return IsMouseOverScreenAt(point.Value);
    }

    /// <summary>
    /// 判断指定屏幕坐标（物理像素）是否落在远程桌面画面范围内。
    /// </summary>
    private bool IsMouseOverScreenAt(Point screenPoint)
    {
        var image = ScreenImage;
        if (image.ActualWidth <= 0 || image.ActualHeight <= 0)
        {
            return false;
        }

        // 物理像素 → 画面控件的相对坐标（DIP）。
        var local = image.PointFromScreen(screenPoint);

        return TryGetNormalizedPosition(local, out _, out _);
    }

    /// <summary>取当前光标的屏幕坐标（物理像素）；取不到时返回 null。</summary>
    private static Point? GetCursorScreenPoint()
    {
        if (GetCursorPos(out var cursor))
        {
            return new Point(cursor.X, cursor.Y);
        }

        return null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 启动兜底轮询：鼠标捕获状态不能只靠事件驱动，否则会滞留。
        _mousePollTimer.Start();

        // 窗口句柄就绪后安装系统级键盘钩子（若开启了键盘屏蔽）。
        ApplyKeyboardHook();

        await _viewModel.StartAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _mousePollTimer.Stop();
        _mousePollTimer.Tick -= OnMousePollTick;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        // 必须卸载系统级键盘钩子：否则窗口关闭后仍会拦截整台机器的键盘输入。
        _keyboardHook.Uninstall();
        _keyboardHook.Filter = null;
        _swallowedKeys.Clear();

        // 移除 Win32 消息钩子，避免持有窗口实例。
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.RemoveHook(OnWindowMessage);
        }

        _viewModel.ShutdownAsync().GetAwaiter().GetResult();
    }

    /// <summary>把控件坐标换算为 0..1 的归一化坐标（相对画面实际显示区域）。</summary>
    private bool TryGetNormalizedPosition(Point position, out double x, out double y)
    {
        x = 0;
        y = 0;

        var image = ScreenImage;
        var width = image.ActualWidth;
        var height = image.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        // Stretch="Uniform" 会保持比例并居中，必须按实际显示区域换算，否则点击位置会偏。
        var source = image.Source;
        var sourceWidth = source is not null ? source.Width : width;
        var sourceHeight = source is not null ? source.Height : height;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return false;
        }

        var scale = Math.Min(width / sourceWidth, height / sourceHeight);
        var displayWidth = sourceWidth * scale;
        var displayHeight = sourceHeight * scale;
        var offsetX = (width - displayWidth) / 2.0;
        var offsetY = (height - displayHeight) / 2.0;

        var local = position;
        var px = (local.X - offsetX) / Math.Max(1.0, displayWidth);
        var py = (local.Y - offsetY) / Math.Max(1.0, displayHeight);

        // 落在画面之外（例如留白处）时不转发。
        if (px < 0 || px > 1 || py < 0 || py > 1)
        {
            return false;
        }

        x = px;
        y = py;
        return true;
    }

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
        {
            _viewModel.Forward(RdInputEvent.Move(x, y));
        }
    }

    /// <summary>
    /// 兜底轮询：按实时位置刷新鼠标捕获状态。
    ///
    /// 事件驱动总会漏掉一些情况——鼠标移出窗口后不再有 WM_MOUSEMOVE，
    /// 窗口失焦时光标位置变化也不再有消息。而键盘转发的正确性完全依赖这个状态，
    /// 因此用低频轮询兜底，确保状态不会滞留。
    /// </summary>
    private void OnMousePollTick(object? sender, EventArgs e)
    {
        _viewModel.SetMouseOverScreen(IsMouseOverScreen());

        // 刷新接管状态：窗口是否为前台、焦点是否落在本机输入控件只有窗口知道，
        // 界面据此显示接管指示灯与"为什么没接管"的原因。
        _viewModel.UpdateCaptureState(IsForegroundWindow(), IsLocalInputFocused());

        // 钩子可能被系统摘除而句柄仍显示有效，定期重装以恢复屏蔽能力。
        if (_viewModel.KeyboardExclusive && _keyboardHook.IsInstalled &&
            DateTime.UtcNow - _lastHookInstallUtc >= HookReinstallInterval)
        {
            ReinstallKeyboardHook();
        }
    }

    /// <summary>
    /// 挂接 Win32 鼠标消息钩子，用于跟踪鼠标是否在画面范围内。
    /// </summary>
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var source = PresentationSource.FromVisual(this) as HwndSource;
        if (source is not null)
        {
            source.AddHook(OnWindowMessage);
            _windowHandle = source.Handle;
        }
    }

    /// <summary>
    /// 拦截窗口消息：收到 <c>WM_MOUSEMOVE</c> 时刷新鼠标捕获状态，
    /// 收到 <c>WM_MOUSELEAVE</c> 时标记鼠标已离开本窗口。
    ///
    /// <c>WM_MOUSEMOVE</c> 的 <c>lParam</c> 携带光标的**客户区坐标**（相对窗口客户区原点），
    /// 必须先经 <c>ClientToScreen</c> 换算成屏幕坐标，
    /// 才能与画面控件的屏幕坐标体系对齐——否则"鼠标是否在画面内"的判定会整体偏移一个窗口位置，
    /// 直接导致键盘转发与本机屏蔽在错误的位置生效。
    ///
    /// 鼠标移出本窗口后不再有 <c>WM_MOUSEMOVE</c>，此时由 <c>WM_MOUSELEAVE</c> 判定，
    /// 否则键盘会一直被误判为"仍在画面内"，把本机输入也一起吞掉。
    /// </summary>
    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseMove)
        {
            // lParam 低 16 位是 X，高 16 位是 Y（客户区坐标，可能为负）。
            var x = (short)(lParam.ToInt64() & 0xFFFF);
            var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

            // 客户区坐标 → 屏幕坐标。
            var native = new NativePoint { X = x, Y = y };
            if (!ClientToScreen(hwnd, ref native))
            {
                var fallback = GetCursorScreenPoint();
                if (fallback is not null)
                {
                    native = new NativePoint { X = (int)fallback.Value.X, Y = (int)fallback.Value.Y };
                }
            }

            var screenPoint = new Point(native.X, native.Y);

            _lastMouseScreenPoint = screenPoint;
            _mouseInsideWindow = true;
            _viewModel.SetMouseOverScreen(IsMouseOverScreenAt(screenPoint));

            // 订阅"鼠标离开本窗口"的通知（一次性，需在每次移动后重新订阅）。
            TrackLeave();
        }
        else if (msg == WmMouseLeave)
        {
            _mouseInsideWindow = false;
            _lastMouseScreenPoint = null;
            _viewModel.SetMouseOverScreen(false);
        }

        return IntPtr.Zero;
    }

    /// <summary>订阅 WM_MOUSELEAVE（鼠标离开窗口时收到通知）。</summary>
    private void TrackLeave()
    {
        var args = new TrackMouseEventArgs
        {
            Size = Marshal.SizeOf<TrackMouseEventArgs>(),
            Flags = TmeLeave,
            TrackWindow = _windowHandle,
            HoverTime = 0
        };

        TrackMouseEvent(ref args);
    }

    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        var button = e.ChangedButton switch
        {
            MouseButton.Right => RdMouseButtons.Right,
            MouseButton.Middle => RdMouseButtons.Middle,
            _ => RdMouseButtons.Left
        };

        _viewModel.Forward(RdInputEvent.MouseButton(button, true, x, y));
        e.Handled = true;
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        var button = e.ChangedButton switch
        {
            MouseButton.Right => RdMouseButtons.Right,
            MouseButton.Middle => RdMouseButtons.Middle,
            _ => RdMouseButtons.Left
        };

        _viewModel.Forward(RdInputEvent.MouseButton(button, false, x, y));
        e.Handled = true;
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        _viewModel.Forward(RdInputEvent.WheelEvent(e.Delta > 0 ? 1 : -1, x, y));
        e.Handled = true;
    }

    private void OnSendTextClick(object sender, RoutedEventArgs e)
    {
        SendText();
    }

    private void OnScreenDragOver(object sender, DragEventArgs e)
    {
        var paths = GetDroppedPaths(e.Data);
        e.Effects = paths.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = paths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private async void OnScreenDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        var paths = GetDroppedPaths(e.Data);
        e.Handled = true;
        if (paths.Count == 0)
        {
            return;
        }

        // 记录落点位置：从站据此探测"画面上这个位置"对应的目录，文件落进去。
        // 落点在画面之外时按默认落点处理（坐标传 -1）。
        var dropX = -1.0;
        var dropY = -1.0;
        if (TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
        {
            dropX = x;
            dropY = y;
        }

        await _viewModel.HandleDropAsync(paths, dropX, dropY);
    }

    private void OnScreenDragLeave(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>取拖入的文件/文件夹路径。</summary>
    private static List<string> GetDroppedPaths(IDataObject data)
    {
        var result = new List<string>();
        if (!data.GetDataPresent(DataFormats.FileDrop))
        {
            return result;
        }

        if (data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            result.AddRange(paths);
        }

        return result;
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QualityCombo.SelectedIndex < 0)
        {
            return;
        }

        _viewModel.QualityCommand.Execute(QualityCombo.SelectedIndex);
    }

    private void OnTextInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SendText();
            e.Handled = true;
        }
    }

    private void SendText()
    {
        var text = RemoteTextInput.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _viewModel.SendTextCommand.Execute(text);
        RemoteTextInput.Clear();
    }

    /// <summary>光标位置（物理像素）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// Win32 的 <c>POINT</c> 结构（两个 32 位整数）。
    ///
    /// 不能用 WPF 的 <see cref="Point"/>（两个 double，16 字节）代替——
    /// 大小不匹配会导致封送错误，坐标被读成乱码。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    /// <summary>TrackMouseEvent 参数。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventArgs
    {
        public int Size;
        public int Flags;
        public IntPtr TrackWindow;
        public int HoverTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventArgs args);
}
