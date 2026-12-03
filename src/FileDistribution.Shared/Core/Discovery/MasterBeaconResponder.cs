using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace FileDistribution.Core.Discovery;

/// <summary>主站侧的 UDP 发现应答器。</summary>
public sealed class MasterBeaconResponder : IAsyncDisposable
{
    private UdpClient? _udp;
    private Task? _loop;
    private volatile bool _stopped;

    public bool IsRunning => _udp is not null && !_stopped;

    public void Start(int discoveryPort, Func<BeaconMessage> beaconFactory, CancellationToken cancellationToken)
    {
        Stop();

        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        udp.EnableBroadcast = true;

        _udp = udp;
        _stopped = false;
        _loop = Task.Run(() => LoopAsync(beaconFactory, cancellationToken));
    }

    private async Task LoopAsync(Func<BeaconMessage> beaconFactory, CancellationToken cancellationToken)
    {
        var udp = _udp;
        if (udp is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested && !_stopped)
        {
            try
            {
                var received = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(received.Buffer);
                if (!text.Trim().Equals(DiscoveryProtocol.Request, StringComparison.Ordinal))
                {
                    continue;
                }

                var beacon = beaconFactory();
                var payload = JsonSerializer.SerializeToUtf8Bytes(beacon, DiscoveryProtocol.JsonOptions);
                await udp.SendAsync(payload, received.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested || _stopped)
                {
                    break;
                }

                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                if (cancellationToken.IsCancellationRequested || _stopped)
                {
                    break;
                }
            }
        }
    }

    public void Stop()
    {
        _stopped = true;
        try
        {
            _udp?.Dispose();
        }
        catch
        {
            // 忽略。
        }

        _udp = null;
        _loop = null;
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
