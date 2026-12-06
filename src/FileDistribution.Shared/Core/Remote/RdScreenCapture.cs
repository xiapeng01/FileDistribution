using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FileDistribution.Core.Remote;

/// <summary>采集到的一帧画面。</summary>
public sealed class RdCapturedFrame
{
    public RdCapturedFrame(byte[] jpeg, int width, int height)
    {
        Jpeg = jpeg;
        Width = width;
        Height = height;
    }

    /// <summary>JPEG 数据（已按压缩率编码）。</summary>
    public byte[] Jpeg { get; }

    /// <summary>画面宽度（像素，缩放后的尺寸）。</summary>
    public int Width { get; }

    /// <summary>画面高度（像素，缩放后的尺寸）。</summary>
    public int Height { get; }
}

/// <summary>
/// 桌面画面采集器（从站侧）：抓取整个虚拟桌面，按缩放比例缩小后编码为 JPEG。
///
/// 注意：
/// 1. 必须使用整个虚拟桌面（多显示器）而非单个屏幕，否则跨屏操作会错位；
/// 2. 抓屏依赖 GDI 的桌面 DC，会话被锁定（UAC 安全桌面）时抓到的是黑屏；
/// 3. JPEG 编码器的质量参数即"压缩率"：数值越低体积越小、画质越差。
/// 4. 画面没变化时返回 null（与采集失败同义：调用方跳过这一帧），
///    这样静止桌面不需要反复支付抓屏缩略图之外的编码与发送成本。
/// </summary>
public sealed class RdScreenCapture : IDisposable
{
    /// <summary>脏帧检测用的缩略图尺寸：长边 64，足以反映肉眼可见的移动。</summary>
    private const int ThumbWidth = 64;
    private const int ThumbHeight = 36;

    /// <summary>即使画面完全静止，也按这个间隔强制发一帧，保证新接入的主站能立刻拿到画面。</summary>
    private const long ForceKeyFrameMs = 2000;

    private readonly object _sync = new();

    /// <summary>JPEG 编码器在整个进程里只查一次，避免每帧遍历 GetImageEncoders()。</summary>
    private static readonly ImageCodecInfo? JpegCodec = FindJpegCodec();

    private Bitmap? _full;
    private Bitmap? _scaled;
    private Bitmap? _thumb;
    private MemoryStream? _jpegBuffer;

    /// <summary>缩略图像素缓冲区，两块轮流用，避免每帧分配。</summary>
    private byte[]? _thumbCurrent;
    private byte[]? _thumbPrevious;

    private RdQualityPreset? _lastPreset;
    private Rectangle _lastBounds;
    private long _lastSentTicks;
    private bool _disposed;

    /// <summary>
    /// 抓取一帧画面。返回 null 表示本次没有需要发送的画面（采集失败或画面未变化），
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
                var bounds = GetVirtualScreenBounds();
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    return null;
                }

                // 复用位图：只在分辨率或缩放档位变化时重建，避免每帧分配 6MB 以上的位图。
                EnsureBitmap(ref _full, bounds.Width, bounds.Height);
                using (var graphics = Graphics.FromImage(_full!))
                {
                    graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }

                var targetWidth = Math.Max(1, (int)Math.Round(bounds.Width * preset.Scale));
                var targetHeight = Math.Max(1, (int)Math.Round(bounds.Height * preset.Scale));
                Bitmap source;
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

                var now = Environment.TickCount64;
                var force = now - _lastSentTicks >= ForceKeyFrameMs
                            || _thumbPrevious is null
                            || _lastPreset != preset
                            || _lastBounds != bounds;

                // 脏帧检测：先缩放成 64×36 的灰度可接受缩略图再逐字节比对。
                // 这一步只占整帧编码成本的极小一部分，却能跳过绝大多数静止帧。
                EnsureBitmap(ref _thumb, ThumbWidth, ThumbHeight);
                using (var graphics = Graphics.FromImage(_thumb!))
                {
                    graphics.InterpolationMode = InterpolationMode.Bilinear;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    graphics.DrawImage(source, new Rectangle(0, 0, ThumbWidth, ThumbHeight));
                }

                ReadThumbPixels(_thumb!, ref _thumbCurrent);
                if (!force && _thumbPrevious is not null && _thumbCurrent!.AsSpan().SequenceEqual(_thumbPrevious))
                {
                    return null;
                }

                // 交换缓冲区：刚写入的作为"上一帧"，旧缓冲下一轮复用。
                (_thumbCurrent, _thumbPrevious) = (_thumbPrevious, _thumbCurrent);
                _lastPreset = preset;
                _lastBounds = bounds;
                _lastSentTicks = now;

                var jpeg = EncodeJpeg(source, preset.Quality);
                return new RdCapturedFrame(jpeg, source.Width, source.Height);
            }
            catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
            {
                return null;
            }
        }
    }

    /// <summary>确保位图存在且尺寸匹配；尺寸变化时重建。</summary>
    private static void EnsureBitmap(ref Bitmap? field, int width, int height)
    {
        if (field is not null && field.Width == width && field.Height == height)
        {
            return;
        }

        field?.Dispose();
        field = new Bitmap(width, height, PixelFormat.Format24bppRgb);
    }

    /// <summary>把缩略图的像素读进复用缓冲区；缓冲区不足时重建。</summary>
    private static void ReadThumbPixels(Bitmap bitmap, ref byte[]? buffer)
    {
        var region = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(region, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var length = data.Stride * data.Height;
            if (buffer is null || buffer.Length != length)
            {
                buffer = new byte[length];
            }

            Marshal.Copy(data.Scan0, buffer, 0, length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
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
            _thumb?.Dispose();
            _jpegBuffer?.Dispose();
            _full = null;
            _scaled = null;
            _thumb = null;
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
