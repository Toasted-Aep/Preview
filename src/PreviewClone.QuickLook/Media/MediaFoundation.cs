using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.QuickLook.Media;

/// <summary>What the readers and writers of sound and video share.</summary>
internal static class MediaFoundation
{
    /// <summary>All streams, or the one that comes next.</summary>
    public const uint AnyStream = 0xFFFFFFFE;

    /// <summary>The file itself.</summary>
    public const uint MediaSource = 0xFFFFFFFF;

    private const uint FlagError = 1, FlagEnd = 2;
    private static readonly Lazy<bool> s_started = new(() =>
    {
        PInvoke.MFStartup(PInvoke.MF_VERSION, PInvoke.MFSTARTUP_LITE).ThrowOnFailure();
        return true;
    });

    /// <summary>Opens a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="scales">Whether pictures can be read in other colours and sizes than the ones that are stored.</param>
    /// <returns>The reader.</returns>
    /// <exception cref="InvalidDataException">Windows cannot read it.</exception>
    public static IMFSourceReader Open(string path, bool scales = false)
    {
        _ = s_started.Value;
        try
        {
            IMFAttributes? attributes = null;
            if (scales)
            {
                PInvoke.MFCreateAttributes(out attributes, 1).ThrowOnFailure();
                attributes.SetUINT32(PInvoke.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
            }

            PInvoke.MFCreateSourceReaderFromURL(path, attributes, out var reader).ThrowOnFailure();
            return reader;
        }
        catch (COMException ex)
        {
            throw new InvalidDataException("Windows has no codec for this file.", ex);
        }
    }

    /// <summary>Lists the streams of a file as they are stored.</summary>
    /// <param name="reader">The file.</param>
    /// <returns>Their types, by index.</returns>
    public static List<IMFMediaType> GetStreams(IMFSourceReader reader)
    {
        var types = new List<IMFMediaType>();
        for (uint i = 0; i < 64; i++)
        {
            try
            {
                reader.GetNativeMediaType(i, 0, out var type);
                types.Add(type);
            }
            catch (COMException)
            {
                break; // there are no more
            }
        }

        return types;
    }

    /// <summary>Returns the length of a file.</summary>
    /// <param name="reader">The file.</param>
    /// <returns>The length.</returns>
    public static TimeSpan GetDuration(IMFSourceReader reader)
    {
        try
        {
            reader.GetPresentationAttribute(MediaSource, PInvoke.MF_PD_DURATION, out var value);
            return TimeSpan.FromTicks((long)value.Anonymous.Anonymous.Anonymous.uhVal);
        }
        catch (COMException)
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>Goes to a moment; video goes to the key frame at or before it.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="time">The moment.</param>
    public static void Seek(IMFSourceReader reader, TimeSpan time)
    {
        var position = default(Windows.Win32.System.Com.StructuredStorage.PROPVARIANT);
        position.Anonymous.Anonymous.vt = Windows.Win32.System.Variant.VARENUM.VT_I8;
        position.Anonymous.Anonymous.Anonymous.hVal = time.Ticks;
        reader.SetCurrentPosition(Guid.Empty, position);
    }

    /// <summary>Reads the next sample.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="stream">The stream, or <see cref="AnyStream"/>.</param>
    /// <returns>The sample with its stream and time; no sample at a gap; and whether the stream ends.</returns>
    public static unsafe (IMFSample? Sample, uint Stream, long Time, bool IsEnd) Read(IMFSourceReader reader, uint stream)
    {
        uint actual = 0, flags = 0;
        long time = 0;
        IMFSample_unmanaged* pointer = null;
        reader.ReadSample(stream, 0, &actual, &flags, &time, &pointer);
        IMFSample? sample = null;
        if (pointer is not null)
        {
            sample = (IMFSample)Marshal.GetObjectForIUnknown((nint)pointer);
            Marshal.Release((nint)pointer);
        }

        return (flags & FlagError) != 0 ? throw new InvalidDataException("The file is damaged.") : (sample, actual, time, (flags & FlagEnd) != 0);
    }

    /// <summary>Reads a value of a type, or 0.</summary>
    /// <param name="attributes">The type.</param>
    /// <param name="key">The value's name.</param>
    /// <returns>The value.</returns>
    public static uint GetNumber(IMFAttributes attributes, in Guid key)
    {
        try
        {
            attributes.GetUINT32(key, out var value);
            return value;
        }
        catch (COMException)
        {
            return 0;
        }
    }

    /// <summary>Reads two values that are stored as one, or zeros.</summary>
    /// <param name="attributes">The type.</param>
    /// <param name="key">The value's name.</param>
    /// <returns>The values.</returns>
    public static (uint First, uint Second) GetPair(IMFAttributes attributes, in Guid key)
    {
        try
        {
            attributes.GetUINT64(key, out var value);
            return ((uint)(value >> 32), (uint)value);
        }
        catch (COMException)
        {
            return default;
        }
    }

    /// <summary>Lets go of a COM object at once: samples are large, and there are thousands.</summary>
    /// <param name="value">The object.</param>
    public static void Release(object? value)
    {
        if (value is not null)
        {
            Marshal.ReleaseComObject(value);
        }
    }
}
