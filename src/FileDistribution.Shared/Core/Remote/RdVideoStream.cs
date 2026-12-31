using System.Buffers.Binary;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 远程桌面 H.264 视频流协议：视频帧负载、MTU 分片、XOR FEC 与 NACK 重传。
///
/// 视频帧负载（RdFrame 的 format=3）：
/// <code>
/// 偏移  长度  含义
///  0     1   格式版本（RdScreenFrameCodec.FormatH264 = 3）
///  1     1   标志位（bit0=关键帧，bit1=光标坐标有效）
///  2     2   原始画面宽度（显示尺寸，未作宏块对齐）
///  4     2   原始画面高度
///  6     2   光标归一化 X（65535 表示无光标）
///  8     2   光标归一化 Y
/// 10     4   H.264 Annex-B 字节流长度
/// 14     n   H.264 Annex-B 字节流（含 SPS/PPS）
/// </code>
///
/// 每个加密分片的明文前 4 字节为整帧负载长度，后接不超过 ChunkSize 的分片数据；
/// 每 DataShardsPerGroup 个数据分片生成 1 个 XOR 校验分片，可恢复组内任意 1 个丢失分片。
/// </summary>
public static class RdVideoStream
{
    /// <summary>单个加密分片的明文数据上限；加上帧头与 GCM 标签后低于 1500 MTU。</summary>
    public const int ChunkSize = 1200;

    /// <summary>每个 FEC 组的数据分片数。</summary>
    public const int DataShardsPerGroup = 8;

    /// <summary>每个 FEC 组的校验分片数（XOR：可恢复组内 1 个丢失分片）。</summary>
    public const int ParityShardsPerGroup = 1;

    /// <summary>单帧允许的最大视频负载（防止异常分配）。</summary>
    public const int MaxFramePayload = 4 * 1024 * 1024;

    /// <summary>分片明文前缀长度（uint32 整帧负载长度）。</summary>
    public const int ShardPrefixSize = 4;

    /// <summary>一次 NACK 最多请求的丢失分片数。</summary>
    public const int MaxNackIndices = 16;

    /// <summary>NACK 的最大重传次数（防止网络极差时无限放大流量）。</summary>
    public const int MaxNackRetransmits = 2;
}

/// <summary>解析后的 H.264 视频帧。</summary>
public sealed record RdVideoFrame(
    bool IsKeyFrame,
    int Width,
    int Height,
    int CursorX,
    int CursorY,
    byte[] Bitstream)
{
    public bool HasCursor => CursorX < 65535 && CursorY < 65535;
}

/// <summary>H.264 视频帧负载编解码。</summary>
public static class RdVideoFrameCodec
{
    private const int HeaderLength = 14;
    private const byte FlagKeyFrame = 1;
    private const byte FlagCursorValid = 2;

    public static byte[] Encode(byte[] bitstream, int width, int height, bool isKeyFrame,
        int cursorX = 65535, int cursorY = 65535)
    {
        ArgumentNullException.ThrowIfNull(bitstream);
        var buffer = new byte[HeaderLength + bitstream.Length];
        buffer[0] = RdScreenFrameCodec.FormatH264;
        buffer[1] = (byte)((isKeyFrame ? FlagKeyFrame : 0)
            | (cursorX < 65535 && cursorY < 65535 ? FlagCursorValid : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2),
            (ushort)Math.Clamp(cursorX, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2),
            (ushort)Math.Clamp(cursorY, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(10, 4), (uint)bitstream.Length);
        Buffer.BlockCopy(bitstream, 0, buffer, HeaderLength, bitstream.Length);
        return buffer;
    }

    public static bool TryParse(byte[] payload, out RdVideoFrame? frame)
    {
        frame = null;
        if (payload.Length < HeaderLength || payload[0] != RdScreenFrameCodec.FormatH264)
        {
            return false;
        }

        var bitstreamLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(10, 4));
        if (bitstreamLength < 0 || bitstreamLength > RdVideoStream.MaxFramePayload
            || payload.Length != HeaderLength + bitstreamLength || bitstreamLength == 0)
        {
            return false;
        }

        var flags = payload[1];
        var width = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
        var cursorX = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
        var cursorY = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(8, 2));
        if ((flags & FlagCursorValid) == 0)
        {
            cursorX = ushort.MaxValue;
            cursorY = ushort.MaxValue;
        }

        var bitstream = new byte[bitstreamLength];
        Buffer.BlockCopy(payload, HeaderLength, bitstream, 0, bitstreamLength);
        frame = new RdVideoFrame((flags & FlagKeyFrame) != 0, width, height, cursorX, cursorY, bitstream);
        return true;
    }
}

/// <summary>MTU 分片与 XOR FEC 编解码。</summary>
public static class RdVideoFec
{
    /// <summary>把整帧负载拆成数据分片并生成 XOR 校验分片。</summary>
    public static List<byte[]> Split(byte[] payload, out int dataCount)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0 || payload.Length > RdVideoStream.MaxFramePayload)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        dataCount = (payload.Length + RdVideoStream.ChunkSize - 1) / RdVideoStream.ChunkSize;
        var chunks = new byte[dataCount][];
        for (var i = 0; i < dataCount; i++)
        {
            var offset = i * RdVideoStream.ChunkSize;
            var length = Math.Min(RdVideoStream.ChunkSize, payload.Length - offset);
            chunks[i] = new byte[length];
            Buffer.BlockCopy(payload, offset, chunks[i], 0, length);
        }

        var shards = new List<byte[]>(dataCount + (dataCount + RdVideoStream.DataShardsPerGroup - 1)
            / RdVideoStream.DataShardsPerGroup);
        foreach (var chunk in chunks)
        {
            shards.Add(WithPrefix(payload.Length, chunk));
        }

        for (var groupStart = 0; groupStart < dataCount; groupStart += RdVideoStream.DataShardsPerGroup)
        {
            var groupEnd = Math.Min(dataCount, groupStart + RdVideoStream.DataShardsPerGroup);
            var parityLength = 0;
            for (var i = groupStart; i < groupEnd; i++)
            {
                parityLength = Math.Max(parityLength, chunks[i].Length);
            }

            var parity = new byte[parityLength];
            for (var i = groupStart; i < groupEnd; i++)
            {
                for (var j = 0; j < chunks[i].Length; j++)
                {
                    parity[j] ^= chunks[i][j];
                }
            }

            shards.Add(WithPrefix(payload.Length, parity));
        }

        return shards;
    }

    private static byte[] WithPrefix(int frameLength, byte[] chunk)
    {
        var result = new byte[RdVideoStream.ShardPrefixSize + chunk.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), (uint)frameLength);
        Buffer.BlockCopy(chunk, 0, result, RdVideoStream.ShardPrefixSize, chunk.Length);
        return result;
    }

    /// <summary>
    /// 尝试重组整帧；若数据分片有缺失且 FEC 无法恢复，返回缺失的数据分片序号供 NACK 重传。
    /// </summary>
    public static bool TryAssemble(IReadOnlyDictionary<ushort, byte[]> shards,
        out byte[] payload, out List<ushort> missing)
    {
        payload = [];
        missing = [];
        if (shards.Count == 0)
        {
            return false;
        }

        var first = shards.Values.First();
        if (first.Length < RdVideoStream.ShardPrefixSize)
        {
            return false;
        }

        var frameLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(0, 4));
        if (frameLength <= 0 || frameLength > RdVideoStream.MaxFramePayload)
        {
            return false;
        }

        var dataCount = (frameLength + RdVideoStream.ChunkSize - 1) / RdVideoStream.ChunkSize;
        var groups = (dataCount + RdVideoStream.DataShardsPerGroup - 1) / RdVideoStream.DataShardsPerGroup;
        if (shards.Count < dataCount)
        {
            return false;
        }

        var chunks = new byte[dataCount][];
        for (var i = 0; i < dataCount; i++)
        {
            if (shards.TryGetValue((ushort)i, out var shard))
            {
                chunks[i] = Slice(shard, frameLength);
            }
        }

        for (var g = 0; g < groups; g++)
        {
            var groupStart = g * RdVideoStream.DataShardsPerGroup;
            var groupEnd = Math.Min(dataCount, groupStart + RdVideoStream.DataShardsPerGroup);
            var parityIndex = (ushort)(dataCount + g);
            var missingInGroup = new List<int>();
            var maxLength = 0;
            for (var i = groupStart; i < groupEnd; i++)
            {
                if (chunks[i] is null)
                {
                    missingInGroup.Add(i);
                }
                else
                {
                    maxLength = Math.Max(maxLength, chunks[i]!.Length);
                }
            }

            if (missingInGroup.Count == 0)
            {
                continue;
            }

            if (missingInGroup.Count == 1 && shards.TryGetValue(parityIndex, out var parityShard))
            {
                var parity = Slice(parityShard, frameLength);
                maxLength = Math.Max(maxLength, parity.Length);
                var recovered = new byte[maxLength];
                Buffer.BlockCopy(parity, 0, recovered, 0, parity.Length);
                for (var i = groupStart; i < groupEnd; i++)
                {
                    if (chunks[i] is null) continue;
                    for (var j = 0; j < chunks[i]!.Length && j < recovered.Length; j++)
                    {
                        recovered[j] ^= chunks[i]![j];
                    }
                }

                var miss = missingInGroup[0];
                var expected = Math.Min(RdVideoStream.ChunkSize, frameLength - miss * RdVideoStream.ChunkSize);
                chunks[miss] = new byte[expected];
                Buffer.BlockCopy(recovered, 0, chunks[miss]!, 0, expected);
            }
            else
            {
                foreach (var i in missingInGroup)
                {
                    missing.Add((ushort)i);
                }
            }
        }

        if (missing.Count > 0)
        {
            return false;
        }

        payload = new byte[frameLength];
        var offset = 0;
        for (var i = 0; i < dataCount; i++)
        {
            Buffer.BlockCopy(chunks[i]!, 0, payload, offset, chunks[i]!.Length);
            offset += chunks[i]!.Length;
        }

        return true;
    }

    private static byte[] Slice(byte[] shard, int frameLength)
    {
        var max = Math.Min(RdVideoStream.ChunkSize,
            Math.Max(0, frameLength - 0));
        var length = Math.Min(shard.Length - RdVideoStream.ShardPrefixSize, max);
        var chunk = new byte[length];
        Buffer.BlockCopy(shard, RdVideoStream.ShardPrefixSize, chunk, 0, length);
        return chunk;
    }
}

/// <summary>主站向从站发送的丢包重传请求（NACK）负载。</summary>
public static class RdVideoNack
{
    public static byte[] Encode(ushort frameNo, IReadOnlyList<ushort> missingIndices)
    {
        var count = Math.Min(missingIndices.Count, RdVideoStream.MaxNackIndices);
        var buffer = new byte[3 + count * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), frameNo);
        buffer[2] = (byte)count;
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(3 + i * 2, 2), missingIndices[i]);
        }

        return buffer;
    }

    public static bool TryParse(byte[] payload, out ushort frameNo, out List<ushort> missingIndices)
    {
        frameNo = 0;
        missingIndices = [];
        if (payload.Length < 3 || (payload.Length - 3) % 2 != 0)
        {
            return false;
        }

        var count = payload[2];
        if (count > RdVideoStream.MaxNackIndices || payload.Length != 3 + count * 2)
        {
            return false;
        }

        frameNo = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(0, 2));
        for (var i = 0; i < count; i++)
        {
            missingIndices.Add(BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(3 + i * 2, 2)));
        }

        return true;
    }
}
