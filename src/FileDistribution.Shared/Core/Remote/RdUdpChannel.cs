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
    private readonly SemaphoreSlim _pendingLock = new(1, 1);
    private Task? _loop;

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

                var payload = new byte[header.PayloadLength];
                received.Buffer.AsSpan(RdFrame.HeaderSize, header.PayloadLength).CopyTo(payload);

                var completed = await AcceptFragmentAsync(header, payload, cancellationToken).ConfigureAwait(false);
                if (completed is not null)
                {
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

            // 帧号回退说明是更早的画面，直接丢弃（保持最新帧）。
            if (header.FrameNo < state.LastFrameNo)
            {
                return null;
            }

            // 收到更新的帧号：丢弃上一帧未完成的分片（它已经过期）。
            if (header.FrameNo != state.LastFrameNo)
            {
                state.LastFrameNo = header.FrameNo;
                state.Parts.Clear();
                state.TotalFragments = header.TotalFragments;
                state.Received = 0;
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

    private sealed class Reassembly
    {
        public Dictionary<ushort, byte[]> Parts { get; } = new();

        public ushort LastFrameNo { get; set; }

        public ushort TotalFragments { get; set; }

        public int Received { get; set; }
    }
}

/// <summary>
/// 远程桌面画面通道的发送端（从站侧）：把采集到的画面编码成帧并通过 UDP 推给主站。
/// 推流失败不影响主连接——画面流是尽力而为的，丢了顶多花屏，不应中断文件分发。
/// </summary>
public sealed class RdUdpSender : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _masterEndPoint;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ushort _frameNo;

    public RdUdpSender(IPEndPoint masterEndPoint)
    {
        _masterEndPoint = masterEndPoint;
        _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = false };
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
        var packets = RdFrame.Encode(sessionId, frameNo, payload, width, height);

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

    public ValueTask DisposeAsync()
    {
        _udp.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
