using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileDistribution.Core.Remote;

/// <summary>剪贴板条目的类别。</summary>
public enum RdClipboardKind
{
    /// <summary>文本（CF_UNICODETEXT）。</summary>
    Text,

    /// <summary>文件（CF_HDROP 的文件路径列表，可多选）。</summary>
    Files,

    /// <summary>其它格式的原始字节（位图、自定义格式等）。</summary>
    Bytes
}

/// <summary>剪贴板中的单个条目。</summary>
public sealed class RdClipboardItem
{
    /// <summary>条目类别。</summary>
    [JsonPropertyName("k")]
    public RdClipboardKind Kind { get; set; }

    /// <summary>原始剪贴板格式名（写入时用于还原自定义格式）。</summary>
    [JsonPropertyName("f")]
    public string Format { get; set; } = string.Empty;

    /// <summary>文本内容（仅 <see cref="RdClipboardKind.Text"/> 使用）。</summary>
    [JsonPropertyName("t")]
    public string? Text { get; set; }

    /// <summary>文件路径列表（仅 <see cref="RdClipboardKind.Files"/> 使用）。</summary>
    [JsonPropertyName("p")]
    public List<string>? Paths { get; set; }

    /// <summary>原始字节（仅 <see cref="RdClipboardKind.Bytes"/> 使用）。</summary>
    [JsonPropertyName("d")]
    public byte[]? Data { get; set; }

    /// <summary>
    /// 文件条目明细（仅 <see cref="RdClipboardKind.Files"/> 使用）。
    ///
    /// 剪贴板里的文件只有路径，跨机同步路径没有意义（对端不存在该路径），
    /// 因此同步时把文件内容一并带过去，对端落地成本地文件后再写回剪贴板。
    /// </summary>
    [JsonPropertyName("files")]
    public List<RdClipboardFile>? Files { get; set; }
}

/// <summary>剪贴板文件列表中的单个文件。</summary>
public sealed class RdClipboardFile
{
    /// <summary>文件名（不含目录）。</summary>
    [JsonPropertyName("n")]
    public string Name { get; set; } = string.Empty;

    /// <summary>源机器上的完整路径（仅供显示与排查）。</summary>
    [JsonPropertyName("p")]
    public string Path { get; set; } = string.Empty;

    /// <summary>是否为文件夹。</summary>
    [JsonPropertyName("d")]
    public bool IsDirectory { get; set; }

    /// <summary>文件内容；为空表示只同步了路径（文件过大或读取失败）。</summary>
    [JsonPropertyName("b")]
    public byte[]? Data { get; set; }
}

/// <summary>一次剪贴板内容的完整快照。</summary>
public sealed class RdClipboardContent
{
    /// <summary>各格式的条目。</summary>
    [JsonPropertyName("items")]
    public List<RdClipboardItem> Items { get; set; } = new();
}

/// <summary>剪贴板内容的序列化与反序列化。</summary>
public static class RdClipboardSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>序列化为可传输的 UTF-8 字节。</summary>
    public static byte[] Serialize(RdClipboardContent content)
        => JsonSerializer.SerializeToUtf8Bytes(content, Options);

    /// <summary>从 UTF-8 字节还原；解析失败返回 null。</summary>
    public static RdClipboardContent? Deserialize(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        try
        {
            var content = JsonSerializer.Deserialize<RdClipboardContent>(payload.Span, Options);
            return content?.Items is null ? null : content;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 计算内容的指纹（SHA256）。
    ///
    /// 用于剪贴板同步的去重与防回环。指纹只在本机内部比较：
    /// 收到远端内容后立刻读回本机剪贴板算出指纹记下，下一轮轮询遇到相同指纹就不再回传，
    /// 从而打断"主站→从站→主站→…"的回环。因此两次计算必须基于同一份本机状态，
    /// 文件条目要把落地后的本机路径算进去（否则复制不同的文件会算出相同指纹而漏发）。
    ///
    /// 规范化要点：
    /// - 条目按（类别, 格式名）排序后再算，避免两端剪贴板格式枚举顺序不同导致指纹不一致；
    /// - 字节内容取其 SHA256 摘要，避免把整段数据塞进摘要字符串。
    /// </summary>
    public static string ComputeHash(RdClipboardContent content)
    {
        var builder = new StringBuilder();

        foreach (var item in content.Items
                     .OrderBy(i => i.Kind)
                     .ThenBy(i => i.Format, StringComparer.Ordinal))
        {
            builder.Append((int)item.Kind).Append('|').Append(item.Format).Append('|');

            switch (item.Kind)
            {
                case RdClipboardKind.Text:
                    builder.Append(item.Text ?? string.Empty);
                    break;

                case RdClipboardKind.Bytes:
                    builder.Append(ComputeDataHash(item.Data));
                    break;

                case RdClipboardKind.Files:
                    foreach (var path in item.Paths ?? new List<string>())
                    {
                        builder.Append(path).Append(';');
                    }

                    break;
            }

            builder.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>计算一段字节的摘要；空内容返回固定标记。用于规范化指纹，避免把整段数据塞进摘要字符串。</summary>
    private static string ComputeDataHash(byte[]? data)
        => data is null || data.Length == 0
            ? "-"
            : Convert.ToHexString(SHA256.HashData(data));
}

/// <summary>
/// 剪贴板读写（Win32）。
///
/// 直接用 Win32 而不是 WPF 的 <c>Clipboard</c>，有两个原因：
/// 1. 共享类库不引用 WPF，控制台形态的从站也能用（控制台进程不是 STA 线程）；
/// 2. Win32 能原样搬运任意自定义格式的字节，WPF 的 DataObject 做不到完全无损。
///
/// 支持的内容：
/// - 文本（CF_UNICODETEXT）；
/// - 文件列表（CF_HDROP，可多选）；
/// - 位图（CF_DIB / CF_DIBV5，按原始字节搬运）；
/// - 其它任意注册格式：按原始字节复制，格式名用于在对端还原。
///
/// 说明：CF_TEXT（ANSI 文本）按原始字节搬运而不是解码，避免各机器代码页不同导致乱码；
/// CF_BITMAP 是 GDI 句柄而非内存块，无法按字节复制，因此不搬运位图句柄本身
/// （绝大多数程序同时提供 CF_DIB/CF_DIBV5，位图内容不会丢失）。
/// </summary>
public static class RdClipboard
{
    private const uint CfText = 1;
    private const uint CfBitmap = 2;
    private const uint CfMetafilePict = 3;
    private const uint CfDib = 8;
    private const uint CfPalette = 9;
    private const uint CfUnicodeText = 13;
    private const uint CfEnhMetaFile = 14;
    private const uint CfHdrop = 15;
    private const uint CfLocale = 16;
    private const uint CfDibV5 = 17;

    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;

    /// <summary>单个条目的字节上限：超过多半不是用户可用的内容，直接丢弃。</summary>
    private const int MaxItemBytes = 16 * 1024 * 1024;

    /// <summary>读剪贴板失败时的重试次数（剪贴板常被其它进程短暂占用）。</summary>
    private const int OpenRetries = 5;

    /// <summary>DROPFILES 结构长度（pFiles 偏移 + 头部字段）。</summary>
    private const int DropFilesHeaderSize = 20;

    /// <summary>这些 Windows 剪贴板历史用的伪格式不需要同步。</summary>
    private static readonly string[] IgnoredFormatPrefixes =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "CanIncludeInClipboardHistory",
        "CanUploadToCloudClipboard",
        "LastSerializedClipboardFormat"
    ];

    /// <summary>
    /// 读取本机剪贴板；剪贴板为空或读取失败返回 null。
    /// </summary>
    public static RdClipboardContent? Read(Action<string>? log = null)
        => TryRead(out var content, log) ? content : null;

    /// <summary>
    /// 尝试读取本机剪贴板。
    /// </summary>
    /// <param name="content">
    /// 读到的内容；剪贴板为空时为 null。
    /// </param>
    /// <param name="log">可选的日志回调（读取文件失败等情况）。</param>
    /// <returns>剪贴板被成功打开并遍历返回 true；被其它进程长期占用导致打不开返回 false。</returns>
    public static bool TryRead(out RdClipboardContent? content, Action<string>? log = null)
    {
        content = null;

        if (!TryOpenClipboard())
        {
            return false;
        }

        try
        {
            var snapshot = new RdClipboardContent();

            var formats = new List<uint>();
            var format = 0u;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                formats.Add(format);
            }

            // 同时存在 CF_UNICODETEXT 与 CF_TEXT 时只取 Unicode 版本：两者内容重复，
            // 且 CF_TEXT 是 ANSI 编码（各机器代码页不同），按字节搬运才不会乱码。
            var hasUnicodeText = formats.Contains(CfUnicodeText);

            foreach (var current in formats)
            {
                // 句柄型格式（调色板/图元/增强图元）不是内存块，跳过。
                if (current is CfPalette or CfMetafilePict or CfEnhMetaFile or CfBitmap)
                {
                    continue;
                }

                // 区域设置：内容冗余且各机器不同，不同步。
                if (current == CfLocale)
                {
                    continue;
                }

                if (current == CfText && hasUnicodeText)
                {
                    continue;
                }

                var name = GetFormatName(current);
                if (name is null || IgnoredFormatPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var bytes = TryReadFormatBytes(current);
                if (bytes is null || bytes.Length == 0)
                {
                    continue;
                }

                switch (current)
                {
                    case CfUnicodeText:
                    {
                        var text = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
                        if (text.Length == 0)
                        {
                            break;
                        }

                        snapshot.Items.Add(new RdClipboardItem
                        {
                            Kind = RdClipboardKind.Text,
                            Format = "UnicodeText",
                            Text = text
                        });
                        break;
                    }

                    case CfText:
                    {
                        // ANSI 文本按原始字节搬运，避免代码页差异导致乱码。
                        snapshot.Items.Add(new RdClipboardItem
                        {
                            Kind = RdClipboardKind.Bytes,
                            Format = "Text",
                            Data = bytes
                        });
                        break;
                    }

                    case CfHdrop:
                    {
                        var paths = ReadDropFiles(bytes);
                        if (paths.Count > 0)
                        {
                            snapshot.Items.Add(new RdClipboardItem
                            {
                                Kind = RdClipboardKind.Files,
                                Format = "FileDrop",
                                Paths = paths
                            });
                        }

                        break;
                    }
                    case CfDib:
                    case CfDibV5:
                    {
                        var trimmed = TrimDib(bytes);
                        snapshot.Items.Add(new RdClipboardItem
                        {
                            Kind = RdClipboardKind.Bytes,
                            Format = current == CfDib ? "Dib" : "DibV5",
                            Data = trimmed
                        });
                        break;
                    }

                    default:
                    {
                        snapshot.Items.Add(new RdClipboardItem
                        {
                            Kind = RdClipboardKind.Bytes,
                            Format = name,
                            Data = bytes
                        });
                        break;
                    }
                }
            }

            content = snapshot.Items.Count > 0 ? snapshot : null;
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>把内容写入本机剪贴板；成功返回 true。</summary>
    public static bool Write(RdClipboardContent content)
    {
        if (!TryOpenClipboard())
        {
            return false;
        }

        try
        {
            EmptyClipboard();

            foreach (var item in content.Items)
            {
                switch (item.Kind)
                {
                    case RdClipboardKind.Text:
                    {
                        if (item.Text is null)
                        {
                            break;
                        }

                        WriteFormatBytes(CfUnicodeText, Encoding.Unicode.GetBytes(item.Text + "\0"));
                        break;
                    }

                    case RdClipboardKind.Files:
                    {
                        if (item.Paths is null || item.Paths.Count == 0)
                        {
                            break;
                        }

                        WriteFormatBytes(CfHdrop, BuildDropFiles(item.Paths));
                        break;
                    }

                    case RdClipboardKind.Bytes:
                    {
                        if (item.Data is null || item.Data.Length == 0)
                        {
                            break;
                        }

                        var target = ResolveFormat(item.Format);
                        if (target != 0)
                        {
                            WriteFormatBytes(target, item.Data);
                        }

                        break;
                    }
                }
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// 取剪贴板的序列号；用于低成本判断"内容是否变化"（读取序号远比读取内容便宜）。
    /// </summary>
    public static uint GetSequenceNumber() => GetClipboardSequenceNumber();

    /// <summary>把格式名解析为 Win32 格式号；标准格式用固定值，自定义格式需注册。</summary>
    private static uint ResolveFormat(string name) => name switch
    {
        "Dib" => CfDib,
        "DibV5" => CfDibV5,
        "UnicodeText" => CfUnicodeText,
        "Text" => CfText,
        "FileDrop" => CfHdrop,
        _ => RegisterClipboardFormat(name)
    };

    private static bool TryOpenClipboard()
    {
        for (var i = 0; i < OpenRetries; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                return true;
            }

            // 剪贴板常被其它进程短暂占用，稍候重试。
            Thread.Sleep(40);
        }

        return false;
    }

    /// <summary>读取某格式的原始字节；该格式不是内存块格式时返回 null。</summary>
    private static byte[]? TryReadFormatBytes(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var size = GlobalSize(handle);
        if (size == 0 || size > MaxItemBytes)
        {
            return null;
        }

        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    /// <summary>写入某格式的字节；成功后内存块所有权归系统。</summary>
    private static void WriteFormatBytes(uint format, byte[] bytes)
    {
        var handle = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            GlobalFree(handle);
            return;
        }

        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        if (SetClipboardData(format, handle) == IntPtr.Zero)
        {
            GlobalFree(handle);
        }
    }

    /// <summary>读取 CF_HDROP 的文件路径列表。</summary>
    private static List<string> ReadDropFiles(byte[] bytes)
    {
        var paths = new List<string>();
        if (bytes.Length < DropFilesHeaderSize)
        {
            return paths;
        }

        var offset = BitConverter.ToInt32(bytes, 0);
        if (offset <= 0 || offset >= bytes.Length)
        {
            return paths;
        }

        // fWide（偏移 16）表示路径是否为 Unicode。
        var wide = BitConverter.ToInt32(bytes, 16) != 0;
        var text = wide
            ? Encoding.Unicode.GetString(bytes, offset, bytes.Length - offset)
            : Encoding.Default.GetString(bytes, offset, bytes.Length - offset);

        foreach (var part in text.Split('\0'))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                paths.Add(part);
            }
        }

        return paths;
    }

    /// <summary>构造 CF_HDROP 需要的 DROPFILES + UTF-16 路径块。</summary>
    private static byte[] BuildDropFiles(List<string> paths)
    {
        var builder = new StringBuilder();
        foreach (var path in paths)
        {
            builder.Append(path).Append('\0');
        }

        // 路径列表以双零结尾。
        builder.Append('\0');
        var pathBytes = Encoding.Unicode.GetBytes(builder.ToString());

        var result = new byte[DropFilesHeaderSize + pathBytes.Length];

        // pFiles：路径块相对结构头的偏移。
        BitConverter.GetBytes(DropFilesHeaderSize).CopyTo(result, 0);
        // pt（8 字节）与 fNC（4 字节）保持 0：使用文件的默认坐标、不复制到磁盘。
        // fWide（偏移 16）：路径是 Unicode。
        BitConverter.GetBytes(1).CopyTo(result, 16);
        pathBytes.CopyTo(result, DropFilesHeaderSize);
        return result;
    }

    /// <summary>
    /// 按位图头里的 biSizeImage 裁掉 DIB 末尾的多余字节。
    ///
    /// 剪贴板里的 DIB 内存块通常按 4 字节对齐分配，实际长度可能大于头部声明的图像数据，
    /// 原样搬运会把垃圾字节一起带过去。裁剪失败时保留原始字节。
    /// </summary>
    private static byte[] TrimDib(byte[] bytes)
    {
        if (bytes.Length < 12)
        {
            return bytes;
        }

        var headerSize = BitConverter.ToInt32(bytes, 0);
        if (headerSize < 12 || headerSize > bytes.Length)
        {
            return bytes;
        }

        // BITMAPINFOHEADER（40 字节起）里才有 biSizeImage（偏移 20）。
        if (headerSize < 40 || bytes.Length < 24)
        {
            return bytes;
        }

        var imageSize = BitConverter.ToInt32(bytes, 20);
        if (imageSize <= 0)
        {
            return bytes;
        }

        var total = headerSize + imageSize;
        return total > 0 && total < bytes.Length ? bytes[..total] : bytes;
    }

    /// <summary>取格式名；标准格式返回固定名称，自定义格式返回注册名。</summary>
    private static string? GetFormatName(uint format) => format switch
    {
        CfText => "Text",
        CfBitmap => "Bitmap",
        CfMetafilePict => "MetaFilePict",
        CfDib => "Dib",
        CfPalette => "Palette",
        CfUnicodeText => "UnicodeText",
        CfEnhMetaFile => "EnhMetaFile",
        CfHdrop => "FileDrop",
        CfDibV5 => "DibV5",
        _ => ReadRegisteredFormatName(format)
    };

    private static string? ReadRegisteredFormatName(uint format)
    {
        var buffer = new StringBuilder(256);
        var length = GetClipboardFormatName(format, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString() : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
