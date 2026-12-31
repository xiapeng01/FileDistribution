using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileDistribution.Core.Protocol;

/// <summary>应用层消息类型。</summary>
public static class MessageTypes
{
    // 从站 -> 主站
    public const string Hello = "hello";
    public const string Status = "status";
    public const string Result = "result";
    public const string Pong = "pong";
    public const string Notice = "notice";
    public const string TargetAck = "targetAck";

    /// <summary>单文件续传探测应答：从站回报已收到的字节数（从站 → 主站）。</summary>
    public const string SingleFileProbeAck = "singleFileProbeAck";

    /// <summary>目录列表结果（从站 → 主站，条目放在二进制负载中）。</summary>
    public const string FsListResult = "fsListResult";

    /// <summary>快捷位置结果：常用目录与驱动器（从站 → 主站，条目放在二进制负载中）。</summary>
    public const string FsPlacesResult = "fsPlacesResult";

    /// <summary>从站向主站发送文件/文件夹的开始、分块与结束。</summary>
    public const string UploadBegin = "uploadBegin";
    public const string UploadChunk = "uploadChunk";
    public const string UploadEnd = "uploadEnd";

    /// <summary>整批打包传输应答（从站 → 主站）。旧版从站不会回应，主站据此判断不支持。</summary>
    public const string BatchAck = "batchAck";

    // 主站 -> 从站
    public const string HelloAck = "helloAck";
    public const string DeployBegin = "deployBegin";
    public const string DeployChunk = "deployChunk";
    public const string DeployEnd = "deployEnd";
    public const string Ping = "ping";
    public const string Kick = "kick";
    public const string SetTarget = "setTarget";
    public const string RunScript = "runScript";
    public const string ScriptResult = "scriptResult";
    public const string ScriptDecision = "scriptDecision";
    public const string RunProcess = "runProcess";
    public const string KillProcess = "killProcess";

    /// <summary>清空从站目标目录内容：从站接收完成并校验通过后执行。</summary>
    public const string ClearTarget = "clearTarget";

    /// <summary>单文件续传探测：询问从站已收到多少字节（主站 → 从站）。</summary>
    public const string SingleFileProbe = "singleFileProbe";

    /// <summary>枚举从站目录（主站 → 从站）。</summary>
    public const string FsList = "fsList";

    /// <summary>获取从站的常用目录与驱动器列表（主站 → 从站）。</summary>
    public const string FsPlaces = "fsPlaces";

    /// <summary>请求从站发送文件/文件夹到主站（主站 → 从站）。</summary>
    public const string FsPull = "fsPull";

    /// <summary>
    /// 整批打包传输开始（主站 → 从站）：负载是把本次勾选的多个文件/文件夹打成的单个压缩包，
    /// 从站解压到 TargetPath 根下（保持各条目名称），而不是追加成子文件夹。
    /// </summary>
    public const string BatchBegin = "batchBegin";

    // 远程桌面（主站 ↔ 从站，独立的 UDP 通道）

    /// <summary>远程桌面画面帧（从站 → 主站，走独立的 UDP 通道）。</summary>
    public const string ScreenFrame = "screenFrame";

    /// <summary>远程桌面输入事件（主站 → 从站，走现有 TCP 可靠连接）。</summary>
    public const string InputEvent = "inputEvent";

    /// <summary>远程桌面会话开启（主站 → 从站，走现有 TCP 可靠连接）。</summary>
    public const string RemoteDesktopOpen = "rdOpen";

    /// <summary>远程桌面会话关闭（主站 → 从站，走现有 TCP 可靠连接）。</summary>
    public const string RemoteDesktopClose = "rdClose";

    /// <summary>远程桌面画面通道统计（主站 → 从站，走现有 TCP 可靠连接）。</summary>
    public const string RemoteDesktopStats = "rdStats";

    /// <summary>剪贴板内容同步（主站 ⇄ 从站，走现有 TCP 可靠连接，负载是序列化后的剪贴板内容）。</summary>
    public const string ClipboardSync = "clipSync";

    /// <summary>剪贴板同步开关（主站 → 从站，走现有 TCP 可靠连接）。</summary>
    public const string ClipboardSyncMode = "clipSyncMode";

    /// <summary>
    /// 从站向主站请求上传拖放的文件（从站 → 主站，走现有 TCP 可靠连接）。
    ///
    /// 与 fsPull 的区别：fsPull 是"主站点名要某个路径"，
    /// 本消息是"从站把用户拖进来的东西交给主站"，主站收到后回 clipDropAccept。
    /// </summary>
    public const string ClipDropRequest = "clipDropReq";

    /// <summary>主站接受从站拖放上传的应答（主站 → 从站）。</summary>
    public const string ClipDropAccept = "clipDropAcc";

    /// <summary>
    /// 主站请求从站解析拖放落点目录（主站 → 从站）。
    /// 负载是画面上的归一化坐标，从站据此探测自己屏幕上该位置对应的目录。
    /// </summary>
    public const string ClipDropResolve = "clipDropRes";

    /// <summary>
    /// 主站为从站指定名称（主站 → 从站）。
    /// 从站保存后回 <see cref="SlaveNameAck"/>；名称只由主站可改。
    /// </summary>
    public const string SetSlaveName = "setName";

    /// <summary>从站对指定名称的应答（从站 → 主站）。</summary>
    public const string SlaveNameAck = "nameAck";
}

/// <summary>所有消息共用的信封结构，二进制负载由帧协议单独携带。</summary>
public sealed class Envelope
{
    public string Type { get; set; } = string.Empty;

    public string? ClientId { get; set; }

    public string? ClientName { get; set; }

    public string? MachineName { get; set; }

    public string? AppVersion { get; set; }

    /// <summary>客户端类型：gui（图形界面，默认）/ console（控制台）。</summary>
    public string? ClientType { get; set; }

    public string? MasterId { get; set; }

    public string? MasterName { get; set; }

    public int Port { get; set; }

    public bool Accepted { get; set; }

    public string? Reason { get; set; }

    public string? JobId { get; set; }

    public string? FileName { get; set; }

    public long TotalBytes { get; set; }

    public string? Sha256 { get; set; }

    /// <summary>单文件续传：从站已收到的字节数（探测应答与 deployBegin 使用）。</summary>
    public long ResumeOffset { get; set; }

    /// <summary>deployBegin 专用：true 表示这是主站升级包，从站接收后应自升级重启而非替换目标目录。</summary>
    public bool Upgrade { get; set; }

    /// <summary>
    /// deployBegin 专用：true 表示单文件传输，从站只校验并保存文件到目标目录，
    /// 不解压、不执行前置/后置脚本或进程操作。TargetPath 为单文件目标目录（为空时使用从站接收目录）。
    /// </summary>
    public bool SingleFile { get; set; }

    /// <summary>
    /// 文件夹传输：true 表示负载是文件夹压缩包，接收方解压到 TargetPath/FolderName 下（合并覆盖，不删除）。
    /// 用于 deployBegin（主站→从站）与 uploadBegin（从站→主站）。
    /// </summary>
    public bool DirectoryTransfer { get; set; }

    /// <summary>从站接收目录（主站下发 setTarget、从站回报 notice/targetAck；单文件传输时为目标目录）。</summary>
    public string? TargetPath { get; set; }

    /// <summary>
    /// 整批打包：true 表示负载是“多个选中项打成一个压缩包”，接收方解压到 TargetPath 根下，
    /// 各条目的文件名/文件夹名已经写在压缩包内。用于 batchBegin 与 uploadBegin。
    /// </summary>
    public bool BatchTransfer { get; set; }

    /// <summary>整批打包/批量下载的条目列表（fsPull 批量下载时，从站据此逐项打包）。</summary>
    public List<BatchItem>? BatchItems { get; set; }

    /// <summary>脚本内容（主站下发 runScript 时使用）。</summary>
    public string? ScriptContent { get; set; }

    /// <summary>脚本失败的处理决定：retry / continue / abort（主站下发 scriptDecision 时使用）。</summary>
    public string? Decision { get; set; }

    /// <summary>要启动的可执行文件路径（主站下发 runProcess 时使用）。</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>要结束的进程名称关键字（主站下发 killProcess 时使用）。</summary>
    public string? ProcessPattern { get; set; }

    /// <summary>
    /// 连接密钥：从站握手时出示，必须与主站配置的密钥一致，否则主站拒绝连接。
    /// 用于防止局域网内任意程序冒充主站接管从站（尤其是远程桌面）。
    /// </summary>
    public string? AccessKey { get; set; }

    /// <summary>
    /// 主站的远程桌面 UDP 端口（helloAck 下发）：0 表示未启用远程桌面。
    /// 从站连上主站后从握手应答里取到该端口，随后建立独立的 UDP 推流连接。
    /// </summary>
    public int RemoteDesktopPort { get; set; }

    /// <summary>
    /// 远程桌面画面参数（主站 → 从站）：
    /// Quality 存画质档位序号：0-3 为固定档，4 为自动(画质优先)，5 为自动(帧率优先)。
    /// Message 存可选的 JSON 参数（缩放比例等）。
    /// </summary>
    public int Quality { get; set; }

    /// <summary>远程桌面画面通道的丢帧率（0-1，主站统计后回传给从站）。</summary>
    public double RdLossRate { get; set; }

    /// <summary>远程桌面画面通道的实测吞吐（Mbps，主站统计后回传给从站）。</summary>
    public double RdThroughputMbps { get; set; }

    /// <summary>远程桌面会话标识（主站 ↔ 从站，用于把画面帧与输入事件关联到同一次会话）。</summary>
    public int RdSessionId { get; set; }

    /// <summary>
    /// 远程桌面会话 nonce（Base64，主站 → 从站，随 rdOpen 下发）。
    /// 双方据此派生 AES-GCM 会话密钥，用于认证加密 UDP 画面帧。
    /// </summary>
    public string? RdSessionNonce { get; set; }

    /// <summary>
    /// 是否启用 H.264 视频流（主站 → 从站，随 rdOpen 下发）。
    /// 主站具备 H.264 解码能力、从站具备编码能力时优先使用视频流；否则回退分块 JPEG。
    /// </summary>
    public bool RdVideoStream { get; set; }

    /// <summary>
    /// 剪贴板同步开关（主站 → 从站，走 clipSyncMode 消息）。
    ///
    /// 单独用字段而不是复用 Accepted：Accepted 在握手应答里表示"是否接受连接"，
    /// 混用会让协议含义变得含糊。
    /// </summary>
    public bool RdClipboardSync { get; set; }

    /// <summary>
    /// 拖放传输的条目列表（双向拖放共用）。
    /// 每个条目标明本机完整路径与名称，接收方据此决定落到哪里。
    /// </summary>
    public List<BatchItem>? DropItems { get; set; }

    /// <summary>
    /// 拖放落点在该机器桌面上的归一化坐标（0..1，相对虚拟桌面）。
    ///
    /// 主站 → 从站时，主站把自己画面上的落点位置传过来，
    /// 从站据此探测"那个位置上的窗口"当前打开的目录，把文件放进去；
    /// 探测不到则回退到默认接收目录。
    /// </summary>
    public double DropX { get; set; }

    /// <summary>拖放落点的归一化 Y 坐标（0..1，相对虚拟桌面）。</summary>
    public double DropY { get; set; }

    /// <summary>
    /// 从站名称（设备名）：只由主站可改，由从站保存。
    /// 握手时从站上报当前名称，主站下发 setName 时携带新名称。
    /// </summary>
    public string? SlaveName { get; set; }

    /// <summary>
    /// 拖放传输的应答（主站 → 从站，走 clipDropAccept）：
    /// 复用 <see cref="Accepted"/> 表示主站是否愿意接收，
    /// <see cref="Success"/> 表示传输是否成功，失败原因放在 <see cref="Message"/> 里。
    /// </summary>

    /// <summary>transferring / verifying / extracting</summary>
    public string? Stage { get; set; }

    public double Percent { get; set; }

    public bool Success { get; set; }

    public string? Message { get; set; }

    public long Timestamp { get; set; }
}

/// <summary>整批打包中的一个条目：一个文件或一个文件夹。</summary>
public sealed class BatchItem
{
    /// <summary>条目名称（压缩包内的顶层名称）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>条目在所属机器上的完整路径。</summary>
    public string Path { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }
}

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// 帧格式：[4 字节头长度][4 字节负载长度][UTF-8 JSON 头][二进制负载]。
/// 所有整数为小端序。写入通过信号量串行化，读取只在单一接收循环中进行。
/// </summary>
public sealed class FrameChannel : IAsyncDisposable
{
    private const int MaxHeaderBytes = 1024 * 1024;
    private const int MaxPayloadBytes = 64 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public FrameChannel(Stream stream)
    {
        _stream = stream;
    }

    public async Task SendAsync(Envelope message, ReadOnlyMemory<byte> payload = default, CancellationToken cancellationToken = default)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(message, ProtocolJson.Options);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Span<byte> prefix = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, header.Length);
            BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], payload.Length);

            await _stream.WriteAsync(prefix.ToArray(), cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            if (!payload.IsEmpty)
            {
                await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>读取一帧；连接正常关闭时返回 null。</summary>
    public async Task<Frame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var prefix = new byte[8];
        var read = await _stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);

        if (read == 0)
        {
            return null;
        }

        if (read < prefix.Length)
        {
            throw new IOException("连接在读取帧头时中断。");
        }

        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(4));

        if (headerLength <= 0 || headerLength > MaxHeaderBytes)
        {
            throw new InvalidDataException($"非法的消息头长度：{headerLength}");
        }

        if (payloadLength < 0 || payloadLength > MaxPayloadBytes)
        {
            throw new InvalidDataException($"非法的消息负载长度：{payloadLength}");
        }

        var header = new byte[headerLength];
        await _stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        var payload = Array.Empty<byte>();
        if (payloadLength > 0)
        {
            payload = new byte[payloadLength];
            await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        var envelope = JsonSerializer.Deserialize<Envelope>(header, ProtocolJson.Options)
                       ?? throw new InvalidDataException("消息头解析失败。");

        return new Frame(envelope, payload);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 忽略关闭异常。
        }

        _writeLock.Dispose();
    }
}

public readonly record struct Frame(Envelope Message, byte[] Payload);
