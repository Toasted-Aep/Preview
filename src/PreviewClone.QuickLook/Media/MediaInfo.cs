using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Win32;

namespace PreviewClone.QuickLook.Media;

/// <summary>What Quick Look shows and needs to know about a video or a sound file.</summary>
/// <param name="HasVideo">Whether there are moving pictures.</param>
/// <param name="HasAudio">Whether there is sound.</param>
/// <param name="Duration">The length.</param>
/// <param name="Width">The width in pixels, as shown: turned pictures are measured turned.</param>
/// <param name="Height">The height in pixels, as shown.</param>
/// <param name="Rotation">How the player turns the picture, in degrees to the right.</param>
/// <param name="IsHdr">Whether the picture is brighter than usual screens (PQ or HLG).</param>
/// <param name="FrameTime">The time of one picture.</param>
public sealed record MediaInfo(bool HasVideo, bool HasAudio, TimeSpan Duration, int Width, int Height, int Rotation, bool IsHdr, TimeSpan FrameTime)
{
    /// <summary>Gets the title, or an empty text.</summary>
    public string Title { get; private init; } = string.Empty;

    /// <summary>Gets the artist, or an empty text.</summary>
    public string Artist { get; private init; } = string.Empty;

    /// <summary>Gets the album, or an empty text.</summary>
    public string Album { get; private init; } = string.Empty;

    /// <summary>Gets the album art as a picture file, or <see langword="null"/>.</summary>
    public byte[]? Cover { get; private init; }

    /// <summary>Reads a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>What is known.</returns>
    /// <exception cref="InvalidDataException">Windows cannot play it.</exception>
    public static async Task<MediaInfo> ReadAsync(string path, CancellationToken ct)
    {
        var info = await Task.Run(() => ReadStreams(path), ct).ConfigureAwait(false);
        if (info.HasVideo)
        {
            return info;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false);
            var music = await file.Properties.GetMusicPropertiesAsync().AsTask(ct).ConfigureAwait(false);
            info = info with { Title = music.Title.Trim(), Artist = (music.Artist.Length > 0 ? music.Artist : music.AlbumArtist).Trim(), Album = music.Album.Trim() };
            using var cover = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 600).AsTask(ct).ConfigureAwait(false);
            if (cover is { Type: ThumbnailType.Image, Size: > 0 and < 50_000_000 })
            {
                using var data = new MemoryStream();
                await cover.AsStreamForRead().CopyToAsync(data, ct).ConfigureAwait(false);
                info = info with { Cover = data.ToArray() };
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            // Without tags the name of the file is shown.
        }

        return info;
    }

    private static MediaInfo ReadStreams(string path)
    {
        var reader = MediaFoundation.Open(path);
        try
        {
            var info = new MediaInfo(false, false, MediaFoundation.GetDuration(reader), 0, 0, 0, false, TimeSpan.Zero);
            foreach (var type in MediaFoundation.GetStreams(reader))
            {
                type.GetGUID(PInvoke.MF_MT_MAJOR_TYPE, out var major);
                if (major == PInvoke.MFMediaType_Audio)
                {
                    info = info with { HasAudio = true };
                }
                else if (major == PInvoke.MFMediaType_Video && !info.HasVideo)
                {
                    var (width, height) = MediaFoundation.GetPair(type, PInvoke.MF_MT_FRAME_SIZE);
                    var (frames, seconds) = MediaFoundation.GetPair(type, PInvoke.MF_MT_FRAME_RATE);
                    var rotation = (int)MediaFoundation.GetNumber(type, PInvoke.MF_MT_VIDEO_ROTATION);
                    var isTurned = rotation is 90 or 270; // to the right, as in the file
                    info = info with
                    {
                        HasVideo = true,
                        Width = (int)(isTurned ? height : width),
                        Height = (int)(isTurned ? width : height),
                        Rotation = rotation,
                        IsHdr = MediaFoundation.GetNumber(type, PInvoke.MF_MT_TRANSFER_FUNCTION) is 15 or 16 or 18,
                        FrameTime = frames > 0 ? TimeSpan.FromSeconds((double)seconds / frames) : TimeSpan.FromMilliseconds(40),
                    };
                }

                MediaFoundation.Release(type);
            }

            return info.HasVideo || info.HasAudio ? info : throw new InvalidDataException("There is neither sound nor video in this file.");
        }
        finally
        {
            MediaFoundation.Release(reader);
        }
    }
}
