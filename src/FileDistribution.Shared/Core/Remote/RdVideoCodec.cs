using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FileDistribution.Core.Remote;

/// <summary>
/// Windows Media Foundation H.264 硬件/软件编解码器（MFT）。
///
/// 视频流相比逐块 JPEG：帧间预测 + 运动补偿带来 30–70 倍压缩率，1080p30 高质量
/// 仅需约 5–15 Mbps，同时保持接近原画的清晰度。本类不引入任何第三方原生库，
/// 通过 MFTEnumEx 枚举系统自带 H.264 MFT（NVENC / QSV / 软件回退），
/// 并用 IMFTransform 直接输入输出内存样本，避免 SinkWriter/SourceReader 的文件层开销。
///
/// 所有 GUID 与枚举值均取自 Windows SDK 的 mfapi.h / codecapi.h。
/// </summary>
public static class RdMf
{
    internal const uint MfVersion = 0x00020070;
    internal const uint StartFull = 0x00000000; // MFSTARTUP_FULL

    internal static readonly Guid MfMediaTypeVideo = new(0x73646976, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    internal static readonly Guid MfVideoFormatH264 = new(0x34363248, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    internal static readonly Guid MfVideoFormatRgb32 = new(0x00000016, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    internal static readonly Guid MfVideoFormatNv12 = new(0x3231564e, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    internal static readonly Guid MfVideoFormatIyuv = new(0x56555949, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    internal static readonly Guid MfVideoFormatYuy2 = new(0x32595559, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

    internal static readonly Guid MfMtMajorType = new(0x48eba18e, 0xf8c9, 0x4687, 0xbf, 0x11, 0x0a, 0x74, 0xc9, 0xf9, 0x6a, 0x8f);
    internal static readonly Guid MfMtSubtype = new(0xf7e34c9a, 0x42e8, 0x4714, 0xb7, 0x4b, 0xcb, 0x29, 0xd7, 0x2c, 0x35, 0xe5);
    internal static readonly Guid MfMtFrameSize = new(0x1652c33d, 0xd6b2, 0x4012, 0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xa3, 0x7d);
    internal static readonly Guid MfMtFrameRate = new(0xc459a2e8, 0x3d2c, 0x4e44, 0xb1, 0x32, 0xfe, 0xe5, 0x15, 0x6c, 0x7b, 0xb0);
    internal static readonly Guid MfMtPixelAspectRatio = new(0xc6376a1e, 0x8d0a, 0x4027, 0xbe, 0x45, 0x6d, 0x9a, 0x0a, 0xd3, 0x9b, 0xb6);
    internal static readonly Guid MfMtInterlaceMode = new(0xe2724bb8, 0xe676, 0x4806, 0xb4, 0xb2, 0xa8, 0xd6, 0xef, 0xb4, 0x4c, 0xcd);
    internal static readonly Guid MfMtAvgBitrate = new(0x20332624, 0xfb0d, 0x4d9e, 0xbd, 0x0d, 0xcb, 0xf6, 0x78, 0x6c, 0x10, 0x2e);
    internal static readonly Guid MfMtDefaultStride = new(0x644b4e48, 0x1e02, 0x4516, 0xb0, 0xeb, 0xc0, 0x1c, 0xa9, 0xd4, 0x9a, 0xc6);
    internal static readonly Guid MfMtMpeg2Profile = new(0xad76a80b, 0x2d5c, 0x4e0b, 0xb3, 0x75, 0x64, 0xe5, 0x20, 0x13, 0x70, 0x36);
    internal static readonly Guid MfSampleExtensionCleanPoint = new(0x9cdf01d8, 0xa0f0, 0x43ba, 0xb0, 0x77, 0xea, 0xa0, 0x6c, 0xbd, 0x72, 0x8a);
    internal static readonly Guid MfMtMpegSequenceHeader = new(0x3c036de7, 0x3ad0, 0x4c9e, 0x92, 0x16, 0xee, 0x6d, 0x6a, 0xc2, 0x1c, 0xb3);
    internal static readonly Guid MfTransformAsync = new(0xf81a699a, 0x649a, 0x497d, 0x8c, 0x73, 0x29, 0xf8, 0xfe, 0xd6, 0xad, 0x7a);
    internal static readonly Guid MfTransformAsyncUnlock = new(0xe5666d6b, 0x3422, 0x4eb6, 0xa4, 0x21, 0xda, 0x7d, 0xb1, 0xf8, 0xe2, 0x07);
    internal static readonly Guid MftFriendlyName = new(0x314ffbae, 0x5b41, 0x4c95, 0x9c, 0x19, 0x4e, 0x7d, 0x58, 0x6f, 0xac, 0xe3);

    internal const int MftMessageNotifyBeginStreaming = 0x10000000;
    internal const int MftMessageCommandDrain = 0x10000002;
    internal const int MftMessageNotifyEndOfStream = 0x10000004;
    internal const int MftMessageNotifyStartOfStream = 0x10000003;

    internal static readonly Guid MftCategoryVideoEncoder = new(0xf79eac7d, 0xe545, 0x4387, 0xbd, 0xee, 0xd6, 0x47, 0xd7, 0xbd, 0xe4, 0x2a);
    internal static readonly Guid MftCategoryVideoDecoder = new(0xd6c02d4b, 0x6833, 0x45b4, 0x97, 0x1a, 0x05, 0xa4, 0xb0, 0x4b, 0xab, 0x91);
    internal const uint EnumSyncMft = 0x00000001;
    internal const uint EnumSortAndFilter = 0x00000040;

    internal static readonly Guid CodecApiLowLatencyMode = new(0x9c27891a, 0xed7a, 0x40e1, 0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee);
    internal static readonly Guid CodecApiEncLowLatency = new(0x9d3ecd55, 0x89e8, 0x490a, 0x97, 0x0a, 0x0c, 0x95, 0x48, 0xd5, 0xa5, 0x6e);
    internal static readonly Guid CodecApiEncRealTime = new(0x143a0ff6, 0xa131, 0x43da, 0xb8, 0x1e, 0x98, 0xfb, 0xb8, 0xec, 0x37, 0x8e);
    internal static readonly Guid CodecApiEncRateControlMode = new(0x1c0608e9, 0x370c, 0x4710, 0x8a, 0x58, 0xcb, 0x61, 0x81, 0xc4, 0x24, 0x23);
    internal static readonly Guid CodecApiEncMeanBitRate = new(0xf7222374, 0x2144, 0x4815, 0xb5, 0x50, 0xa3, 0x7f, 0x8e, 0x12, 0xee, 0x52);
    internal static readonly Guid CodecApiEncForceKeyFrame = new(0x398c1b98, 0x8353, 0x475a, 0x9e, 0xf2, 0x8f, 0x26, 0x5d, 0x26, 0x03, 0x45);
    internal static readonly Guid CodecApiEncGopSize = new(0x95f31b26, 0x95a4, 0x41aa, 0x93, 0x03, 0x24, 0x6a, 0x7f, 0xc6, 0xee, 0xf1);

    // 常见 MF HRESULT
    internal const int MfENeedMoreInput = unchecked((int)0xC00D6D72);
    internal const int MfEStreamChange = unchecked((int)0xC00D6D61);

    private static int _startupCount;

    internal static bool EnsureStartup()
    {
        lock (typeof(RdMf))
        {
            if (_startupCount > 0)
            {
                return true;
            }

            // COINIT_MULTITHREADED；已初始化时返回 RPC_E_CHANGED_MODE，忽略即可。
            CoInitializeEx(IntPtr.Zero, 2);
            if (MFStartup(MfVersion, StartFull) < 0)
            {
                return false;
            }

            _startupCount++;
            return true;
        }
    }

    internal static void Shutdown()
    {
        lock (typeof(RdMf))
        {
            if (_startupCount > 0 && --_startupCount == 0)
            {
                MFShutdown();
            }
        }
    }

    /// <summary>系统是否具备可用的 H.264 编码与解码 MFT。</summary>
    public static bool IsH264Supported()
    {
        var diag = DiagnoseH264();
        return diag.StartsWith("OK", StringComparison.Ordinal);
    }

    /// <summary>诊断 H.264 MFT 可用性（日志与测试用）。</summary>
    public static string DiagnoseH264()
    {
        var hr = MFStartup(MfVersion, StartFull);
        if (hr < 0)
        {
            return $"MFStartup 失败 0x{hr:X8}";
        }

        lock (typeof(RdMf))
        {
            if (_startupCount == 0) _startupCount++;
        }

        try
        {
            var enc = FindMft(MftCategoryVideoEncoder, MfVideoFormatNv12, MfVideoFormatH264);
            var dec = FindMft(MftCategoryVideoDecoder, MfVideoFormatH264, Guid.Empty);
            if (enc is not null) Marshal.ReleaseComObject(enc);
            if (dec is not null) Marshal.ReleaseComObject(dec);
            return enc is not null && dec is not null
                ? "OK（编码器与解码器均可用）"
                : $"缺少 MFT：encoder={enc is not null}, decoder={dec is not null}";
        }
        catch (Exception ex)
        {
            return $"枚举异常：{ex.Message}";
        }
    }

    internal static IMFTransform? FindMft(Guid category, Guid inputSubtype, Guid outputSubtype)
    {
        var input = new MftRegisterTypeInfo { majorType = MfMediaTypeVideo, subtype = inputSubtype };
        var inputPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MftRegisterTypeInfo>());
        var outputPtr = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(input, inputPtr, false);
            if (outputSubtype != Guid.Empty)
            {
                var output = new MftRegisterTypeInfo { majorType = MfMediaTypeVideo, subtype = outputSubtype };
                outputPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MftRegisterTypeInfo>());
                Marshal.StructureToPtr(output, outputPtr, false);
            }

            var hr = MFTEnumEx(category, EnumSyncMft | EnumSortAndFilter,
                inputPtr, outputPtr, out var activates, out var count);
            if (hr < 0 || count == 0 || activates == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    var ptr = Marshal.ReadIntPtr(activates, i * IntPtr.Size);
                    if (ptr == IntPtr.Zero)
                    {
                        continue;
                    }

                    var activate = (IMFActivate)Marshal.GetObjectForIUnknown(ptr);
                    try
                    {
                        if (activate.ActivateObject(typeof(IMFTransform).GUID, out var obj) >= 0 && obj != IntPtr.Zero)
                        {
                            var nameKey = MftFriendlyName;
                            if (activate.GetAllocatedString(ref nameKey, out var namePtr, out _) >= 0 && namePtr != IntPtr.Zero)
                            {
                                var name = Marshal.PtrToStringUni(namePtr);
                                                        Marshal.FreeCoTaskMem(namePtr);
                            }

                            return Marshal.GetObjectForIUnknown(obj) as IMFTransform;
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(activate);
                    }
                }

                return null;
            }
            finally
            {
                for (var i = 0; i < count; i++)
                {
                    var ptr = Marshal.ReadIntPtr(activates, i * IntPtr.Size);
                    if (ptr != IntPtr.Zero)
                    {
                        Marshal.Release(ptr);
                    }
                }

                Marshal.FreeCoTaskMem(activates);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPtr);
            if (outputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(outputPtr);
            }
        }
    }

    internal static IMFMediaType CreateType(Guid subtype, int width, int height, int fps, uint bitrate)
    {
        MFCreateMediaType(out var type);
        type.SetGUID(MfMtMajorType, MfMediaTypeVideo);
        type.SetGUID(MfMtSubtype, subtype);
        type.SetUINT64(MfMtFrameSize, Pack2(width, height));
        if (fps > 0)
        {
            type.SetUINT64(MfMtFrameRate, Pack2(fps, 1));
        }

        type.SetUINT64(MfMtPixelAspectRatio, Pack2(1, 1));
        type.SetUINT32(MfMtInterlaceMode, 2); // Progressive
        if (bitrate > 0)
        {
            type.SetUINT32(MfMtAvgBitrate, bitrate);
        }

        return type;
    }

    internal static ulong Pack2(int high, int low)
        => ((ulong)(uint)high << 32) | (uint)low;

    internal static IMFSample CreateOutputSample(uint maxLength, long timestamp, long duration = 0)
    {
        MFCreateMemoryBuffer(maxLength, out var buffer);
        buffer.SetCurrentLength(0);
        MFCreateSample(out var sample);
        sample.AddBuffer(buffer);
        sample.SetSampleTime(timestamp);
        if (duration > 0)
        {
            sample.SetSampleDuration(duration);
        }

        Marshal.ReleaseComObject(buffer);
        return sample;
    }

    internal static IMFSample CreateSample(byte[] data, long timestamp, long duration = 0)
    {
        MFCreateMemoryBuffer((uint)Math.Max(1, data.Length), out var buffer);
        buffer.Lock(out var ptr, out _, out _);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            buffer.Unlock();
        }

        var hrLen = buffer.SetCurrentLength((uint)data.Length);
        MFCreateSample(out var sample);
        var hrAdd = sample.AddBuffer(buffer);
        var hrTime = sample.SetSampleTime(timestamp);
        var hrDur = duration > 0 ? sample.SetSampleDuration(duration) : 0;
        sample.GetTotalLength(out var total);

        Marshal.ReleaseComObject(buffer);
        return sample;
    }

    internal static byte[] ReadSampleBytes(IMFSample sample)
    {
        sample.ConvertToContiguousBuffer(out var buffer);
        try
        {
            buffer.Lock(out var ptr, out _, out var currentLength);
            try
            {
                var data = new byte[currentLength];
                Marshal.Copy(ptr, data, 0, (int)currentLength);
                return data;
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MftRegisterTypeInfo
    {
        public Guid majorType;
        public Guid subtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MftInputStreamInfo
    {
        public long hnsMaxLatency;
        public uint dwFlags;
        public uint cbSize;
        public uint cbMaxLookahead;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MftOutputStreamInfo
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MftOutputDataBuffer
    {
        public uint dwStreamID;
        public IMFSample? pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint uintVal;
    }

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("mfplat.dll", PreserveSig = true)]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", PreserveSig = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", PreserveSig = true)]
    internal static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", PreserveSig = true)]
    internal static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", PreserveSig = true)]
    internal static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", PreserveSig = true)]
    internal static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", PreserveSig = true)]
    internal static extern int MFTEnumEx(Guid guidCategory, uint flags,
        IntPtr inputType, IntPtr outputType,
        out IntPtr activates, out uint count);

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out int pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out int pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[]? pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("7fee9e9a-4a89-47a6-899c-b6a53a70fb67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFActivate // 实际继承 IMFAttributes；按精确 vtable 顺序展开
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out int pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out int pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[]? pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int ActivateObject(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaType // 继承 IMFAttributes，按精确 vtable 顺序展开
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out int pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out int pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[]? pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out int pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(ref Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(ref Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample // 继承 IMFAttributes，按精确 vtable 顺序展开
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out int pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out int pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[]? pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint dwInputMinimum, out uint dwInputMaximum, out uint dwOutputMinimum, out uint dwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, IntPtr pdwInputIDs, uint dwOutputIDArraySize, IntPtr pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, out MftInputStreamInfo pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MftOutputStreamInfo pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes ppAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes ppAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes ppAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, IntPtr adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(int eMessage, UIntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount,
            [In, Out] ref MftOutputDataBuffer pOutputBuffers, out uint pdwStatus);
    }


    [ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICodecAPI
    {
        [PreserveSig] int IsSupported(ref Guid api, out int pbSupported);
        [PreserveSig] int IsModifiable(ref Guid api, out int pbModifiable);
        [PreserveSig] int GetParameterRange(ref Guid api, out PropVariant valueMin, out PropVariant valueMax, out PropVariant valueStep);
        [PreserveSig] int GetParameterValues(ref Guid api, IntPtr pValues, uint cValues, out uint pcValues);
        [PreserveSig] int GetDefaultValue(ref Guid api, out PropVariant pValue);
        [PreserveSig] int GetValue(ref Guid api, out PropVariant pValue);
        [PreserveSig] int SetValue(ref Guid api, ref PropVariant value);
        [PreserveSig] int RegisterForEvent(ref Guid api, UIntPtr userData);
        [PreserveSig] int UnregisterForEvent(ref Guid api, UIntPtr userData);
        [PreserveSig] int SetAllDefaults();
        [PreserveSig] int SetValueWithNotify(ref Guid api, ref PropVariant value, ref Guid changedParams, out uint pcChanged);
        [PreserveSig] int SetAllDefaultsWithNotify(ref Guid changedParams, out uint pcChanged);
    }
}

/// <summary>主站侧 H.264 解码器：把 Annex-B NAL 字节流解码为 GDI 位图。</summary>
public sealed class RdH264Decoder : IDisposable
{
    private RdMf.IMFTransform? _mft;
    private int _width;
    private int _height;
    private long _timestamp;
    private bool _configured;
    private bool _decoderProvidesSamples;
    private bool _disposed;

    public static bool IsSupported => RdMf.IsH264Supported();

    public int Width => _width;
    public int Height => _height;

    public RdH264Decoder()
    {
        if (!RdMf.EnsureStartup())
        {
            throw new PlatformNotSupportedException("Media Foundation 不可用。");
        }

        Initialize();
    }

    private void Initialize()
    {
        _mft = RdMf.FindMft(RdMf.MftCategoryVideoDecoder, RdMf.MfVideoFormatH264, Guid.Empty)
               ?? throw new PlatformNotSupportedException("未找到系统 H.264 解码器 MFT。");
        SetCodecLowLatency();
    }

    /// <summary>
    /// 整体重建解码器。从站切换画质会改变分辨率/编码参数，MFT 的旧输入输出类型
    /// 无法解码新流（表现为持续无输出、画面冻结），必须释放后重建，由下一帧
    /// 带内 SPS/PPS 重新完成配置。
    /// </summary>
    public void Reset()
    {
        if (_disposed || _mft is null)
        {
            return;
        }

        try
        {
            Marshal.ReleaseComObject(_mft);
        }
        catch (Exception)
        {
            // 已释放的 COM 对象忽略。
        }

        _mft = null;
        _configured = false;
        _decoderProvidesSamples = false;
        _timestamp = 0;
        _width = 0;
        _height = 0;
        Initialize();
    }

    private void SetCodecLowLatency()
    {
        if (_mft is not RdMf.ICodecAPI codec)
        {
            return;
        }

        try
        {
            var api = RdMf.CodecApiLowLatencyMode;
            var pv = new RdMf.PropVariant { vt = 19, uintVal = 1 };
            codec.SetValue(ref api, ref pv);
        }
        catch (COMException)
        {
            // 忽略。
        }
    }

    /// <summary>解码一帧 NAL 数据；返回 null 表示解码器还需要更多数据。</summary>
    public Bitmap? Decode(byte[] nalData)
    {
        if (_disposed || nalData.Length == 0)
        {
            return null;
        }

        // 带内 SPS/PPS：分辨率与当前配置不一致说明从站切换了画质（编码器重建），
        // 必须整体重建解码器，否则 MFT 用旧类型解码新流会永远无输出。
        byte[]? sequenceHeader = null;
        try
        {
            sequenceHeader = ExtractSequenceHeader(nalData);
            if (sequenceHeader is not null && _configured)
            {
                var (newWidth, newHeight) = ParseSpsSize(sequenceHeader);
                if (newWidth > 0 && newHeight > 0 && (newWidth != _width || newHeight != _height))
                {
                    Reset();
                }
            }

            if (!_configured)
            {
                Configure(nalData);
            }

            var sample = RdMf.CreateSample(nalData, _timestamp, 333_333);
            _timestamp += 333_333;
            int hr;
            try
            {
                hr = _mft!.ProcessInput(0, sample, 0);
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }

            if (hr < 0)
            {
                // 参考帧缺失或解码器状态异常导致拒绝输入；若该帧自带 SPS/PPS，
                // 重建解码器，让下一个关键帧重新完成配置恢复画面。
                if (sequenceHeader is not null)
                {
                    Reset();
                }

                return null;
            }

            for (var guard = 0; guard < 8; guard++)
            {
                var outSample = RdMf.CreateOutputSample((uint)Math.Max(1, _width * _height * 3 / 2),
                    _timestamp, 333_333);
                var output = new RdMf.MftOutputDataBuffer
                {
                    dwStreamID = 0,
                    pSample = _decoderProvidesSamples ? null : outSample
                };
                try
                {
                    hr = _mft!.ProcessOutput(0, 1, ref output, out _);
                    if (hr == RdMf.MfEStreamChange)
                    {
                        RefreshOutputType();
                        continue;
                    }

                    if (hr == RdMf.MfENeedMoreInput)
                    {
                        break;
                    }

                    if (hr < 0)
                    {
                        if (sequenceHeader is not null)
                        {
                            Reset();
                        }

                        return null;
                    }

                    if (output.pSample is null)
                    {
                        continue;
                    }

                    var bytes = RdMf.ReadSampleBytes(output.pSample);
                    var bitmap = ConvertNv12(bytes, _width, _height);
                    if (bitmap is not null)
                    {
                        return bitmap;
                    }
                }
                finally
                {
                    if (output.pSample is not null && !ReferenceEquals(output.pSample, outSample))
                    {
                        Marshal.ReleaseComObject(output.pSample);
                    }

                    Marshal.ReleaseComObject(outSample);
                }
            }

            return null;
        }
        catch (Exception)
        {
            // 解码失败按无画面处理；若该帧自带 SPS/PPS 则重建解码器，
            // 让下一个关键帧重新配置，避免解码器进入无法恢复的坏状态。
            if (sequenceHeader is not null)
            {
                Reset();
            }

            return null;
        }
    }

    /// <summary>从首帧提取 SPS/PPS，设置 H.264 输入类型（含序列头）。</summary>
    private void Configure(byte[] nalData)
    {
        var header = ExtractSequenceHeader(nalData);
        var (width, height) = ParseSpsSize(header);
        if (header is null || width <= 0 || height <= 0)
        {
            // 这一帧不带 SPS/PPS（首帧在 UDP 中丢失）：保持未配置状态，
            // 等下一个带 SPS/PPS 的关键帧再完成配置。
            return;
        }

        _width = width;
        _height = height;
        var input = RdMf.CreateType(RdMf.MfVideoFormatH264, width, height, 15, 0);
        try
        {
            // SPS/PPS 随首帧带内传输，输入类型不重复设置序列头。

            int hr = _mft!.SetInputType(0, input, 0);
            if (hr < 0) throw new COMException($"H.264 解码器 SetInputType 失败：0x{hr:X8}", hr);

            var output = RdMf.CreateType(RdMf.MfVideoFormatNv12, width, height, 15, 0);
            try
            {
                hr = _mft.SetOutputType(0, output, 0);
                if (hr < 0) throw new COMException($"H.264 解码器 SetOutputType 失败：0x{hr:X8}", hr);
            }
            finally
            {
                Marshal.ReleaseComObject(output);
            }

            if (_mft!.GetOutputStreamInfo(0, out var info) >= 0)
            {
                _decoderProvidesSamples = (info.dwFlags & 0x10) != 0; // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
            }
            _mft.ProcessMessage(RdMf.MftMessageNotifyBeginStreaming, UIntPtr.Zero);
            _mft.ProcessMessage(RdMf.MftMessageNotifyStartOfStream, UIntPtr.Zero);
            _configured = true;
        }
        finally
        {
            Marshal.ReleaseComObject(input);
        }
    }

    /// <summary>解析 H.264 SPS 中的宽高（支持 Baseline/Main/High 常见配置）。</summary>
    private static (int Width, int Height) ParseSpsSize(byte[]? header)
    {
        if (header is null) return (0, 0);
        var pos = -1;
        for (var i = 0; i + 4 < header.Length; i++)
        {
            if (header[i] == 0 && header[i + 1] == 0 && header[i + 2] == 0 && header[i + 3] == 1
                && i + 5 < header.Length && (header[i + 4] & 0x1F) == 7)
            {
                pos = i + 4;
                break;
            }
            if (header[i] == 0 && header[i + 1] == 0 && header[i + 2] == 1 && (header[i + 3] & 0x1F) == 7)
            {
                pos = i + 3;
                break;
            }
        }

        if (pos < 0 || pos + 4 >= header.Length) return (0, 0);

        // 去掉 H.264 防竞争字节 00 00 03 后再解析位流
        var end = pos + 4;
        while (end + 2 < header.Length &&
               !(header[end] == 0 && header[end + 1] == 0 &&
                 (header[end + 2] == 1 || (end + 3 < header.Length && header[end + 3] == 1))))
        {
            end++;
        }

        var nal = new List<byte>();
        for (var i = pos + 1; i < end; i++)
        {
            if (i + 2 < end && header[i] == 0 && header[i + 1] == 0 && header[i + 2] == 3)
            {
                nal.Add(header[i]);
                nal.Add(header[i + 1]);
                i += 2;
                continue;
            }
            nal.Add(header[i]);
        }

        var sps = nal.ToArray();
        header = sps;
        var bitPos = 0; // nal 已去掉 NAL 头
        int ReadBits(int n)
        {
            var value = 0;
            for (var i = 0; i < n; i++)
            {
                if (bitPos >= header.Length * 8) return -1;
                value = (value << 1) | ((header[bitPos >> 3] >> (7 - (bitPos & 7))) & 1);
                bitPos++;
            }
            return value;
        }

        int ReadUe()
        {
            var zeros = 0;
            while (ReadBits(1) == 0)
            {
                zeros++;
                if (zeros > 31) return -1;
            }
            return zeros == 0 ? 0 : (1 << zeros) - 1 + ReadBits(zeros);
        }

        if (ReadBits(8) < 0) return (0, 0);            // profile_idc
        if (ReadBits(8) < 0) return (0, 0);            // constraint flags
        if (ReadBits(8) < 0) return (0, 0);            // level_idc
        if (ReadUe() < 0) return (0, 0);               // seq_parameter_set_id
        var profile = sps[0];
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            if (ReadUe() < 0) return (0, 0);           // chroma_format_idc
            if (ReadUe() < 0) return (0, 0);           // bit_depth_luma_minus8
            if (ReadUe() < 0) return (0, 0);           // bit_depth_chroma_minus8
        }

        if (ReadUe() < 0) return (0, 0);               // log2_max_frame_num_minus4
        var pocType = ReadUe();
        if (pocType < 0) return (0, 0);
        if (pocType == 0 && ReadUe() < 0) return (0, 0);
        if (pocType == 1)
        {
            if (ReadBits(1) < 0) return (0, 0);
            if (ReadUe() < 0 || ReadUe() < 0 || ReadUe() < 0) return (0, 0);
        }

        if (ReadUe() < 0) return (0, 0);               // max_num_ref_frames
        if (ReadBits(1) < 0) return (0, 0);            // gaps_in_frame_num_value_allowed_flag
        var mbWidth = ReadUe();
        var mbHeightUnits = ReadUe();
        var frameMbsOnly = ReadBits(1);
        if (mbWidth < 0 || mbHeightUnits < 0 || frameMbsOnly < 0) return (0, 0);
        var heightMb = frameMbsOnly == 1 ? mbHeightUnits : mbHeightUnits * 2;
        return ((mbWidth + 1) * 16, (heightMb + 1) * 16);
    }

    private static byte[]? ExtractSequenceHeader(byte[] nalData)
    {
        using var ms = new MemoryStream();
        var pos = 0;
        while (pos < nalData.Length)
        {
            int start = -1, startLen = 0;
            for (var i = pos; i + 2 < nalData.Length; i++)
            {
                if (nalData[i] == 0 && nalData[i + 1] == 0)
                {
                    if (nalData[i + 2] == 1) { start = i; startLen = 3; break; }
                    if (i + 3 < nalData.Length && nalData[i + 3] == 1) { start = i; startLen = 4; break; }
                }
            }

            if (start < 0) break;
            var nalStart = start + startLen;
            var next = nalStart;
            while (next + 2 < nalData.Length)
            {
                if (nalData[next] == 0 && nalData[next + 1] == 0 &&
                    (nalData[next + 2] == 1 || (next + 3 < nalData.Length && nalData[next + 3] == 1)))
                {
                    break;
                }
                next++;
            }

            if (nalStart < nalData.Length)
            {
                var type = nalData[nalStart] & 0x1F;
                if (type == 7 || type == 8)
                {
                    ms.Write([0, 0, 0, 1], 0, 4);
                    ms.Write(nalData, nalStart, next - nalStart);
                }
            }

            pos = next;
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private void RefreshOutputType()
    {
        if (_mft is null || _mft.GetOutputCurrentType(0, out var type) < 0)
        {
            return;
        }

        try
        {
            var key = RdMf.MfMtFrameSize;
            if (type.GetUINT64(ref key, out var size) >= 0)
            {
                _width = (int)(size >> 32);
                _height = (int)(size & 0xFFFFFFFF);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(type);
        }
    }

    /// <summary>把解码器输出的 NV12（Y 全分辨率 + UV 半分辨率）转换为 32bppRGB 位图。</summary>
    private static Bitmap? ConvertNv12(byte[] nv12, int width, int height)
    {
        if (width <= 0 || height <= 0 || nv12.Length < (long)width * height * 3 / 2)
        {
            return null;
        }

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        var output = new byte[Math.Abs(data.Stride) * height];
        var ySize = width * height;
        var uvStride = width;
        var bt709 = width >= 1280;

        try
        {
            for (var y = 0; y < height; y++)
            {
                var yRow = y * width;
                var uvRow = ySize + (y / 2) * uvStride;
                var dst = y * data.Stride;
                for (var x = 0; x < width; x++)
                {
                    var luma = nv12[yRow + x] - 16;
                    if (luma < 0) luma = 0;
                    var u = nv12[uvRow + (x & ~1)] - 128;
                    var v = nv12[uvRow + (x & ~1) + 1] - 128;

                    int r, g, b;
                    if (bt709)
                    {
                        r = (298 * luma + 459 * v + 128) >> 8;
                        g = (298 * luma - 54 * u - 221 * v + 128) >> 8;
                        b = (298 * luma + 542 * u + 128) >> 8;
                    }
                    else
                    {
                        r = (298 * luma + 409 * v + 128) >> 8;
                        g = (298 * luma - 100 * u - 208 * v + 128) >> 8;
                        b = (298 * luma + 516 * u + 128) >> 8;
                    }

                    var p = dst + x * 4;
                    output[p] = (byte)Clamp(b);
                    output[p + 1] = (byte)Clamp(g);
                    output[p + 2] = (byte)Clamp(r);
                    output[p + 3] = 255;
                }
            }

            Marshal.Copy(output, 0, data.Scan0, output.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap;
    }

    private static int Clamp(int value) => value < 0 ? 0 : value > 255 ? 255 : value;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_mft is not null)
        {
            Marshal.ReleaseComObject(_mft);
            _mft = null;
        }

        RdMf.Shutdown();
    }
}
