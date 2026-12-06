using System.Buffers.Binary;

namespace FileDistribution.Core.Remote;

/// <summary>远程桌面 UDP 通道的消息类型。</summary>
public static class RdMessageTypes
{
    /// <summary>画面帧（从站 → 主站）。</summary>
    public const byte ScreenFrame = 1;
}

/// <summary>远程桌面画质预设：压缩率与帧率直接决定带宽占用。</summary>
public sealed record RdQualityPreset(string Name, int Quality, double Scale, int Fps)
{
    /// <summary>
    /// 预设档位。Scale 为画面缩放比例（0.5 表示半分辨率），
    /// 缩放比压缩质量更有效地降低带宽——实测同样 1080p 下 50% 缩放体积约为全尺寸的四分之一。
    /// </summary>
    public static readonly IReadOnlyList<RdQualityPreset> Presets =
    [
        new("极低", 30, 0.50, 5),
        new("低", 50, 0.50, 10),
        new("标准", 75, 1.00, 15),
        new("高", 90, 1.00, 25)
    ];

    /// <summary>默认档位（低：约 2.4 MB/s，局域网与一般广域网都够用）。</summary>
    public static RdQualityPreset Default { get; } = Presets[1];

    /// <summary>自动档位序号：自动(画质优先)。</summary>
    public const int AutoQualityFirst = 4;

    /// <summary>自动档位序号：自动(帧率优先)。</summary>
    public const int AutoFrameRateFirst = 5;

    /// <summary>下拉框的全部选项：4 个固定档 + 2 个自动档。</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        .. Presets.Select(p => p.Name),
        "自动(画质优先)",
        "自动(帧率优先)"
    ];

    /// <summary>按序号取预设；越界时回退到默认档。</summary>
    public static RdQualityPreset ByIndex(int index)
        => index >= 0 && index < Presets.Count ? Presets[index] : Default;

    /// <summary>按名称取预设；找不到时回退到默认档。</summary>
    public static RdQualityPreset ByName(string? name)
        => Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)) ?? Default;

    /// <summary>
    /// 自定义档位：压缩率（0-100）与缩放比例、帧率都可单独指定。
    /// 压缩率直接对应 JPEG 编码质量——数值越低画面越糊、体积越小。
    /// </summary>
    public static RdQualityPreset Custom(int quality, double scale, int fps)
        => new("自定义", Math.Clamp(quality, 1, 100), Math.Clamp(scale, 0.1, 1.0), Math.Clamp(fps, 1, 60));

    /// <summary>档位序号：预设返回其下标，自定义返回 -1。</summary>
    public int PresetIndex
    {
        get
        {
            for (var i = 0; i < Presets.Count; i++)
            {
                if (Presets[i] == this)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}

/// <summary>
/// 远程桌面 UDP 帧格式：
/// <code>
/// 偏移  长度  含义
///  0     1   消息类型（RdMessageTypes）
///  1     2   会话标识（ushort，主站分配，用于把画面帧关联到具体从站会话）
///  3     2   帧号（ushort，递增；接收端据此丢弃过期的画面）
///  5     2   总分片数（ushort，1 表示未分片）
///  7     2   分片序号（ushort，从 0 开始）
///  9     2   本片负载长度（ushort）
/// 11     1   保留
/// 12     2   画面宽度（像素，缩放后的实际尺寸）
/// 14     2   画面高度（像素，缩放后的实际尺寸）
/// 16     n   负载（JPEG 数据）
/// </code>
/// 单个数据报的总长度不得超过 65507 字节（IPv4 协议上限），因此超长画面帧必须分片。
/// </summary>
public static class RdFrame
{
    /// <summary>帧头长度（字节）。</summary>
    public const int HeaderSize = 16;

    /// <summary>
    /// 单个数据报允许的最大负载。取 60000 是为 UDP 协议上限 65507 留出余量
    /// （IP 头 20 + UDP 头 8 + 帧头 16 = 44 字节开销）。
    /// </summary>
    public const int MaxPayloadPerPacket = 60000;

    /// <summary>
    /// 接收缓冲区下限。默认的 UDP 接收缓冲区仅约 64KB，连续到达的多个分片会被内核
    /// 静默丢弃（不抛异常），表现为偶发花屏或重组失败，因此必须显式调高。
    /// </summary>
    public const int MinReceiveBufferSize = 2 * 1024 * 1024;

    /// <summary>把一帧画面编码为一个或多个数据报。</summary>
    public static List<byte[]> Encode(ushort sessionId, ushort frameNo, byte[] payload,
        int width = 0, int height = 0)
    {
        if (payload.Length == 0)
        {
            return [BuildPacket(RdMessageTypes.ScreenFrame, sessionId, frameNo, 1, 0, [], width, height)];
        }

        var total = (payload.Length + MaxPayloadPerPacket - 1) / MaxPayloadPerPacket;
        if (total > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "画面过大，分片数超出范围。");
        }

        var packets = new List<byte[]>(total);
        for (var i = 0; i < total; i++)
        {
            var offset = i * MaxPayloadPerPacket;
            var length = Math.Min(MaxPayloadPerPacket, payload.Length - offset);
            var slice = new byte[length];
            Buffer.BlockCopy(payload, offset, slice, 0, length);
            packets.Add(BuildPacket(RdMessageTypes.ScreenFrame, sessionId, frameNo, (ushort)total, (ushort)i, slice,
                width, height));
        }

        return packets;
    }

    private static byte[] BuildPacket(byte type, ushort sessionId, ushort frameNo, ushort totalFragments,
        ushort fragmentIndex, byte[] payload, int width, int height)
    {
        var packet = new byte[HeaderSize + payload.Length];
        packet[0] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1, 2), sessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3, 2), frameNo);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(5, 2), totalFragments);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7, 2), fragmentIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(12, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(14, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
        payload.CopyTo(packet, HeaderSize);
        return packet;
    }

    /// <summary>解析数据报；格式非法时返回 false。</summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out RdFrameHeader header)
    {
        header = default;
        if (packet.Length < HeaderSize)
        {
            return false;
        }

        var type = packet[0];
        if (type != RdMessageTypes.ScreenFrame)
        {
            return false;
        }

        var sessionId = BinaryPrimitives.ReadUInt16LittleEndian(packet[1..3]);
        var frameNo = BinaryPrimitives.ReadUInt16LittleEndian(packet[3..5]);
        var total = BinaryPrimitives.ReadUInt16LittleEndian(packet[5..7]);
        var index = BinaryPrimitives.ReadUInt16LittleEndian(packet[7..9]);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet[9..11]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(packet[12..14]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(packet[14..16]);

        if (total == 0 || index >= total || length > MaxPayloadPerPacket)
        {
            return false;
        }

        if (packet.Length < HeaderSize + length)
        {
            return false;
        }

        header = new RdFrameHeader(type, sessionId, frameNo, total, index, length, width, height);
        return true;
    }
}

/// <summary>解析后的远程桌面帧头。</summary>
public readonly record struct RdFrameHeader(
    byte Type,
    ushort SessionId,
    ushort FrameNo,
    ushort TotalFragments,
    ushort FragmentIndex,
    int PayloadLength,
    int Width,
    int Height);
