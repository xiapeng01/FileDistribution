using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 远程桌面画面负载格式：
/// <code>
/// 偏移  长度  含义
///  0     1   格式版本（1 = 整帧 JPEG，2 = 分块增量帧；JPEG 以 0xFF 开头，不会冲突）
///  1     1   标志位（bit0：关键帧/全量分块；bit1：光标坐标有效）
///  2     2   画面宽度（像素）
///  4     2   画面高度（像素）
///  6     2   分块边长（像素）
///  8     2   分块列数
/// 10     2   分块行数
/// 12     2   光标归一化 X（0..65534；65535 表示无光标）
/// 14     2   光标归一化 Y
/// 16     2   本帧携带的分块数
/// 18     ... 每个分块：2 字节分块序号 + 2 字节 JPEG 长度 + JPEG 数据
/// </code>
/// 分块序号 = row * Cols + col。关键帧要求所有分块齐全，调用方据此重建整张画布；
/// 增量帧只携带脏分块，调用方把它们贴到上一帧画布上，从而避免每帧全屏重编码。
/// </summary>
public static class RdScreenFrameCodec
{
    public const byte FormatLegacyJpeg = 1;
    public const byte FormatTiled = 2;

    /// <summary>H.264 视频流负载（格式见 RdVideoStream）。</summary>
    public const byte FormatH264 = 3;
    public const int HeaderLength = 18;
    public const ushort CursorAbsent = ushort.MaxValue;

    public const byte FlagKeyFrame = 1;
    public const byte FlagCursorValid = 2;

    public static byte[] Encode(int width, int height, int tileSize, int cols, int rows,
        bool keyFrame, double cursorX, double cursorY, IReadOnlyList<(int Index, byte[] Jpeg)> tiles)
    {
        var cursorValid = cursorX >= 0 && cursorY >= 0;
        var flags = (byte)((keyFrame ? FlagKeyFrame : 0) | (cursorValid ? FlagCursorValid : 0));
        var size = HeaderLength + tiles.Count * 4 + tiles.Sum(t => t.Jpeg.Length);
        var buffer = new byte[size];
        buffer[0] = FormatTiled;
        buffer[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), (ushort)Math.Clamp(tileSize, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), (ushort)Math.Clamp(cols, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), (ushort)Math.Clamp(rows, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2),
            cursorValid ? ToNormalized(cursorX) : CursorAbsent);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2),
            cursorValid ? ToNormalized(cursorY) : CursorAbsent);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(16, 2), (ushort)tiles.Count);

        var offset = HeaderLength;
        foreach (var (index, jpeg) in tiles)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)index);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2, 2), (ushort)jpeg.Length);
            offset += 4;
            Buffer.BlockCopy(jpeg, 0, buffer, offset, jpeg.Length);
            offset += jpeg.Length;
        }

        return buffer;
    }

    public static bool TryParse(byte[] payload, out RdScreenFrame? frame)
    {
        frame = null;
        if (payload.Length < HeaderLength || payload[0] != FormatTiled)
        {
            return false;
        }

        var flags = payload[1];
        var width = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
        var tileSize = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
        var cols = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(8, 2));
        var rows = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(10, 2));
        var rawCursorX = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(12, 2));
        var rawCursorY = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(14, 2));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(16, 2));

        if (width == 0 || height == 0 || tileSize == 0 || cols == 0 || rows == 0)
        {
            return false;
        }

        var cursorX = (flags & FlagCursorValid) != 0 && rawCursorX != CursorAbsent
            ? rawCursorX / 65534.0
            : -1;
        var cursorY = (flags & FlagCursorValid) != 0 && rawCursorY != CursorAbsent
            ? rawCursorY / 65534.0
            : -1;

        var tiles = new List<(int Index, byte[] Jpeg)>(count);
        var offset = HeaderLength;
        for (var i = 0; i < count; i++)
        {
            if (offset + 4 > payload.Length)
            {
                return false;
            }

            var index = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset, 2));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset + 2, 2));
            offset += 4;
            if (index >= cols * rows || offset + length > payload.Length || length == 0)
            {
                return false;
            }

            tiles.Add((index, payload.AsSpan(offset, length).ToArray()));
            offset += length;
        }

        frame = new RdScreenFrame(width, height, tileSize, cols, rows,
            (flags & FlagKeyFrame) != 0, cursorX, cursorY, tiles);
        return true;
    }

    private static ushort ToNormalized(double value)
        => (ushort)Math.Round(Math.Clamp(value, 0, 1) * 65534.0);
}

/// <summary>解析后的分块增量画面帧。</summary>
public sealed record RdScreenFrame(
    int Width,
    int Height,
    int TileSize,
    int Cols,
    int Rows,
    bool IsKeyFrame,
    double CursorX,
    double CursorY,
    IReadOnlyList<(int Index, byte[] Jpeg)> Tiles);

/// <summary>
/// 主站侧的分块画面合成器：维护上一帧画布，把脏分块贴上去并绘制远端光标。
/// 支持兼容老版本从站发来的整帧 JPEG（格式版本 1）。
/// </summary>
public sealed class RdFrameDecoder : IDisposable
{
    private readonly object _sync = new();
    private Bitmap? _canvas;
    private double _cursorX = -1;
    private double _cursorY = -1;
    private bool _disposed;

    /// <summary>
    /// 解码一帧并输出合并后的画面快照（调用方负责释放返回的 Bitmap）。
    /// 解析失败或画布尚未就绪时返回 null。
    /// </summary>
    public Bitmap? Decode(byte[] payload, out long payloadBytes)
    {
        payloadBytes = payload.Length;
        if (payload.Length == 0)
        {
            return null;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            try
            {
                if (payload[0] == RdScreenFrameCodec.FormatLegacyJpeg)
                {
                    using var image = Image.FromStream(new MemoryStream(payload, writable: false));
                    _canvas?.Dispose();
                    _canvas = new Bitmap(image);
                    _cursorX = -1;
                    _cursorY = -1;
                    return (Bitmap)_canvas.Clone();
                }

                if (!RdScreenFrameCodec.TryParse(payload, out var frame) || frame is null)
                {
                    return null;
                }

                var sizeChanged = _canvas is null || _canvas.Width != frame.Width || _canvas.Height != frame.Height;
                if (!frame.IsKeyFrame && sizeChanged)
                {
                    // 尚未收到关键帧（或分辨率变了却没跟关键帧）：丢弃增量帧，避免拼出残缺画面。
                    return null;
                }

                if (frame.IsKeyFrame || sizeChanged)
                {
                    _canvas?.Dispose();
                    _canvas = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
                }

                var canvas = _canvas!;
                using (var graphics = Graphics.FromImage(canvas))
                {
                    foreach (var (index, jpeg) in frame.Tiles)
                    {
                        var col = index % frame.Cols;
                        var row = index / frame.Cols;
                        var x = col * frame.TileSize;
                        var y = row * frame.TileSize;
                        var width = Math.Min(frame.TileSize, frame.Width - x);
                        var height = Math.Min(frame.TileSize, frame.Height - y);
                        if (width <= 0 || height <= 0)
                        {
                            continue;
                        }

                        using var tile = Image.FromStream(new MemoryStream(jpeg, writable: false));
                        graphics.DrawImage(tile, new Rectangle(x, y, width, height));
                    }
                }

                if (frame.CursorX >= 0 && frame.CursorY >= 0)
                {
                    _cursorX = frame.CursorX;
                    _cursorY = frame.CursorY;
                }
                else if (frame.IsKeyFrame)
                {
                    _cursorX = -1;
                    _cursorY = -1;
                }

                return CloneWithCursor();
            }
            catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or System.IO.IOException)
            {
                return null;
            }
        }
    }

    /// <summary>复制画布并在副本上绘制远端光标，避免污染供下一帧复用的底图。</summary>
    private Bitmap CloneWithCursor()
    {
        var snapshot = (Bitmap)_canvas!.Clone();
        if (_cursorX < 0 || _cursorY < 0)
        {
            return snapshot;
        }

        var x = (float)(_cursorX * snapshot.Width);
        var y = (float)(_cursorY * snapshot.Height);
        using var graphics = Graphics.FromImage(snapshot);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        DrawCursor(graphics, x, y);
        return snapshot;
    }

    /// <summary>绘制带白边黑轮廓的标准鼠标箭头。</summary>
    public static void DrawCursor(Graphics graphics, float x, float y)
    {
        PointF[] arrow =
        [
            new(x, y),
            new(x, y + 20),
            new(x + 5, y + 15),
            new(x + 9, y + 23),
            new(x + 12, y + 21),
            new(x + 8, y + 13),
            new(x + 15, y + 13)
        ];

        using var outline = new Pen(Color.Black, 1.5f) { LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(Color.White);
        graphics.FillPolygon(fill, arrow);
        graphics.DrawPolygon(outline, arrow);
    }

    /// <summary>会话切换时清空画布与光标状态，避免沿用上一会话的残留画面。</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _canvas?.Dispose();
            _canvas = null;
            _cursorX = -1;
            _cursorY = -1;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _canvas?.Dispose();
            _canvas = null;
        }
    }
}
