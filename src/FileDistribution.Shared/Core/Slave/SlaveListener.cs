using System.Net;
using System.Net.Sockets;
using FileDistribution.Services;

namespace FileDistribution.Core.Slave;

/// <summary>
/// 从站入站监听：监听一个 TCP 端口，接受主站主动发起的连接。
///
/// 收到的 <see cref="TcpClient"/> 交给宿主，由宿主创建 <see cref="SlaveAgent"/> 并调用
/// <see cref="SlaveAgent.AcceptAsync"/>，从而复用与从站主动连接完全一致的握手和消息处理链路。
/// </summary>
public sealed class SlaveListener : IAsyncDisposable
{
    private readonly LogService _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public SlaveListener(LogService log)
    {
        _log = log;
    }

    public bool IsRunning => _listener is not null;

    public int Port { get; private set; }

    /// <summary>收到一个主站主动连接；宿主负责握手与会话管理，异常时本类关闭 socket。</summary>
    public event Func<TcpClient, Task>? ClientAccepted;

    public void Start(int port)
    {
        if (IsRunning || port <= 0)
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Any, port);
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            listener.Stop();
            throw new InvalidOperationException($"从站监听端口 {port} 启动失败：{ex.Message}", ex);
        }

        _listener = listener;
        Port = port;
        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        _log.Success($"从站监听已启动（TCP {port}），等待主站主动连接。");
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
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
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            var handler = ClientAccepted;
            if (handler is null)
            {
                client.Close();
                return;
            }

            await handler(client).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"处理主站主动连接失败：{ex.Message}");
            try
            {
                client.Close();
            }
            catch
            {
                // 忽略。
            }
        }
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        _cts = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略。
        }

        _listener = null;
        Port = 0;

        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略停止超时。
            }
        }

        _acceptTask = null;
        cts?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
