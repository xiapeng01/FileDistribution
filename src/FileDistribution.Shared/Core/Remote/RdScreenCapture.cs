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
/// </summary>
public sealed class RdScreenCapture
{
    private readonly object _sync = new();
    private Image? _source;
    /// <summary>
    /// 抓取一帧画面。返回 null 表示本次采集失败（例如桌面不可访问），调用方应跳过这一帧。
    /// </summary>
    public RdCapturedFrame? Capture(RdQualityPreset preset)
    {
        try
        {
            var bounds = GetVirtualScreenBounds();
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            // 按缩放比例缩小：先抓全尺寸再缩放，比直接抓取缩放区域更可靠
            //（某些显卡/远程桌面下 StretchBlt 到目标尺寸会得到黑边）。
            using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(full))
            {
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            var targetWidth = Math.Max(1, (int)Math.Round(bounds.Width * preset.Scale));
            var targetHeight = Math.Max(1, (int)Math.Round(bounds.Height * preset.Scale));

            Bitmap scaled;
            if (targetWidth == bounds.Width && targetHeight == bounds.Height)
            {
                scaled = full;
            }
            else
            {
                scaled = new Bitmap(targetWidth, targetHeight, PixelFormat.Format24bppRgb);
                using var graphics = Graphics.FromImage(scaled);
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(full, new Rectangle(0, 0, targetWidth, targetHeight));
            }

            try
            {
                var jpeg = EncodeJpeg(scaled, preset.Quality);
                return new RdCapturedFrame(jpeg, scaled.Width, scaled.Height);
            }
            finally
            {
                if (!ReferenceEquals(scaled, full))
                {
                    scaled.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException
                                       or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>把位图编码为 JPEG；quality 为 0-100 的压缩率（越小体积越小）。</summary>
    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        var codec = FindJpegCodec();
        if (codec is null)
        {
            // 理论上不会发生（Windows 自带 JPEG 编码器）；退化为 PNG 以免整条通道瘫掉。
            using var fallback = new MemoryStream();
            bitmap.Save(fallback, ImageFormat.Png);
            return fallback.ToArray();
        }

        using var buffer = new MemoryStream();
        using (var parameters = new EncoderParameters(1))
        {
            parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
            bitmap.Save(buffer, codec, parameters);
        }

        return buffer.ToArray();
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
            _source?.Dispose();
            _source = null;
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
