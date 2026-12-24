using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.QuickLook.Media;

/// <summary>A small picture of a video, the way round it is shown.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Pixels">Blue, green, red and 255 for each pixel, from the top left.</param>
public sealed record FilmstripPicture(int Width, int Height, byte[] Pixels);

/// <summary>
/// Reads small pictures at even distances from a video. Windows has a function for this (MediaComposition.GetThumbnailsAsync), but
/// it needs seconds for each picture and keeps the file open for an unknown time.
/// </summary>
public static class FilmstripReader
{
    private const uint OldVideo = 2; // MFVideoTransferMatrix_BT601
    private const int LargestPadding = 64;
    private const uint FullRange = 1; // MFNominalRange_0_255
    private static readonly TimeSpan s_quick = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan s_thorough = TimeSpan.FromSeconds(5);

    /// <summary>Reads the pictures.</summary>
    /// <param name="path">The file.</param>
    /// <param name="count">How many.</param>
    /// <param name="size">The length of the shorter side in pixels.</param>
    /// <param name="picture">Gets each picture with its index, on another thread. A picture that needs long comes twice: first an earlier one.</param>
    /// <param name="ct">Cancels it; the file is closed when the task ends.</param>
    /// <returns>A task completing after the last picture.</returns>
    public static Task ReadAsync(string path, int count, int size, Action<int, FilmstripPicture> picture, CancellationToken ct)
        => Task.Run(() => Read(path, count, size, picture, ct), ct);

    private static void Read(string path, int count, int size, Action<int, FilmstripPicture> picture, CancellationToken ct)
    {
        IMFSourceReader? reader = null;
        try
        {
            (reader, var stream, var isConverted) = Open(path);
            if (reader is null)
            {
                return;
            }

            var stored = MediaFoundation.GetStreams(reader)[(int)stream];
            var (width, height) = MediaFoundation.GetPair(stored, PInvoke.MF_MT_FRAME_SIZE);
            var rotation = isConverted ? 0 : (int)MediaFoundation.GetNumber(stored, PInvoke.MF_MT_VIDEO_ROTATION);
            var scale = Math.Min(1, (double)size / Math.Max(1, Math.Min(width, height)));
            var (smallWidth, smallHeight) = (Even(width * scale), Even(height * scale));
            var duration = MediaFoundation.GetDuration(reader);
            var early = new List<int>();
            for (var i = 0; i < count && !ct.IsCancellationRequested; i++)
            {
                if (!Show(i, s_quick))
                {
                    early.Add(i);
                }
            }

            // The strip has something everywhere; now there is time for the pictures that were not reached.
            foreach (var i in early.TakeWhile(_ => !ct.IsCancellationRequested))
            {
                Show(i, s_thorough);
            }

            bool Show(int index, TimeSpan patience)
            {
                var (sample, isReached) = ReadAt(reader, stream, duration * ((index + 0.5) / count), patience, ct);
                try
                {
                    if (sample is not null)
                    {
                        picture(index, ToPicture(reader, stream, sample, ((int)width, (int)height), (smallWidth, smallHeight), rotation));
                    }
                }
                catch (InvalidDataException)
                {
                    return true; // one picture is missing, and the others are not
                }
                finally
                {
                    MediaFoundation.Release(sample);
                }

                return isReached;
            }
        }
        catch (Exception ex) when (ex is COMException or OutOfMemoryException)
        {
            // Pictures of an 8K video can need more memory than there is; that is no reason to end the App.
            throw new InvalidDataException("Windows cannot show pictures of this video.", ex);
        }
        finally
        {
            MediaFoundation.Release(reader);
        }
    }

    /// <summary>
    /// Opens the video so that it gives the pictures as the decoder makes them. Windows can also turn, scale and convert them, but
    /// its converter now and then goes on giving an old picture with the time of the new one.
    /// </summary>
    /// <returns>No reader when the file has no video; and whether the converter is needed for a rare format after all.</returns>
    private static (IMFSourceReader? Reader, uint Stream, bool IsConverted) Open(string path)
    {
        foreach (var isConverted in (bool[])[false, true])
        {
            var reader = MediaFoundation.Open(path, scales: isConverted);
            var isUsed = false;
            try
            {
                var types = MediaFoundation.GetStreams(reader);
                var stream = types.FindIndex(t =>
                {
                    t.GetGUID(PInvoke.MF_MT_MAJOR_TYPE, out var major);
                    return major == PInvoke.MFMediaType_Video;
                });
                if (stream < 0)
                {
                    return default;
                }

                for (var i = 0; i < types.Count; i++)
                {
                    reader.SetStreamSelection((uint)i, i == stream);
                }

                if (Choose(reader, (uint)stream, PInvoke.MFVideoFormat_NV12) || Choose(reader, (uint)stream, PInvoke.MFVideoFormat_P010))
                {
                    isUsed = true;
                    return (reader, (uint)stream, isConverted);
                }
            }
            finally
            {
                if (!isUsed)
                {
                    MediaFoundation.Release(reader);
                }
            }
        }

        throw new InvalidDataException("Windows cannot show pictures of this video.");
    }

    private static unsafe bool Choose(IMFSourceReader reader, uint stream, Guid format)
    {
        PInvoke.MFCreateMediaType(out var output).ThrowOnFailure();
        output.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        output.SetGUID(PInvoke.MF_MT_SUBTYPE, format);
        try
        {
            reader.SetCurrentMediaType(stream, null, output);
            return true;
        }
        catch (COMException)
        {
            return false; // this decoder has no such pictures
        }
    }

    private static int Even(double value) => (int)Math.Max(2, Math.Round(value / 2) * 2);

    /// <summary>Goes on from the key frame before the moment until the moment, or until the patience ends.</summary>
    private static (IMFSample? Sample, bool IsReached) ReadAt(IMFSourceReader reader, uint stream, TimeSpan time, TimeSpan patience, CancellationToken ct)
    {
        MediaFoundation.Seek(reader, time);
        IMFSample? last = null;
        var isReached = false;
        var start = Stopwatch.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            var (sample, _, at, isEnd) = MediaFoundation.Read(reader, stream);
            if (sample is not null)
            {
                MediaFoundation.Release(last);
                last = sample;
            }

            isReached = isEnd || at >= time.Ticks;
            if (isReached || (last is not null && Stopwatch.GetElapsedTime(start) > patience))
            {
                break;
            }
        }

        return (last, isReached);
    }

    private static unsafe FilmstripPicture ToPicture(IMFSourceReader reader, uint stream, IMFSample sample, (int Width, int Height) shown, (int Width, int Height) small, int rotation)
    {
        // The decoder can change its type with the first picture, for example to a height that is a multiple of 16.
        reader.GetCurrentMediaType(stream, out var type);
        type.GetGUID(PInvoke.MF_MT_SUBTYPE, out var format);
        var depth = format == PInvoke.MFVideoFormat_P010 ? 2 : 1;
        var (width, height) = MediaFoundation.GetPair(type, PInvoke.MF_MT_FRAME_SIZE);
        if (width < shown.Width || height < shown.Height || width >= shown.Width + LargestPadding || height >= shown.Height + LargestPadding)
        {
            shown = ((int)width, (int)height); // recordings of a browser or a TV can change their size on the way
        }

        var stride = (int)MediaFoundation.GetNumber(type, PInvoke.MF_MT_DEFAULT_STRIDE);
        var matrix = MediaFoundation.GetNumber(type, PInvoke.MF_MT_YUV_MATRIX);
        sample.ConvertToContiguousBuffer(out var buffer);
        byte* data;
        uint length;
        buffer.Lock(&data, null, &length);
        try
        {
            var pitch = Math.Max(Math.Abs(stride), (int)width * depth);
            var pixels = new VideoPixels(
                pitch,
                (int)(length / (uint)Math.Max(1, pitch) * 2 / 3),
                depth,
                shown.Width,
                shown.Height,
                matrix == 0 ? shown.Width >= 1280 || shown.Height >= 720 : matrix != OldVideo,
                MediaFoundation.GetNumber(type, PInvoke.MF_MT_VIDEO_NOMINAL_RANGE) == FullRange);
            return pixels.ToPicture(new ReadOnlySpan<byte>(data, (int)length), small.Width, small.Height, rotation);
        }
        finally
        {
            buffer.Unlock();
            MediaFoundation.Release(buffer);
        }
    }
}
