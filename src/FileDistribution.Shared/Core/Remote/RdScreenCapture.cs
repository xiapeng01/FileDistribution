using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FileDistribution.Core.Remote;

/// <summary>采集到的一帧画面（v2 分块增量格式，兼容老版本整帧 JPEG）。</summary>
public sealed class RdCapturedFrame
{
    public RdCapturedFrame(byte[] payload, int width, int height, byte format, int dirtyTiles)
    {
        Payload = payload;
        Width = width;
        Height = height;
        Format = format;
        DirtyTiles = dirtyTiles;
    }

    /// <summary>编码后的帧负载（分块增量帧或整帧 JPEG）。</summary>
    public byte[] Payload { get; }

    /// <summary>画面宽度（像素，缩放后的尺寸）。</summary>
    public int Width { get; }

    /// <summary>画面高度（像素，缩放后的尺寸）。</summary>
    public int Height { get; }

    /// <summary>负载格式版本（见 <see cref="RdScreenFrameCodec"/>）。</summary>
    public byte Format { get; }

    /// <summary>本帧携带的脏分块数量（0 表示仅光标变化）。</summary>
    public int DirtyTiles { get; }
}

/// <summary>
/// 桌面画面采集器（从站侧）：抓取整个虚拟桌面，按缩放比例缩小后做分块脏检测，
/// 仅对变化的 256×256 分块做 JPEG 编码，并附带远端光标归一化坐标。
///
/// 注意：
/// 1. 必须使用整个虚拟桌面（多显示器）而非单个屏幕，否则跨屏操作会错位；
/// 2. 抓屏依赖 GDI 的桌面 DC，会话被锁定（UAC 安全桌面）时抓到的是黑屏；
/// 3. 与早期"整帧重编码"相比，静止/局部变化场景下编码与带宽开销显著下降；
/// 4. 画面和光标都没变化时返回 null，调用方跳过这一帧。
/// </summary>
public sealed class RdScreenCapture : IDisposable
{
    /// <summary>分块边长（缩放后像素）。180p/1080p/4K 下分块数分别为 4×3、8×5、15×9，头部开销很小。</summary>
    public const int TileSize = 256;

    /// <summary>即使画面完全静止，也按这个间隔强制发一帧关键帧，便于新接入的主站立刻拿到完整画面。</summary>
    private const long ForceKeyFrameMs = 2000;

    private readonly object _sync = new();

    /// <summary>JPEG 编码器在整个进程里只查一次，避免每帧遍历 GetImageEncoders()。</summary>
    private static readonly ImageCodecInfo? JpegCodec = FindJpegCodec();

    private Bitmap? _full;
    private Bitmap? _scaled;
    private Bitmap? _tile;
    private MemoryStream? _jpegBuffer;

    /// <summary>当前帧与上一帧的像素缓冲（32bppRGB，含 stride 对齐），用于逐分块比对。</summary>
    private byte[]? _currentPixels;
    private byte[]? _previousPixels;
    private int _stride;

    private RdQualityPreset? _lastPreset;
    private Rectangle _lastBounds;
    private long _lastSentTicks;
    private double _lastCursorX = -1;
    private double _lastCursorY = -1;
    private bool _hasPrevious;
    private bool _disposed;

    /// <summary>
    /// 抓取一帧画面。返回 null 表示本次没有需要发送的画面（采集失败或画面/光标均未变化），
    /// 调用方应跳过这一帧。
    /// </summary>
    public RdCapturedFrame? Capture(RdQualityPreset preset)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            try
            {
                if (!CaptureSource(preset, out var bounds, out var source, out var cursorX, out var cursorY))
                {
                    return null;
                }
                var cursorChanged = cursorX != _lastCursorX || cursorY != _lastCursorY;
                var now = Environment.TickCount64;
                var keyFrame = !_hasPrevious
                               || now - _lastSentTicks >= ForceKeyFrameMs
                               || _lastPreset != preset
                               || _lastBounds != bounds;

                var cols = (source.Width + TileSize - 1) / TileSize;
                var rows = (source.Height + TileSize - 1) / TileSize;
                var dirty = new List<(int Index, byte[] Jpeg)>();

                if (_currentPixels is not null && _previousPixels is not null)
                {
                    for (var row = 0; row < rows; row++)
                    {
                        var y0 = row * TileSize;
                        var tileHeight = Math.Min(TileSize, source.Height - y0);
                        for (var col = 0; col < cols; col++)
                        {
                            var x0 = col * TileSize;
                            var tileWidth = Math.Min(TileSize, source.Width - x0);
                            if (!keyFrame && !IsTileDirty(x0, y0, tileWidth, tileHeight, source.Width))
                            {
                                continue;
                            }

                            var jpeg = EncodeTile(x0, y0, tileWidth, tileHeight);
                            dirty.Add((row * cols + col, jpeg));
                        }
                    }
                }

                // 画面和光标都没变化且不是强制关键帧：跳过本帧，省掉编码与发送。
                if (!keyFrame && dirty.Count == 0 && !cursorChanged)
                {
                    return null;
                }

                // 交换像素缓冲：刚采集的作为"上一帧"，旧缓冲下一轮复用。
                (_currentPixels, _previousPixels) = (_previousPixels, _currentPixels);
                _hasPrevious = true;
                _lastPreset = preset;
                _lastBounds = bounds;
                _lastSentTicks = now;
                _lastCursorX = cursorX;
                _lastCursorY = cursorY;

                var payload = RdScreenFrameCodec.Encode(source.Width, source.Height, TileSize,
                    cols, rows, keyFrame, cursorX, cursorY, dirty);
                return new RdCapturedFrame(payload, source.Width, source.Height,
                    RdScreenFrameCodec.FormatTiled, dirty.Count);
            }
            catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
            {
                return null;
            }
        }
    }

    /// <summary>抓取桌面并按档位缩放，填充像素缓冲与光标归一化坐标。</summary>
    private bool CaptureSource(RdQualityPreset preset, out Rectangle bounds, out Bitmap source,
        out double cursorX, out double cursorY)
    {
        bounds = default;
        source = null!;
        cursorX = -1;
        cursorY = -1;

        bounds = GetVirtualScreenBounds();
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        // 复用位图：只在分辨率或缩放档位变化时重建，避免每帧分配数 MB 位图。
        EnsureBitmap(ref _full, bounds.Width, bounds.Height);
        using (var graphics = Graphics.FromImage(_full!))
        {
            graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        // H.264 4:2:0 要求宽高为偶数：统一向下取偶，保证采集尺寸与视频编码器尺寸一致。
        var targetWidth = Math.Max(2, (int)Math.Round(bounds.Width * preset.Scale));
        var targetHeight = Math.Max(2, (int)Math.Round(bounds.Height * preset.Scale));
        targetWidth -= targetWidth & 1;
        targetHeight -= targetHeight & 1;
        if (targetWidth == bounds.Width && targetHeight == bounds.Height)
        {
            source = _full!;
        }
        else
        {
            EnsureBitmap(ref _scaled, targetWidth, targetHeight);
            using var graphics = Graphics.FromImage(_scaled!);
            // Bilinear 在 0.5 缩放下与 HighQualityBilinear 肉眼差异很小，但快得多。
            graphics.InterpolationMode = InterpolationMode.Bilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(_full!, new Rectangle(0, 0, targetWidth, targetHeight));
            source = _scaled!;
        }

        ReadPixels(source);
        (cursorX, cursorY) = GetNormalizedCursor(bounds);
        return true;
    }

    private long _lastVideoSentTicks;
    private RdQualityPreset? _lastVideoPreset;
    private bool _hasVideoPrevious;

    /// <summary>
    /// 抓取一帧并编码为 H.264 视频流（FormatH264）。
    /// 视频编码由 H.264 自身做帧间预测，因此每帧都送编码器，不再做分块脏检测。
    /// </summary>
    public RdCapturedFrame? CaptureVideo(RdQualityPreset preset, RdH264Encoder encoder)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            try
            {
                if (!CaptureSource(preset, out var bounds, out var source, out var cursorX, out var cursorY))
                {
                    return null;
                }

                var now = Environment.TickCount64;
                var keyFrame = !_hasVideoPrevious
                               || now - _lastVideoSentTicks >= ForceKeyFrameMs
                               || _lastVideoPreset != preset
                               || _lastBounds != bounds;
                var cursorChanged = cursorX != _lastCursorX || cursorY != _lastCursorY;

                // 画面和光标都没有变化：跳过编码与发送，节省 CPU 与带宽。
                if (!keyFrame && !cursorChanged && _currentPixels is not null && _previousPixels is not null
                    && !HasAnyPixelChanged(source.Width, source.Height))
                {
                    return null;
                }

                if (!encoder.Encode(source, keyFrame, out var nal, out var isKey))
                {
                    return null;
                }

                var normX = cursorX < 0 ? ushort.MaxValue : (ushort)Math.Round(cursorX * 65535);
                var normY = cursorY < 0 ? ushort.MaxValue : (ushort)Math.Round(cursorY * 65535);
                var payload = RdVideoFrameCodec.Encode(nal, source.Width, source.Height, isKey, normX, normY);
                (_currentPixels, _previousPixels) = (_previousPixels, _currentPixels);
                _hasPrevious = true;
                _hasVideoPrevious = true;
                _lastPreset = preset;
                _lastVideoPreset = preset;
                _lastBounds = bounds;
                _lastSentTicks = now;
                _lastVideoSentTicks = now;
                _lastCursorX = cursorX;
                _lastCursorY = cursorY;
                return new RdCapturedFrame(payload, source.Width, source.Height,
                    RdScreenFrameCodec.FormatH264, 0);
            }
            catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
            {
                return null;
            }
        }
    }

    private bool HasAnyPixelChanged(int width, int height)
    {
        var rowBytes = width * 4;
        for (var y = 0; y < height; y++)
        {
            var offset = y * _stride;
            if (!_currentPixels!.AsSpan(offset, rowBytes).SequenceEqual(_previousPixels!.AsSpan(offset, rowBytes)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>确保位图存在且尺寸匹配；统一使用 32bppRgb，便于 LockBits 逐块像素比对。</summary>
    private static void EnsureBitmap(ref Bitmap? field, int width, int height)
    {
        if (field is not null && field.Width == width && field.Height == height)
        {
            return;
        }

        field?.Dispose();
        field = new Bitmap(width, height, PixelFormat.Format32bppRgb);
    }

    /// <summary>把整张缩放后位图的像素读入复用缓冲。</summary>
    private void ReadPixels(Bitmap bitmap)
    {
        var region = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(region, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var length = data.Stride * data.Height;
            if (_currentPixels is null || _currentPixels.Length != length)
            {
                _currentPixels = new byte[length];
                _previousPixels = new byte[length];
                _hasPrevious = false;
            }

            _stride = data.Stride;
            if (data.Stride == bitmap.Width * 4)
            {
                Marshal.Copy(data.Scan0, _currentPixels, 0, length);
            }
            else
            {
                for (var y = 0; y < bitmap.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), _currentPixels, y * data.Stride,
                        bitmap.Width * 4);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>逐行比对单个分块在当前帧与上一帧之间的像素差异。</summary>
    private bool IsTileDirty(int x0, int y0, int width, int height, int imageWidth)
    {
        var rowBytes = width * 4;
        for (var y = y0; y < y0 + height; y++)
        {
            var offset = y * _stride + x0 * 4;
            if (!_currentPixels!.AsSpan(offset, rowBytes).SequenceEqual(_previousPixels!.AsSpan(offset, rowBytes)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>从当前帧像素缓冲中裁出一个分块并编码为 JPEG。</summary>
    private byte[] EncodeTile(int x0, int y0, int width, int height)
    {
        EnsureBitmap(ref _tile, width, height);
        var rect = new Rectangle(0, 0, width, height);
        var data = _tile!.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var rowBytes = width * 4;
            for (var row = 0; row < height; row++)
            {
                var srcOffset = (y0 + row) * _stride + x0 * 4;
                Marshal.Copy(_currentPixels!, srcOffset, IntPtr.Add(data.Scan0, row * data.Stride), rowBytes);
            }
        }
        finally
        {
            _tile.UnlockBits(data);
        }

        return EncodeJpeg(_tile, _lastPreset!.Quality);
    }

    /// <summary>把位图编码为 JPEG；quality 为 0-100 的压缩率（越小体积越小）。</summary>
    private byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        if (JpegCodec is null)
        {
            // 理论上不会发生（Windows 自带 JPEG 编码器）；退化为 PNG 以免整条通道瘫掉。
            _jpegBuffer ??= new MemoryStream();
            _jpegBuffer.SetLength(0);
            bitmap.Save(_jpegBuffer, ImageFormat.Png);
            return _jpegBuffer.ToArray();
        }

        _jpegBuffer ??= new MemoryStream();
        _jpegBuffer.SetLength(0);
        using (var parameters = new EncoderParameters(1))
        {
            parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
            bitmap.Save(_jpegBuffer, JpegCodec, parameters);
        }

        return _jpegBuffer.ToArray();
    }

    private static ImageCodecInfo? FindJpegCodec()
    {
        foreach (var codec in ImageCodecInfo.GetImageEncoders())
        {
            if (codec.FormatID == ImageFormat.Jpeg.Guid)
            {
                return codec;
            }
        }

        return null;
    }

    /// <summary>读取远端光标的屏幕位置并归一化为 0..1；光标不可见或超出桌面时返回 (-1, -1)。</summary>
    private static (double X, double Y) GetNormalizedCursor(Rectangle bounds)
    {
        var info = new CursorInfo { cbSize = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.flags & CursorShowing) == 0)
        {
            return (-1, -1);
        }

        var x = info.ptScreenPos.X;
        var y = info.ptScreenPos.Y;
        if (x < bounds.Left || x >= bounds.Right || y < bounds.Top || y >= bounds.Bottom)
        {
            return (-1, -1);
        }

        return ((x - bounds.Left) / (double)bounds.Width, (y - bounds.Top) / (double)bounds.Height);
    }

    private const int CursorShowing = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int cbSize;
        public int flags;
        public int x;
        public int y;
        public IntPtr hCursor;
        public Point ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorInfo(ref CursorInfo pci);

    /// <summary>
    /// 整个虚拟桌面（所有显示器）的边界。
    /// 用 Win32 GetSystemMetrics 而非 WinForms 的 SystemInformation——共享类库不引用 WinForms。
    /// </summary>
    public static Rectangle GetVirtualScreenBounds()
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = GetSystemMetrics(SmCxVirtualScreen);
        var height = GetSystemMetrics(SmCyVirtualScreen);

        if (width <= 0 || height <= 0)
        {
            return new Rectangle(0, 0, 1, 1);
        }

        return new Rectangle(left, top, width, height);
    }

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>释放缓存资源。</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _full?.Dispose();
            _scaled?.Dispose();
            _tile?.Dispose();
            _jpegBuffer?.Dispose();
            _full = null;
            _scaled = null;
            _tile = null;
            _jpegBuffer = null;
        }
    }

    /// <summary>
    /// 尽量把进程切换为 Per-Monitor DPI 感知。
    ///
    /// 必须在进程启动早期调用（创建任何窗口之前），否则会失败。
    /// 未启用时 Windows 会做 DPI 虚拟化：<c>GetSystemMetrics</c> 返回逻辑坐标
    /// （150% 缩放的系统上 2560×1600 会变成 1707×1067），
    /// 采集到的画面被降采样，细节损失 1.5 倍。
    ///
    /// 注意：即便未启用，坐标映射仍然正确——采集与注入共用同一份边界，
    /// 且主站下发的是 0..1 归一化坐标。
    ///
    /// 调用失败不影响功能（GUI 宿主通常已由应用清单声明 DPI 感知）。
    /// </summary>
    public static bool EnsureDpiAwareness()
    {
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
        var context = new IntPtr(-4);
        try
        {
            if (SetProcessDpiAwarenessContext(context))
            {
                return true;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // 系统不支持（Windows 8.1 以下），退回下面的旧接口。
        }
        catch (DllNotFoundException)
        {
            // 忽略。
        }

        try
        {
            // PROCESS_PER_MONITOR_DPI_AWARE = 2
            return SetProcessDpiAwareness(2);
        }
        catch (EntryPointNotFoundException)
        {
            // 忽略。
        }
        catch (DllNotFoundException)
        {
            // 忽略。
        }

        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwareness(int awareness);
}
