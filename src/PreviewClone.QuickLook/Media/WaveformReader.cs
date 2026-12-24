using System.Runtime.InteropServices;
using Windows.Win32;

namespace PreviewClone.QuickLook.Media;

/// <summary>Reads how loud a sound file is over its length.</summary>
public static class WaveformReader
{
    /// <summary>Reads the loudest moment of every part of a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="parts">Into how many parts it is divided.</param>
    /// <param name="partial">Gets the parts read so far now and then, on another thread: long files take a while.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>A value from 0 to 1 for each part.</returns>
    public static Task<float[]> ReadAsync(string path, int parts, Action<float[]>? partial, CancellationToken ct) => Task.Run(() => Read(path, parts, partial, ct), ct);

    private static unsafe float[] Read(string path, int parts, Action<float[]>? partial, CancellationToken ct)
    {
        var peaks = new float[Math.Max(1, parts)];
        var reader = MediaFoundation.Open(path);
        try
        {
            var duration = Math.Max(1, MediaFoundation.GetDuration(reader).Ticks);
            uint stream = 0;
            var types = MediaFoundation.GetStreams(reader);
            for (; stream < types.Count; stream++)
            {
                types[(int)stream].GetGUID(PInvoke.MF_MT_MAJOR_TYPE, out var major);
                if (major == PInvoke.MFMediaType_Audio)
                {
                    break;
                }
            }

            if (stream == types.Count)
            {
                return peaks;
            }

            for (uint i = 0; i < types.Count; i++)
            {
                reader.SetStreamSelection(i, i == stream);
            }

            PInvoke.MFCreateMediaType(out var type).ThrowOnFailure();
            type.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Audio);
            type.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFAudioFormat_Float);
            reader.SetCurrentMediaType(stream, null, type);
            reader.GetCurrentMediaType(stream, out var actual);
            var channels = Math.Max(1, MediaFoundation.GetNumber(actual, PInvoke.MF_MT_AUDIO_NUM_CHANNELS));
            var rate = Math.Max(1, MediaFoundation.GetNumber(actual, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND));
            var ticksPerValue = (double)TimeSpan.TicksPerSecond / rate / channels;
            var shown = Environment.TickCount64;
            while (!ct.IsCancellationRequested)
            {
                var (sample, _, time, isEnd) = MediaFoundation.Read(reader, stream);
                if (sample is not null)
                {
                    sample.ConvertToContiguousBuffer(out var buffer);
                    byte* data;
                    uint length;
                    buffer.Lock(&data, null, &length);
                    try
                    {
                        var values = MemoryMarshal.Cast<byte, float>(new ReadOnlySpan<byte>(data, (int)length));
                        for (var i = 0; i < values.Length; i++)
                        {
                            var part = (int)((time + (i * ticksPerValue)) * peaks.Length / duration);
                            var value = Math.Abs(values[i]);
                            if (part >= 0 && part < peaks.Length && value > peaks[part])
                            {
                                peaks[part] = Math.Min(1, value);
                            }
                        }
                    }
                    finally
                    {
                        buffer.Unlock();
                        MediaFoundation.Release(buffer);
                        MediaFoundation.Release(sample);
                    }
                }

                if (isEnd)
                {
                    break;
                }

                if (partial is not null && Environment.TickCount64 - shown > 150)
                {
                    shown = Environment.TickCount64;
                    partial([.. peaks]);
                }
            }

            ct.ThrowIfCancellationRequested();
            return peaks;
        }
        finally
        {
            MediaFoundation.Release(reader);
        }
    }
}
