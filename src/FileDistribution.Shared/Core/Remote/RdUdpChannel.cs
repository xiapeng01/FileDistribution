using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 远程桌面画面通道的接收端（主站侧）：监听独立的 UDP 端口，接收从站推来的画面帧。
/// 画面流允许丢帧——接收端只保留最新的完整帧，过期帧直接丢弃，避免延迟累积。
/// </summary>
public sealed class RdUdpReceiver : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<ushort, Reassembly> _pending = new();
    private readonly Dictionary<ushort, VideoReassembly> _videoPending = new();
    private readonly Dictionary<ushort, SessionAuth> _sessions = new();
    private readonly SemaphoreSlim _pendingLock = new(1, 1);
    private Task? _loop;
    private long _lastAuthWarnTicks;

    /// <summary>统计窗口内的完整帧数、丢帧数与字节数（由接收循环更新）。</summary>
    private long _receivedFrames;
    private long _droppedFrames;
    private long _receivedBytes;
    private long _statsStart = Stopwatch.GetTimestamp();

    /// <summary>收到一帧完整画面时触发（参数：会话标识、画面宽、画面高、画面字节）。</summary>
    public event Action<ushort, int, int, byte[]>? FrameReceived;

    /// <summary>通道发生异常时触发（参数：错误说明）。</summary>
    public event Action<string>? Faulted;

    public RdUdpReceiver(int port)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));

        // 必须显式调高接收缓冲区：默认约 64KB 时，连续到达的多个分片会被内核静默丢弃
        // （不抛异常），表现为偶发花屏或重组失败。
        try
        {
            _udp.Client.ReceiveBufferSize = RdFrame.MinReceiveBufferSize;
        }
        catch (SocketException)
        {
            // 缓冲区调高失败不阻断通道：分片丢失由重组超时兜底。
        }
    }

    /// <summary>实际监听的端口（自动分配端口时用于回填给从站）。</summary>
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>
    /// 取走并清空自上次调用以来的接收统计。主站据此判断画面通道是否出现丢帧。
    /// </summary>
    public RdFrameStats GetAndResetStats()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - _statsStart) * 1000.0 / Stopwatch.Frequency;
        var stats = new RdFrameStats(
            Interlocked.Exchange(ref _receivedFrames, 0),
            Interlocked.Exchange(ref _droppedFrames, 0),
            Interlocked.Exchange(ref _receivedBytes, 0),
            elapsedMs);
        _statsStart = now;
        return stats;
    }

    /// <summary>登记一个远程桌面会话的加密密钥、nonce 与从站来源地址。</summary>
    public void RegisterSession(ushort sessionId, byte[] key, byte[] nonce, IPAddress? expectedAddress)
    {
        lock (_sessions)
        {
            _sessions[sessionId] = new SessionAuth(key, nonce, expectedAddress);
        }

        lock (_pendingLock)
        {
            _pending.Remove(sessionId);
            _videoPending.Remove(sessionId);
        }
    }

    /// <summary>会话关闭后注销密钥与重组状态。</summary>
    public void UnregisterSession(ushort sessionId)
    {
        lock (_sessions)
        {
            _sessions.Remove(sessionId);
        }

        lock (_pendingLock)
        {
            _pending.Remove(sessionId);
            _videoPending.Remove(sessionId);
        }
    }

    /// <summary>启动接收循环。</summary>
    public void Start()
    {
        _loop ??= Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await _udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!RdFrame.TryParse(received.Buffer, out var header))
                {
                    continue;
                }

                SessionAuth? auth;
                lock (_sessions)
                {
                    _sessions.TryGetValue(header.SessionId, out auth);
                }

                if (auth is null)
                {
                    continue;
                }

                // 来源地址必须与 TCP 会话的对端一致，防止局域网内其它主机把帧注进画面。
                // TCP 会话地址可能是 IPv4 映射的 IPv6 形式（::ffff:a.b.c.d），UDP 包则是纯 IPv4，
                // 比较前先归一化，否则所有画面帧都会被误拒。
                if (auth.ExpectedAddress is not null &&
                    !NormalizeAddress(auth.ExpectedAddress).Equals(NormalizeAddress(received.RemoteEndPoint.Address)))
                {
                    WarnAuthOnce($"拒绝来源不匹配的远程桌面帧：期望 {auth.ExpectedAddress}，实际 {received.RemoteEndPoint.Address}");
                    continue;
                }

                if (!RdFrame.TryDecrypt(received.Buffer.AsSpan(0, RdFrame.HeaderSize + header.PayloadLength
                        + RdSessionCrypto.TagSize), header, auth.Key, auth.Nonce, out var payload))
                {
                    WarnAuthOnce($"拒绝认证失败的远程桌面帧（会话 {header.SessionId}）");
                    continue;
                }

                byte[]? completed;
                if (header.Type == RdMessageTypes.Nack)
                {
                    continue; // NACK 仅主站发往从站，接收端忽略。
                }

                if (header.Format == RdScreenFrameCodec.FormatH264)
                {
                    completed = await AcceptVideoShardAsync(header, payload,
                        received.RemoteEndPoint, auth, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    completed = await AcceptFragmentAsync(header, payload, cancellationToken).ConfigureAwait(false);
                }

                if (completed is not null)
                {
                    Interlocked.Increment(ref _receivedFrames);
                    Interlocked.Add(ref _receivedBytes, completed.Length);
                    FrameReceived?.Invoke(header.SessionId, header.Width, header.Height, completed);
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
        catch (Exception ex)
        {
            Faulted?.Invoke($"远程桌面画面通道异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 接收一个分片并尝试重组。
    /// 返回非 null 表示该分片完成了一帧画面；返回 null 表示还在等待其它分片。
    /// </summary>
    private async Task<byte[]?> AcceptFragmentAsync(RdFrameHeader header, byte[] payload,
        CancellationToken cancellationToken)
    {
        await _pendingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_pending.TryGetValue(header.SessionId, out var state))
            {
                state = new Reassembly();
                _pending[header.SessionId] = state;
            }

            if (state.HasFrame)
            {
                // 无符号差值同时处理 ushort 回绕：65535 → 0 是正常前进，不是旧帧。
                var forward = unchecked((ushort)(header.FrameNo - state.LastFrameNo));
                if (forward == 0)
                {
                    // 同一帧的其它分片。
                }
                else if (forward > ushort.MaxValue / 2)
                {
                    // 帧号回退：更早的画面，直接丢弃（保持最新帧）。
                    return null;
                }
                else
                {
                    // 帧号跳变说明中间有画面在传输中丢失，累计供自动档位判断网络状况。
                    if (forward > 1)
                    {
                        Interlocked.Add(ref _droppedFrames, forward - 1);
                    }

                    state.LastFrameNo = header.FrameNo;
                    state.Parts.Clear();
                    state.TotalFragments = header.TotalFragments;
                    state.Received = 0;
                }
            }
            else
            {
                state.HasFrame = true;
                state.LastFrameNo = header.FrameNo;
                state.TotalFragments = header.TotalFragments;
            }

            if (header.TotalFragments != state.TotalFragments)
            {
                // 分片数不一致：这一帧不可信，丢弃重新开始。
                state.Parts.Clear();
                state.TotalFragments = header.TotalFragments;
                state.Received = 0;
            }

            if (state.Parts.ContainsKey(header.FragmentIndex))
            {
                // 重复分片，忽略。
                return null;
            }

            state.Parts[header.FragmentIndex] = payload;
            state.Received++;

            if (state.Received < state.TotalFragments)
            {
                return null;
            }

            var full = new byte[state.Parts.Values.Sum(p => p.Length)];
            var offset = 0;
            foreach (var index in state.Parts.Keys.OrderBy(k => k))
            {
                var part = state.Parts[index];
                Buffer.BlockCopy(part, 0, full, offset, part.Length);
                offset += part.Length;
            }

            state.Parts.Clear();
            state.Received = 0;
            return full;
        }
        finally
        {
            _pendingLock.Release();
        }
    }

    /// <summary>接收 H.264 视频流的一个 FEC 分片，必要时通过 XOR 恢复或发送 NACK。</summary>
    private async Task<byte[]?> AcceptVideoShardAsync(RdFrameHeader header, byte[] shard,
        IPEndPoint senderEndPoint, SessionAuth auth, CancellationToken cancellationToken)
    {
        await _pendingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_videoPending.TryGetValue(header.SessionId, out var session))
            {
                session = new VideoReassembly();
                _videoPending[header.SessionId] = session;
            }

            var forward = unchecked((ushort)(header.FrameNo - session.LastFrameNo));
            if (session.HasFrame && forward > ushort.MaxValue / 2)
            {
                return null; // 旧帧，丢弃以保持最新画面。
            }

            if (!session.HasFrame || forward != 0)
            {
                if (session.HasFrame && forward > 1)
                {
                    Interlocked.Add(ref _droppedFrames, forward - 1);
                }

                session.HasFrame = true;
                session.LastFrameNo = header.FrameNo;
                session.Frames.Clear();
                session.NackCount = 0;
                session.LastNackTicks = 0;
            }

            if (!session.Frames.TryGetValue(header.FrameNo, out var frame))
            {
                frame = new VideoReassembly.FrameState(header.TotalFragments);
                session.Frames[header.FrameNo] = frame;
            }

            frame.Shards[header.FragmentIndex] = shard;
            frame.Width = header.Width;
            frame.Height = header.Height;

            if (RdVideoFec.TryAssemble(frame.Shards, out var payload, out var missing))
            {
                session.Frames.Remove(header.FrameNo);
                return payload;
            }

            // 仅对最新帧请求重传，避免为已经过期的画面浪费带宽。
            var now = Environment.TickCount64;
            if (missing.Count > 0 && missing.Count <= RdVideoStream.MaxNackIndices
                && session.NackCount < 3 && now - session.LastNackTicks >= 30)
            {
                session.NackCount++;
                session.LastNackTicks = now;
                var nack = RdVideoNack.Encode(header.FrameNo, missing);
                var packet = RdFrame.EncodePacket(RdMessageTypes.Nack, header.SessionId,
                    header.FrameNo, 1, 0, nack, 0, 0, auth.Nonce, auth.Key);
                try
                {
                    await _udp.SendAsync(packet, senderEndPoint, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // 重传请求失败不影响主流程。
                }
            }

            return null;
        }
        finally
        {
            _pendingLock.Release();
        }
    }

    /// <summary>把 IPv4 映射的 IPv6 地址（::ffff:a.b.c.d）归一化为纯 IPv4。</summary>
    private static IPAddress NormalizeAddress(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private void WarnAuthOnce(string message)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastAuthWarnTicks) < 2000)
        {
            return;
        }

        Interlocked.Exchange(ref _lastAuthWarnTicks, now);
        Faulted?.Invoke(message);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // 忽略。
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
        }

        _udp.Dispose();
        _cts.Dispose();
        _pendingLock.Dispose();
    }

    private sealed record SessionAuth(byte[] Key, byte[] Nonce, IPAddress? ExpectedAddress);

    private sealed class Reassembly
    {
        public Dictionary<ushort, byte[]> Parts { get; } = new();

        /// <summary>是否收到过本会话的帧（用于区分首帧与帧号回绕）。</summary>
        public bool HasFrame { get; set; }

        public ushort LastFrameNo { get; set; }

        public ushort TotalFragments { get; set; }

        public int Received { get; set; }
    }

    private sealed class VideoReassembly
    {
        public Dictionary<ushort, FrameState> Frames { get; } = new();
        public bool HasFrame { get; set; }
        public ushort LastFrameNo { get; set; }
        public int NackCount { get; set; }
        public long LastNackTicks { get; set; }

        public sealed class FrameState(ushort totalFragments)
        {
            public Dictionary<ushort, byte[]> Shards { get; } = new();
            public ushort TotalFragments { get; } = totalFragments;
            public int Width { get; set; }
            public int Height { get; set; }
        }
    }
}

/// <summary>画面通道的窗口统计：完整帧数、丢失帧数、接收字节数与窗口时长。</summary>
public readonly record struct RdFrameStats(long Frames, long Dropped, long Bytes, double ElapsedMs);

/// <summary>
/// 远程桌面画面通道的发送端（从站侧）：把采集到的画面编码成帧并通过 UDP 推给主站。
/// 推流失败不影响主连接——画面流是尽力而为的，丢了顶多花屏，不应中断文件分发。
/// </summary>
public sealed class RdUdpSender : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _masterEndPoint;
    private readonly byte[] _nonce;
    private readonly byte[] _key;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _cacheLock = new();
    private readonly List<byte[]> _videoShards = new();
    private Task? _nackLoop;
    private ushort _frameNo;
    private ushort _videoFrameNo;
    private ushort _cachedSessionId;
    private int _nackCount;

    public RdUdpSender(IPEndPoint masterEndPoint, byte[] nonce, byte[] key)
    {
        _masterEndPoint = masterEndPoint;
        _nonce = nonce;
        _key = key;
        _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = false };
        try
        {
            _udp.Client.ReceiveBufferSize = RdFrame.MinReceiveBufferSize;
            _udp.Client.SendBufferSize = RdFrame.MinReceiveBufferSize;
        }
        catch (SocketException)
        {
            // 忽略。
        }
    }

    /// <summary>发送一帧画面（内部自动分片）。</summary>
    public async Task SendFrameAsync(ushort sessionId, byte[] payload, int width, int height,
        CancellationToken cancellationToken)
    {
        if (payload.Length == 0)
        {
            return;
        }

        var frameNo = unchecked(_frameNo++);
        var format = payload.Length > 0 && payload[0] == RdScreenFrameCodec.FormatTiled
            ? RdScreenFrameCodec.FormatTiled
            : RdScreenFrameCodec.FormatLegacyJpeg;
        var packets = RdFrame.Encode(sessionId, frameNo, payload, width, height, _nonce, _key, format);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var packet in packets)
            {
                await _udp.SendAsync(packet, _masterEndPoint, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>发送一帧 H.264 视频流（MTU 分片 + XOR FEC + NACK 重传缓存）。</summary>
    public async Task SendVideoFrameAsync(ushort sessionId, ushort frameNo, byte[] payload,
        int width, int height, CancellationToken cancellationToken)
    {
        if (payload.Length == 0)
        {
            return;
        }

        var shards = RdVideoFec.Split(payload, out _);
        var packets = new List<byte[]>(shards.Count);
        for (var i = 0; i < shards.Count; i++)
        {
            packets.Add(RdFrame.EncodePacket(RdMessageTypes.ScreenFrame, sessionId, frameNo,
                (ushort)shards.Count, (ushort)i, shards[i], width, height,
                _nonce, _key, RdScreenFrameCodec.FormatH264));
        }

        lock (_cacheLock)
        {
            _cachedSessionId = sessionId;
            _videoFrameNo = frameNo;
            _videoShards.Clear();
            _videoShards.AddRange(shards);
            _nackCount = 0;
        }

        _nackLoop ??= Task.Run(() => ReceiveNackLoopAsync(_cts.Token), CancellationToken.None);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var i = 0; i < packets.Count; i++)
            {
                // 大帧（如原画关键帧可达数百个分片）突发限速：每 128 片让出 1ms，
                // 避免瞬时突发压满接收端内核缓冲造成整帧丢失。
                if (i > 0 && i % 128 == 0)
                {
                    await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                }

                await _udp.SendAsync(packets[i], _masterEndPoint, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveNackLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await _udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!RdFrame.TryParse(received.Buffer, out var header) || header.Type != RdMessageTypes.Nack)
                {
                    continue;
                }

                if (!RdFrame.TryDecrypt(received.Buffer.AsSpan(0, RdFrame.HeaderSize + header.PayloadLength
                        + RdSessionCrypto.TagSize), header, _key, _nonce, out var payload))
                {
                    continue;
                }

                if (!RdVideoNack.TryParse(payload, out var frameNo, out var missing))
                {
                    continue;
                }

                List<byte[]> shards;
                int nackCount;
                lock (_cacheLock)
                {
                    if (header.SessionId != _cachedSessionId || frameNo != _videoFrameNo
                        || _nackCount >= RdVideoStream.MaxNackRetransmits)
                    {
                        continue;
                    }

                    _nackCount++;
                    nackCount = _nackCount;
                    shards = _videoShards.ToList();
                }

                await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach (var index in missing)
                    {
                        if (index >= shards.Count) continue;
                        var packet = RdFrame.EncodePacket(RdMessageTypes.ScreenFrame, header.SessionId,
                            frameNo, (ushort)shards.Count, index, shards[index],
                            header.Width, header.Height, _nonce, _key, RdScreenFrameCodec.FormatH264);
                        await _udp.SendAsync(packet, _masterEndPoint, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (SocketException)
                {
                    // 重传失败不影响主流程。
                }
                finally
                {
                    _sendLock.Release();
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
        catch (SocketException)
        {
            // 通道异常时停止 NACK 循环，不影响正常推流。
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // 忽略。
        }

        if (_nackLoop is not null)
        {
            try
            {
                await _nackLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
        }

        _udp.Dispose();
        _sendLock.Dispose();
        _cts.Dispose();
    }
}
