using System.Runtime.InteropServices;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.QuickLook.Media;

/// <summary>What became of a cut.</summary>
/// <param name="IsCopied">Whether sound and pictures were taken over as they are; otherwise they were encoded again.</param>
/// <param name="Start">Where the new file really begins in the old one.</param>
public sealed record TrimResult(bool IsCopied, TimeSpan Start);

/// <summary>
/// Cuts the beginning and the end off a video or sound file. When the new beginning is a key frame (in sound every moment is one),
/// everything between is copied without loss and in seconds; otherwise the file is encoded again.
/// </summary>
public static class MediaTrimmer
{
    private static readonly string[] s_mp4 = [".MP4", ".M4V", ".MOV", ".3GP", ".3G2", ".M4A", ".M4B"];

    /// <summary>Returns the type a cut file has: Windows cannot write every type it reads.</summary>
    /// <param name="path">The original.</param>
    /// <param name="hasVideo">Whether it has moving pictures.</param>
    /// <returns>The extension with its dot. When it is another one, the original cannot be replaced.</returns>
    public static string GetTargetExtension(string path, bool hasVideo)
    {
        var extension = Path.GetExtension(path);
        return extension.ToUpperInvariant() switch
        {
            ".MP4" or ".M4V" or ".MOV" or ".3GP" or ".3G2" or ".M4A" or ".M4B" or ".WMV" or ".WMA" or ".ASF" or ".MP3" or ".WAV" or ".FLAC" => extension,
            _ => hasVideo ? ".mp4" : ".m4a",
        };
    }

    /// <summary>Writes the part between two moments into a new file.</summary>
    /// <param name="source">The original; it is only read.</param>
    /// <param name="target">The new file, with the extension of <see cref="GetTargetExtension"/>.</param>
    /// <param name="start">The first moment.</param>
    /// <param name="end">The moment after the last one.</param>
    /// <param name="progress">Gets values from 0 to 1.</param>
    /// <param name="ct">Cancels it; the new file is removed.</param>
    /// <returns>How it was done.</returns>
    public static async Task<TrimResult> TrimAsync(string source, string target, TimeSpan start, TimeSpan end, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(end, start);
        try
        {
            var info = await MediaInfo.ReadAsync(source, ct).ConfigureAwait(false);
            var result = await Task.Run(() => TryCopy(source, target, info, start, end, progress, ct), ct).ConfigureAwait(false);
            if (result is null)
            {
                await EncodeAsync(source, target, info, start, end, progress, ct).ConfigureAwait(false);
                result = new TrimResult(false, start);
            }

            await Task.Run(() => CopyNotes(source, target, info, result.IsCopied), ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            File.Delete(target);
            throw;
        }
    }

    private static bool IsMp4(string path) => s_mp4.Contains(Path.GetExtension(path).ToUpperInvariant());

    private static void CopyNotes(string source, string target, MediaInfo info, bool isCopied)
    {
        if (IsMp4(target))
        {
            if (IsMp4(source))
            {
                Mp4File.CopyNotes(source, target);
            }

            // Copied pictures are as they were; the new file must say how they are turned.
            if (isCopied && info.HasVideo && Mp4File.GetRotation(target) is { } own && own != info.Rotation)
            {
                Mp4File.SetRotation(target, info.Rotation);
            }
        }
        else if (Path.GetExtension(target).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            SoundNotes.CopyMp3(source, target);
        }
        else if (Path.GetExtension(target).Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            SoundNotes.CopyFlac(source, target);
        }
    }

    /// <summary>Returns the kind of file for the writer, or <see langword="null"/> when nothing can be copied into it.</summary>
    private static (Guid Container, Guid[] Formats)? GetContainer(string target) => Path.GetExtension(target).ToUpperInvariant() switch
    {
        ".MP3" => (PInvoke.MFTranscodeContainerType_MP3, [PInvoke.MFAudioFormat_MP3]),
        ".WAV" => (PInvoke.MFTranscodeContainerType_WAVE, [PInvoke.MFAudioFormat_PCM, PInvoke.MFAudioFormat_Float]),
        ".WMV" or ".WMA" or ".ASF" => (PInvoke.MFTranscodeContainerType_ASF, [PInvoke.MFAudioFormat_WMAudioV8, PInvoke.MFAudioFormat_WMAudioV9, PInvoke.MFAudioFormat_WMAudio_Lossless, PInvoke.MFVideoFormat_WVC1, PInvoke.MFVideoFormat_WMV3]),
        ".FLAC" => null,
        _ => (PInvoke.MFTranscodeContainerType_MPEG4, [PInvoke.MFVideoFormat_H264, PInvoke.MFVideoFormat_HEVC, PInvoke.MFVideoFormat_HEVC_ES, PInvoke.MFVideoFormat_MP4V, PInvoke.MFAudioFormat_AAC, PInvoke.MFAudioFormat_MP3]),
    };

    /// <summary>Copies the part as it is.</summary>
    /// <returns><see langword="null"/> when that is not possible.</returns>
    private static TrimResult? TryCopy(string source, string target, MediaInfo info, TimeSpan start, TimeSpan end, IProgress<double>? progress, CancellationToken ct)
    {
        if (GetContainer(target) is not { } container)
        {
            return null;
        }

        IMFSourceReader? reader = null;
        IMFSinkWriter? writer = null;
        var isDone = false;
        try
        {
            reader = MediaFoundation.Open(source);
            var streams = new Dictionary<uint, (bool IsVideo, IMFMediaType Type)>();
            var types = MediaFoundation.GetStreams(reader);
            for (uint i = 0; i < types.Count; i++)
            {
                types[(int)i].GetGUID(PInvoke.MF_MT_MAJOR_TYPE, out var major);
                types[(int)i].GetGUID(PInvoke.MF_MT_SUBTYPE, out var format);
                var isVideo = major == PInvoke.MFMediaType_Video;
                if (!isVideo && major != PInvoke.MFMediaType_Audio)
                {
                    reader.SetStreamSelection(i, false); // subtitles and notes about places
                    continue;
                }

                if (!container.Formats.Contains(format))
                {
                    return null;
                }

                reader.SetStreamSelection(i, true);
                streams.Add(i, (isVideo, types[(int)i]));
            }

            // Where does a copy begin?
            MediaFoundation.Seek(reader, start);
            var origin = start;
            if (info.HasVideo)
            {
                var video = streams.First(s => s.Value.IsVideo).Key;
                var (first, _, time, _) = MediaFoundation.Read(reader, video);
                if (first is null)
                {
                    return null;
                }

                MediaFoundation.Release(first);
                origin = TimeSpan.FromTicks(time);

                // Pictures with more than the usual brightness would lose it when they are encoded again; those are cut at the key
                // frame before the chosen moment instead.
                if ((start - origin).Duration() > info.FrameTime * 0.6 && !info.IsHdr)
                {
                    return null;
                }

                MediaFoundation.Seek(reader, start);
            }

            try
            {
                PInvoke.MFCreateAttributes(out var attributes, 3).ThrowOnFailure();
                attributes.SetGUID(PInvoke.MF_TRANSCODE_CONTAINERTYPE, container.Container);
                attributes.SetUINT32(PInvoke.MF_READWRITE_DISABLE_CONVERTERS, 1);
                attributes.SetUINT32(PInvoke.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
                PInvoke.MFCreateSinkWriterFromURL(target, null, attributes, out writer).ThrowOnFailure();
                var targets = new Dictionary<uint, uint>();
                foreach (var (index, stream) in streams)
                {
                    writer.AddStream(stream.Type, out var added);
                    writer.SetInputMediaType(added, stream.Type, null);
                    targets.Add(index, added);
                }

                writer.BeginWriting();
                CopySamples(reader, writer, streams, targets, origin, end, progress, ct);
                writer.Finalize();
                isDone = true;
                return new TrimResult(true, origin);
            }
            catch (COMException)
            {
                return null; // an unusual form of a known format; encoding does not mind
            }
        }
        finally
        {
            MediaFoundation.Release(writer);
            MediaFoundation.Release(reader);
            if (!isDone)
            {
                File.Delete(target);
            }
        }
    }

    private static void CopySamples(IMFSourceReader reader, IMFSinkWriter writer, Dictionary<uint, (bool IsVideo, IMFMediaType Type)> streams, Dictionary<uint, uint> targets, TimeSpan origin, TimeSpan end, IProgress<double>? progress, CancellationToken ct)
    {
        var open = streams.Keys.ToHashSet();
        var hasBegun = new HashSet<uint>();
        var waiting = new Dictionary<uint, (IMFSample Sample, long Time)>();
        var spacing = new Dictionary<uint, long>();
        var reported = 0L;
        try
        {
            CopyAll();
            foreach (var (stream, last) in waiting)
            {
                last.Sample.SetSampleDuration(spacing.GetValueOrDefault(stream, TimeSpan.TicksPerMillisecond * 20)); // nothing follows that could tell
                writer.WriteSample(targets[stream], last.Sample);
            }
        }
        finally
        {
            foreach (var (_, last) in waiting)
            {
                MediaFoundation.Release(last.Sample);
            }
        }

        void CopyAll()
        {
            while (open.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (sample, stream, time, isEnd) = MediaFoundation.Read(reader, MediaFoundation.AnyStream);
                if (sample is not null)
                {
                    var isKept = false;
                    try
                    {
                        // Pictures are stored in the order they are decoded in: one that is shown after the end can still be needed for
                        // others before it. The time of decoding says when no more follow.
                        var decoding = time;
                        if (streams[stream].IsVideo)
                        {
                            try
                            {
                                sample.GetUINT64(PInvoke.MFSampleExtension_DecodeTimestamp, out var value);
                                decoding = (long)value;
                                sample.SetUINT64(PInvoke.MFSampleExtension_DecodeTimestamp, (ulong)(decoding - origin.Ticks));
                            }
                            catch (COMException)
                            {
                                // The order of decoding is the order they are shown in.
                            }
                        }

                        long length = 0;
                        try
                        {
                            sample.GetSampleDuration(out length);
                        }
                        catch (COMException)
                        {
                            // Some types leave it out; the next sample tells.
                        }

                        if (decoding >= end.Ticks)
                        {
                            Close(stream);
                        }
                        else if (open.Contains(stream) && (hasBegun.Contains(stream) || time + (length / 2) >= origin.Ticks))
                        {
                            hasBegun.Add(stream);
                            sample.SetSampleTime(time - origin.Ticks);
                            if (waiting.Remove(stream, out var before))
                            {
                                // Two pictures at the same moment: the writer would leave out the first one, and others need it.
                                var gap = time - before.Time;
                                if (gap < TimeSpan.TicksPerMillisecond)
                                {
                                    gap = TimeSpan.TicksPerMillisecond;
                                    before.Sample.SetSampleTime(Math.Max(0, before.Time - origin.Ticks - gap));
                                }

                                spacing[stream] = gap;
                                before.Sample.SetSampleDuration(gap);
                                writer.WriteSample(targets[stream], before.Sample);
                                MediaFoundation.Release(before.Sample);
                            }

                            if (length > 0)
                            {
                                writer.WriteSample(targets[stream], sample);
                            }
                            else
                            {
                                waiting.Add(stream, (sample, time));
                                isKept = true;
                            }
                        }
                    }
                    finally
                    {
                        if (!isKept)
                        {
                            MediaFoundation.Release(sample);
                        }
                    }

                    if (time - reported > TimeSpan.TicksPerSecond / 4 || time < reported)
                    {
                        reported = time;
                        progress?.Report(Math.Clamp((time - origin.Ticks) / (double)Math.Max(1, (end - origin).Ticks), 0, 1));
                    }
                }

                if (isEnd)
                {
                    Close(stream);
                }
            }

        }

        void Close(uint stream)
        {
            if (open.Remove(stream))
            {
                reader.SetStreamSelection(stream, false);
            }
        }
    }

    private static async Task EncodeAsync(string source, string target, MediaInfo info, TimeSpan start, TimeSpan end, IProgress<double>? progress, CancellationToken ct)
    {
        var from = await StorageFile.GetFileFromPathAsync(source).AsTask(ct).ConfigureAwait(false);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(target)!).AsTask(ct).ConfigureAwait(false);
        var to = await folder.CreateFileAsync(Path.GetFileName(target), CreationCollisionOption.ReplaceExisting).AsTask(ct).ConfigureAwait(false);
        string? reason = null;
        foreach (var profile in await GetProfilesAsync(from, target, info).ConfigureAwait(false))
        {
            foreach (var isAccelerated in info.HasVideo ? (bool[])[true, false] : [false])
            {
                ct.ThrowIfCancellationRequested();
                var transcoder = new MediaTranscoder
                {
                    TrimStartTime = start,
                    TrimStopTime = end,
                    AlwaysReencode = true,
                    HardwareAccelerationEnabled = isAccelerated,
                    VideoProcessingAlgorithm = MediaVideoProcessingAlgorithm.MrfCrf444, // the other one makes black grey on the graphics card
                };
                try
                {
                    var prepared = await transcoder.PrepareFileTranscodeAsync(from, to, profile).AsTask(ct).ConfigureAwait(false);
                    if (!prepared.CanTranscode)
                    {
                        reason = prepared.FailureReason.ToString();
                        continue;
                    }

                    await prepared.TranscodeAsync().AsTask(ct, progress is null ? null : new Progress<double>(p => progress.Report(p / 100))).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
                {
                    reason = ex.Message; // the next profile, or without the graphics card
                }
            }
        }

        throw new InvalidDataException("Windows cannot write this kind of file" + (reason is null ? "." : $" ({reason})."));
    }

    /// <summary>Returns the ways to encode, the one like the original first.</summary>
    private static async Task<List<MediaEncodingProfile>> GetProfilesAsync(StorageFile source, string target, MediaInfo info)
    {
        var profiles = new List<MediaEncodingProfile>();
        MediaEncodingProfile? own = null;
        try
        {
            own = await MediaEncodingProfile.CreateFromFileAsync(source);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unusual file; the profiles below do.
        }

        if (own is not null && !GetTargetExtension(source.Path, info.HasVideo).Equals(Path.GetExtension(source.Path), StringComparison.OrdinalIgnoreCase))
        {
            own = null; // the container of the original cannot be written
        }

        var extension = Path.GetExtension(target).ToUpperInvariant();
        if (info.HasVideo)
        {
            if (own is not null)
            {
                profiles.Add(own);
            }

            var usual = extension is ".WMV" or ".ASF" ? MediaEncodingProfile.CreateWmv(VideoEncodingQuality.HD1080p) : MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            var video = own?.Video;
            usual.Video.Width = video is { Width: > 0 } ? video.Width : (uint)(info.Rotation is 90 or 270 ? info.Height : info.Width);
            usual.Video.Height = video is { Height: > 0 } ? video.Height : (uint)(info.Rotation is 90 or 270 ? info.Width : info.Height);
            var rate = 1 / Math.Max(0.001, info.FrameTime.TotalSeconds);
            usual.Video.FrameRate.Numerator = (uint)Math.Round(rate * 1000);
            usual.Video.FrameRate.Denominator = 1000;

            // Enough for the eye at every size, and at least as much as the original.
            usual.Video.Bitrate = (uint)Math.Clamp(Math.Max(video?.Bitrate ?? 0, usual.Video.Width * usual.Video.Height * Math.Min(60, rate) * 0.14), 1_000_000, 120_000_000);
            if (!info.HasAudio)
            {
                usual.Audio = null;
            }

            profiles.Add(usual);
            return profiles;
        }

        profiles.Add(extension switch
        {
            ".MP3" => MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High),
            ".WAV" => MediaEncodingProfile.CreateWav(AudioEncodingQuality.High),
            ".FLAC" => MediaEncodingProfile.CreateFlac(AudioEncodingQuality.High),
            ".WMA" => MediaEncodingProfile.CreateWma(AudioEncodingQuality.High),
            _ => MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High),
        });
        if (own is { Audio: { } sound } && extension is ".WAV" or ".FLAC")
        {
            // Without loss means with the same number of values, too.
            var audio = profiles[0].Audio;
            (audio.SampleRate, audio.ChannelCount, audio.BitsPerSample) = (sound.SampleRate, sound.ChannelCount, sound.BitsPerSample is 16 or 24 ? sound.BitsPerSample : 16);
            audio.Bitrate = audio.SampleRate * audio.ChannelCount * audio.BitsPerSample;
        }

        return profiles;
    }
}
