using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FileDistribution.Core.Remote;

/// <summary>
/// 从站侧 H.264 实时编码器：驱动系统 Media Foundation H.264 编码器 MFT，
/// 把 GDI 桌面位图编码为 Annex-B NAL 字节流（含 SPS/PPS）。
/// 系统不支持 H.264 时 IsSupported 返回 false，调用方回退分块 JPEG。
/// </summary>
public sealed class RdH264Encoder : IDisposable
{
    private readonly RdMf.IMFTransform _mft;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly uint _bitrateBps;
    private readonly long _duration;
    private readonly uint _maxOutputSize;
    private readonly byte[]? _sequenceHeader;
    private readonly RdMf.IMFSample? _outputSample;
    private long _timestamp;
    private bool _disposed;

    public static bool IsSupported => RdMf.IsH264Supported();

    public int Width => _width;
    public int Height => _height;
    public int Fps => _fps;
    public uint BitrateBps => _bitrateBps;

    public RdH264Encoder(int width, int height, int fps, uint bitrateBps)
    {
        if (!RdMf.EnsureStartup())
        {
            throw new PlatformNotSupportedException("Media Foundation 不可用。");
        }

        _width = width;
        _height = height;
        _fps = fps;
        _bitrateBps = bitrateBps;
        _duration = 10_000_000L / Math.Max(1, fps);
        _mft = RdMf.FindMft(RdMf.MftCategoryVideoEncoder, RdMf.MfVideoFormatNv12, RdMf.MfVideoFormatH264)
               ?? throw new PlatformNotSupportedException("未找到系统 H.264 编码器 MFT。");

        try
        {
            ConfigureCodecApi();

            var output = RdMf.CreateType(RdMf.MfVideoFormatH264, width, height, fps, bitrateBps);
            var profile = RdMf.MfMtMpeg2Profile;
            output.SetUINT32(ref profile, 66); // Baseline
            Check(_mft.SetOutputType(0, output, 0), "SetOutputType");
            Marshal.ReleaseComObject(output);

            var input = RdMf.CreateType(RdMf.MfVideoFormatNv12, width, height, fps, 0);
            var stride = RdMf.MfMtDefaultStride;
            input.SetUINT32(ref stride, (uint)width);
            Check(_mft.SetInputType(0, input, 0), "SetInputType");
            Marshal.ReleaseComObject(input);

            // 输出缓冲按 MFT 建议值与画面尺寸取大：桌面内容复杂的首个 IDR 可能远超
            // 码率折算的平均帧大小，缓冲不足会得到 MF_E_BUFFERTOOSMALL 且持续无输出。
            uint maxOutput = (uint)((long)width * (long)height);
            if (_mft.GetOutputStreamInfo(0, out var outInfo) >= 0 && outInfo.cbSize > maxOutput)
            {
                maxOutput = (uint)Math.Min(outInfo.cbSize, int.MaxValue - 1);
            }

            _maxOutputSize = maxOutput;
            _outputSample = RdMf.CreateOutputSample(_maxOutputSize, 0, 0);

            _sequenceHeader = ReadSequenceHeader();
            Check(_mft.ProcessMessage(RdMf.MftMessageNotifyBeginStreaming, UIntPtr.Zero), "BeginStreaming");
            Prime();
        }
        catch
        {
            Marshal.ReleaseComObject(_mft);
            throw;
        }
    }

    private void ConfigureCodecApi()
    {
        if (_mft is not RdMf.ICodecAPI codec)
        {
            return;
        }

        SetCodecValue(codec, RdMf.CodecApiEncRealTime, 1);
        SetCodecValue(codec, RdMf.CodecApiEncGopSize, 1);
    }

    private static void SetCodecValue(RdMf.ICodecAPI codec, Guid key, uint value)
    {
        var api = key;
        var pv = new RdMf.PropVariant { vt = 19, uintVal = value };
        codec.SetValue(ref api, ref pv);
    }

    private byte[]? ReadSequenceHeader()
    {
        if (_mft.GetOutputCurrentType(0, out var type) < 0)
        {
            return null;
        }

        try
        {
            var key = RdMf.MfMtMpegSequenceHeader;
            if (type.GetAllocatedBlob(ref key, out var ptr, out var size) < 0 || ptr == IntPtr.Zero || size == 0)
            {
                return null;
            }

            try
            {
                var bytes = new byte[size];
                Marshal.Copy(ptr, bytes, 0, (int)size);
                return bytes;
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(type);
        }
    }

    /// <summary>MS H.264 编码器有约 16 帧的码率控制预热期，构造时先喂空帧，避免首帧延迟。</summary>
    private void Prime()
    {
        var blank = new byte[_width * _height * 3 / 2];
        Array.Fill(blank, (byte)128, 0, _width * _height);
        Array.Fill(blank, (byte)128, _width * _height, blank.Length - _width * _height);

        for (var i = 0; i < 24; i++)
        {
            if (FeedNv12(blank, false, out _))
            {
                break;
            }
        }

        _timestamp = 0;
    }

    /// <summary>编码一帧；返回 Annex-B NAL 字节流与是否为 IDR 关键帧。</summary>
    public bool Encode(Bitmap frame, bool forceKeyFrame, out byte[] bitstream, out bool isKeyFrame)
    {
        bitstream = [];
        isKeyFrame = false;
        if (_disposed || frame.Width != _width || frame.Height != _height)
        {
            return false;
        }

        try
        {
            var bgra = new byte[_width * _height * 4];
            var rect = new Rectangle(0, 0, _width, _height);
            var data = frame.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                if (data.Stride == _width * 4)
                {
                    Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                }
                else
                {
                    for (var y = 0; y < _height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bgra, y * _width * 4, _width * 4);
                    }
                }
            }
            finally
            {
                frame.UnlockBits(data);
            }

            var nv12 = ConvertRgb32ToNv12(bgra, _width, _height);
            if (!FeedNv12(nv12, forceKeyFrame, out var nal))
            {
                return false;
            }

            var hasIdr = HasIdrSlice(nal);
            isKeyFrame = forceKeyFrame || hasIdr;
            // 每个关键帧都前置 SPS/PPS：UDP 丢掉首帧后，主站解码器仍能随时从
            // 任意关键帧完成配置，不至于一直等不到画面。
            bitstream = isKeyFrame && _sequenceHeader is { Length: > 0 }
                ? Combine(_sequenceHeader, nal)
                : nal;

            return true;
        }
        catch (Exception)
        {
            // 编码失败按无输出处理，由调用方回退分块 JPEG。
            return false;
        }
    }

    private bool FeedNv12(byte[] nv12, bool forceKeyFrame, out byte[] bitstream)
    {
        bitstream = [];
        if (forceKeyFrame && _mft is RdMf.ICodecAPI codec)
        {
            SetCodecValue(codec, RdMf.CodecApiEncForceKeyFrame, 1);
        }

        var input = RdMf.CreateSample(nv12, _timestamp, _duration);
        int hr;
        try
        {
            hr = _mft.ProcessInput(0, input, 0);
        }
        finally
        {
            Marshal.ReleaseComObject(input);
        }

        if (hr < 0)
        {
            return false;
        }

        _timestamp += _duration;
        var buf = new RdMf.MftOutputDataBuffer { dwStreamID = 0, pSample = _outputSample };
        hr = _mft.ProcessOutput(0, 1, ref buf, out _);
        try
        {
            if (hr < 0 || buf.pSample is null)
            {
                return false;
            }

            bitstream = RdMf.ReadSampleBytes(buf.pSample);
            return bitstream.Length > 0;
        }
        finally
        {
            // 复用同一个输出样本：读完后清零长度，避免每帧分配最大可达数 MB 的缓冲。
            if (buf.pSample is not null)
            {
                try
                {
                    buf.pSample.ConvertToContiguousBuffer(out var buffer);
                    buffer.SetCurrentLength(0);
                    Marshal.ReleaseComObject(buffer);
                }
                catch (COMException)
                {
                    // 忽略。
                }
            }
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new COMException($"H.264 编码器 {what} 失败：0x{hr:X8}", hr);
        }
    }

    private static byte[] Combine(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    private static bool HasIdrSlice(byte[] data)
    {
        for (var i = 0; i + 5 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1
                && (data[i + 3] & 0x1F) == 5)
            {
                return true;
            }

            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1
                && (data[i + 4] & 0x1F) == 5)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把 32bppRGB(BGRA 内存布局) 转为 NV12。</summary>
    private static byte[] ConvertRgb32ToNv12(byte[] bgra, int width, int height)
    {
        var ySize = width * height;
        var nv12 = new byte[ySize + ySize / 2];
        var bt709 = width >= 1280;

        for (var y = 0; y < height; y++)
        {
            var src = y * width * 4;
            var dst = y * width;
            for (var x = 0; x < width; x++)
            {
                var b = bgra[src];
                var g = bgra[src + 1];
                var r = bgra[src + 2];
                nv12[dst] = (byte)Clamp(bt709
                    ? 16 + ((187 * r + 629 * g + 64 * b + 512) >> 10)
                    : 16 + ((257 * r + 504 * g + 98 * b + 512) >> 10));
                src += 4;
                dst++;
            }
        }

        if ((width & 1) != 0 || (height & 1) != 0)
        {
            return nv12;
        }

        var uvOffset = ySize;
        for (var y = 0; y < height; y += 2)
        {
            for (var x = 0; x < width; x += 2)
            {
                var p0 = (y * width + x) * 4;
                var p1 = p0 + 4;
                var p2 = p0 + width * 4;
                var p3 = p2 + 4;
                var r = (bgra[p0 + 2] + bgra[p1 + 2] + bgra[p2 + 2] + bgra[p3 + 2] + 2) >> 2;
                var g = (bgra[p0 + 1] + bgra[p1 + 1] + bgra[p2 + 1] + bgra[p3 + 1] + 2) >> 2;
                var b = (bgra[p0] + bgra[p1] + bgra[p2] + bgra[p3] + 2) >> 2;

                nv12[uvOffset++] = (byte)Clamp(bt709
                    ? 128 + ((-103 * r - 347 * g + 450 * b + 512) >> 10)
                    : 128 + ((-148 * r - 291 * g + 439 * b + 512) >> 10));
                nv12[uvOffset++] = (byte)Clamp(bt709
                    ? 128 + ((450 * r - 409 * g - 41 * b + 512) >> 10)
                    : 128 + ((439 * r - 368 * g - 71 * b + 512) >> 10));
            }
        }

        return nv12;
    }

    private static int Clamp(int value) => value < 0 ? 0 : value > 255 ? 255 : value;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_outputSample is not null)
        {
            Marshal.ReleaseComObject(_outputSample);
        }

        Marshal.ReleaseComObject(_mft);
    }
}
