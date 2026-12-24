using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>A started Media Foundation platform; disposing calls <c>MFShutdown</c> (MF reference-counts start-ups).</summary>
internal sealed class MediaFoundationLease : IDisposable
{
    private int _disposed;

    private MediaFoundationLease()
    {
    }

    /// <summary>Starts Media Foundation (lite: no socket support is needed for files).</summary>
    /// <returns>The lease.</returns>
    /// <exception cref="COMException">Media Foundation is not available (for example an N edition without the Media Feature Pack).</exception>
    public static MediaFoundationLease Start()
    {
        MfNative.MFStartup(MfNative.MF_VERSION, MfNative.MFSTARTUP_LITE).ThrowOnFailure();
        return new MediaFoundationLease();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ = MfNative.MFShutdown();
        }
    }
}

/// <summary>Small helpers over the CsWin32 Media Foundation structs (attributes, media types, samples, releases).</summary>
internal static unsafe class MfInterop
{
    /// <summary><c>MF_SOURCE_READER_FIRST_VIDEO_STREAM</c> as the unsigned stream index the API takes.</summary>
    public const uint FirstVideoStream = 0xFFFFFFFC;

    /// <summary>One second in Media Foundation time units (100 ns).</summary>
    public const long HnsPerSecond = 10_000_000;

    /// <summary>Releases a COM pointer and clears it.</summary>
    /// <typeparam name="T">The interface struct.</typeparam>
    /// <param name="pointer">The pointer.</param>
    public static void Release<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer is not null)
        {
            ((IUnknown*)pointer)->Release();
            pointer = null;
        }
    }

    /// <summary>Packs two 32-bit values into an <c>MF_MT_FRAME_SIZE</c> / <c>MF_MT_FRAME_RATE</c> style 64-bit attribute.</summary>
    /// <param name="high">The high part (width or numerator).</param>
    /// <param name="low">The low part (height or denominator).</param>
    /// <returns>The packed value.</returns>
    public static ulong Pack(uint high, uint low) => ((ulong)high << 32) | low;

    /// <summary>Sets a UINT32 attribute.</summary>
    public static void SetUInt32(IMFAttributes* attributes, Guid key, uint value) => attributes->SetUINT32(&key, value);

    /// <summary>Sets a UINT64 attribute.</summary>
    public static void SetUInt64(IMFAttributes* attributes, Guid key, ulong value) => attributes->SetUINT64(&key, value);

    /// <summary>Sets a GUID attribute.</summary>
    public static void SetGuid(IMFAttributes* attributes, Guid key, Guid value) => attributes->SetGUID(&key, &value);

    /// <summary>Reads a UINT32 attribute, or returns <paramref name="fallback"/> when it is missing.</summary>
    public static uint GetUInt32(IMFAttributes* attributes, Guid key, uint fallback)
    {
        uint value;
        try
        {
            attributes->GetUINT32(&key, &value);
            return value;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return fallback;
        }
    }

    /// <summary>Reads a UINT64 attribute, or returns <paramref name="fallback"/> when it is missing.</summary>
    public static ulong GetUInt64(IMFAttributes* attributes, Guid key, ulong fallback)
    {
        ulong value;
        try
        {
            attributes->GetUINT64(&key, &value);
            return value;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return fallback;
        }
    }

    /// <summary>Reads a GUID attribute, or returns <see cref="Guid.Empty"/> when it is missing.</summary>
    public static Guid GetGuid(IMFAttributes* attributes, Guid key)
    {
        Guid value;
        try
        {
            attributes->GetGUID(&key, &value);
            return value;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return Guid.Empty;
        }
    }

    /// <summary>Reads a string attribute, or returns <see langword="null"/> when it is missing.</summary>
    public static string? GetString(IMFAttributes* attributes, Guid key)
    {
        PWSTR text = default;
        uint length;
        try
        {
            attributes->GetAllocatedString(&key, &text, &length);
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return null;
        }

        try
        {
            return text.ToString();
        }
        finally
        {
            MfNative.CoTaskMemFree(text.Value);
        }
    }

    /// <summary>Creates an attribute store.</summary>
    /// <param name="initialSize">The expected number of attributes.</param>
    /// <returns>The store (release it).</returns>
    public static IMFAttributes* CreateAttributes(uint initialSize)
    {
        IMFAttributes* attributes;
        MfNative.MFCreateAttributes(&attributes, initialSize).ThrowOnFailure();
        return attributes;
    }

    /// <summary>Creates a progressive video media type with square pixels.</summary>
    /// <param name="subtype">The video subtype (NV12, H.264, HEVC, RGB32…).</param>
    /// <param name="width">The frame width (0 to omit the frame size).</param>
    /// <param name="height">The frame height.</param>
    /// <param name="frameRateNumerator">The frame-rate numerator (0 to omit).</param>
    /// <param name="frameRateDenominator">The frame-rate denominator.</param>
    /// <returns>The media type (release it).</returns>
    public static IMFMediaType* CreateVideoType(Guid subtype, int width, int height, uint frameRateNumerator, uint frameRateDenominator)
    {
        IMFMediaType* type;
        MfNative.MFCreateMediaType(&type).ThrowOnFailure();
        var attributes = (IMFAttributes*)type;
        SetGuid(attributes, MfNative.MF_MT_MAJOR_TYPE, MfNative.MFMediaType_Video);
        SetGuid(attributes, MfNative.MF_MT_SUBTYPE, subtype);
        SetUInt32(attributes, MfNative.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetUInt64(attributes, MfNative.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        if (width > 0 && height > 0)
        {
            SetUInt64(attributes, MfNative.MF_MT_FRAME_SIZE, Pack((uint)width, (uint)height));
        }

        if (frameRateNumerator > 0 && frameRateDenominator > 0)
        {
            SetUInt64(attributes, MfNative.MF_MT_FRAME_RATE, Pack(frameRateNumerator, frameRateDenominator));
        }

        return type;
    }

    /// <summary>Tags a media type as BT.709 limited-range (the colorimetry <see cref="Nv12Converter"/> produces).</summary>
    /// <param name="type">The media type.</param>
    public static void SetBt709Limited(IMFMediaType* type)
    {
        var attributes = (IMFAttributes*)type;
        SetUInt32(attributes, MfNative.MF_MT_YUV_MATRIX, (uint)MFVideoTransferMatrix.MFVideoTransferMatrix_BT709);
        SetUInt32(attributes, MfNative.MF_MT_VIDEO_NOMINAL_RANGE, (uint)MFNominalRange.MFNominalRange_16_235);
        SetUInt32(attributes, MfNative.MF_MT_VIDEO_PRIMARIES, (uint)MFVideoPrimaries.MFVideoPrimaries_BT709);
        SetUInt32(attributes, MfNative.MF_MT_TRANSFER_FUNCTION, (uint)MFVideoTransferFunction.MFVideoTransFunc_sRGB);
    }

    /// <summary>Creates a sample holding a copy of <paramref name="data"/>.</summary>
    /// <param name="data">The payload.</param>
    /// <param name="time">The presentation time (100 ns).</param>
    /// <param name="duration">The duration (100 ns).</param>
    /// <returns>The sample (release it).</returns>
    public static IMFSample* CreateSample(ReadOnlySpan<byte> data, long time, long duration)
    {
        IMFMediaBuffer* buffer = null;
        IMFSample* sample = null;
        try
        {
            MfNative.MFCreateMemoryBuffer((uint)data.Length, &buffer).ThrowOnFailure();
            byte* target;
            buffer->Lock(&target, null, null);
            try
            {
                data.CopyTo(new Span<byte>(target, data.Length));
            }
            finally
            {
                buffer->Unlock();
            }

            buffer->SetCurrentLength((uint)data.Length);
            MfNative.MFCreateSample(&sample).ThrowOnFailure();
            sample->AddBuffer(buffer);
            sample->SetSampleTime(time);
            sample->SetSampleDuration(duration);
            var result = sample;
            sample = null;
            return result;
        }
        finally
        {
            Release(ref buffer);
            Release(ref sample);
        }
    }

    /// <summary>Copies the payload of a sample (all buffers, contiguous).</summary>
    /// <param name="sample">The sample.</param>
    /// <returns>The bytes.</returns>
    public static byte[] ReadSampleBytes(IMFSample* sample)
    {
        IMFMediaBuffer* buffer = null;
        try
        {
            sample->ConvertToContiguousBuffer(&buffer);
            byte* data;
            uint length;
            buffer->Lock(&data, null, &length);
            try
            {
                return new ReadOnlySpan<byte>(data, (int)length).ToArray();
            }
            finally
            {
                buffer->Unlock();
            }
        }
        finally
        {
            Release(ref buffer);
        }
    }

    /// <summary>Converts a frame rate into a reduced rational (23.976 → 23976/1000 → 2997/125).</summary>
    /// <param name="framesPerSecond">The frame rate.</param>
    /// <returns>The numerator and denominator.</returns>
    public static (uint Numerator, uint Denominator) ToRational(double framesPerSecond)
    {
        if (!(framesPerSecond > 0) || !double.IsFinite(framesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        }

        var numerator = (ulong)Math.Round(framesPerSecond * 1000.0);
        ulong denominator = 1000;
        var a = numerator;
        var b = denominator;
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return ((uint)(numerator / a), (uint)(denominator / a));
    }

    /// <summary>Returns whether an attribute getter failed because the attribute is missing or has another type.</summary>
    private static bool IsMissing(Exception ex) => ex is COMException or ArgumentException or InvalidCastException;
}
