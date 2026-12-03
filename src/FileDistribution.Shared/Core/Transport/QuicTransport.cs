using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FileDistribution.Core.Transport;

/// <summary>
/// QUIC（UDP）备用传输层：TCP 不可达时，主站/从站改走同一端口号的 UDP QUIC 通道。
/// 服务器证书为程序目录内的自签证书，指纹经 UDP 发现应答下发给从站做固定校验。
/// </summary>
public static class QuicTransport
{
    public const string ApplicationProtocol = "filedist";

    private const string CertFileName = "master-quic.pfx";
    private const string CertPassword = "filedist-quic";

    /// <summary>本机是否支持 QUIC（依赖 MsQuic，Win10 21H2+/Win11/Server 2022 内置）。</summary>
    public static bool IsSupported
    {
        get
        {
            try
            {
                return QuicListener.IsSupported;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>加载或生成主站自签名证书（持久化在程序目录，重启后指纹不变）。</summary>
    public static X509Certificate2 GetOrCreateServerCertificate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, CertFileName);
        if (File.Exists(path))
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(path, CertPassword);
            }
            catch
            {
                // 证书文件损坏时重新生成。
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // 忽略。
                }
            }
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=FileDistribution Master", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1", "Server Authentication") }, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));

        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = cert.Export(X509ContentType.Pfx, CertPassword);
        File.WriteAllBytes(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, CertPassword);
    }

    /// <summary>
    /// 启动 QUIC 监听（UDP）。每个入站连接接受一条双向流并交给 handler，
    /// 连接断开或 handler 返回后自动关闭该连接。
    /// </summary>
    public static async Task<QuicListener> StartServerAsync(int port, X509Certificate2 certificate,
        Func<Stream, string, CancellationToken, Task> handleStreamAsync, CancellationToken cancellationToken)
    {
        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Any, port),
            ApplicationProtocols = [new SslApplicationProtocol(ApplicationProtocol)],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultStreamErrorCode = 0,
                DefaultCloseErrorCode = 0,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate
                }
            })
        }, cancellationToken).ConfigureAwait(false);

        _ = Task.Run(() => AcceptLoopAsync(listener, handleStreamAsync, cancellationToken), CancellationToken.None);
        return listener;
    }

    private static async Task AcceptLoopAsync(QuicListener listener,
        Func<Stream, string, CancellationToken, Task> handleStreamAsync, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            QuicConnection connection;
            try
            {
                connection = await listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (QuicException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            catch
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(connection, handleStreamAsync, cancellationToken),
                CancellationToken.None);
        }
    }

    private static async Task HandleConnectionAsync(QuicConnection connection,
        Func<Stream, string, CancellationToken, Task> handleStreamAsync, CancellationToken cancellationToken)
    {
        try
        {
            var remote = connection.RemoteEndPoint?.ToString() ?? "未知";
            await using var stream = await connection.AcceptInboundStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            await handleStreamAsync(stream, remote, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch
        {
            // 单个连接失败不影响监听。
        }
        finally
        {
            try
            {
                await connection.CloseAsync(0).ConfigureAwait(false);
            }
            catch
            {
                // 连接可能已断开。
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>从站侧连接主站 QUIC（UDP）端口并打开一条双向流；证书指纹与发现应答一致才接受。</summary>
    public static async Task<QuicClientSession> ConnectClientAsync(string host, int port,
        string? expectedThumbprint, CancellationToken cancellationToken)
    {
        var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = new DnsEndPoint(host, port),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [new SslApplicationProtocol(ApplicationProtocol)],
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is X509Certificate2 actual &&
                    (string.IsNullOrWhiteSpace(expectedThumbprint) ||
                     string.Equals(actual.Thumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase))
            }
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken)
                .ConfigureAwait(false);
            return new QuicClientSession(connection, stream);
        }
        catch
        {
            try
            {
                await connection.CloseAsync(0).ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }

            throw;
        }
    }
}

/// <summary>从站侧的一个 QUIC 会话：一条双向流 + 所属连接，一并释放。</summary>
public sealed class QuicClientSession(QuicConnection connection, QuicStream stream) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 忽略。
        }

        try
        {
            await connection.CloseAsync(0).ConfigureAwait(false);
        }
        catch
        {
            // 连接可能已断开。
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
