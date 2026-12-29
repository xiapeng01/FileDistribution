using System.Security.Cryptography;
using System.Text;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 远程桌面画面通道的会话密钥派生与 AES-GCM 加解密。
///
/// 主站每次打开远程桌面会话都会生成 8 字节随机 nonce，经可靠的 rdOpen 消息下发给从站。
/// 双方用「访问密钥 + nonce + 域分隔常量」派生 256 位会话密钥，
/// 再用 (nonce, frameNo, fragmentIndex) 构造每包唯一的 12 字节 GCM IV，
/// 把 24 字节帧头作为 AAD。这样既保证机密性（桌面内容不会明文经过局域网），
/// 也保证完整性/来源认证（不知道会话密钥的机器无法伪造或篡改画面帧），
/// 且不依赖两端系统时钟同步。
/// </summary>
public static class RdSessionCrypto
{
    public const int NonceSize = 8;
    public const int TagSize = 16;

    private static readonly byte[] Domain = Encoding.UTF8.GetBytes("FileDistribution-RdFrame-v2");

    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceSize);

    public static byte[] DeriveKey(string accessKey, byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(accessKey ?? string.Empty));
        sha.AppendData(Domain);
        sha.AppendData(nonce);
        return sha.GetHashAndReset();
    }

    /// <summary>构造每包唯一的 12 字节 GCM IV。</summary>
    public static byte[] BuildIv(byte[] nonce, ushort frameNo, ushort fragmentIndex)
    {
        var iv = new byte[12];
        Buffer.BlockCopy(nonce, 0, iv, 0, Math.Min(NonceSize, 12));
        iv[8] = (byte)frameNo;
        iv[9] = (byte)(frameNo >> 8);
        iv[10] = (byte)fragmentIndex;
        iv[11] = (byte)(fragmentIndex >> 8);
        return iv;
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData,
        byte[] key, byte[] nonce, ushort frameNo, ushort fragmentIndex)
    {
        var output = new byte[plaintext.Length + TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(BuildIv(nonce, frameNo, fragmentIndex), plaintext,
            output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, TagSize), associatedData);
        return output;
    }

    public static bool TryDecrypt(ReadOnlySpan<byte> ciphertextWithTag, ReadOnlySpan<byte> associatedData,
        byte[] key, byte[] nonce, ushort frameNo, ushort fragmentIndex, out byte[] plaintext)
    {
        plaintext = [];
        if (ciphertextWithTag.Length < TagSize)
        {
            return false;
        }

        try
        {
            var body = new byte[ciphertextWithTag.Length - TagSize];
            var tag = ciphertextWithTag[^TagSize..].ToArray();
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(BuildIv(nonce, frameNo, fragmentIndex), ciphertextWithTag[..^TagSize], tag, body,
                associatedData);
            plaintext = body;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
