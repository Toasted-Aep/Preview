using System.Buffers.Binary;
using PreviewClone.QuickLook.Tests;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.UI;

[assembly: AssemblyFixture(typeof(MediaSamples))]

namespace PreviewClone.QuickLook.Tests;

/// <summary>Sound and video files that Windows makes once for all tests: a tone that is loud and then quiet, and six colours of one second each.</summary>
public sealed class MediaSamples : IAsyncLifetime
{
    /// <summary>The colours of the video, one for each second.</summary>
    public static readonly Color[] Colors = [Color.FromArgb(255, 220, 0, 0), Color.FromArgb(255, 0, 200, 0), Color.FromArgb(255, 0, 0, 220), Color.FromArgb(255, 220, 220, 0), Color.FromArgb(255, 0, 200, 200), Color.FromArgb(255, 220, 0, 220)];

    public string Folder { get; } = Directory.CreateTempSubdirectory("quicklook-media-").FullName;

    public string this[string name] => Path.Combine(Folder, name);

    public async ValueTask InitializeAsync()
    {
        await MakeAsync(Folder);
    }

    /// <summary>Writes the files into a folder.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>A task completing when they are there.</returns>
    public static async Task MakeAsync(string folder)
    {
        var wave = Path.Combine(folder, "tone.wav");
        File.WriteAllBytes(wave, MakeWave());
        var target = await StorageFolder.GetFolderFromPathAsync(folder);
        var source = await StorageFile.GetFileFromPathAsync(wave);
        foreach (var (name, profile) in new (string, MediaEncodingProfile)[]
        {
            ("tone.mp3", MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High)),
            ("tone.m4a", MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High)),
            ("tone.flac", MediaEncodingProfile.CreateFlac(AudioEncodingQuality.High)),
            ("tone.wma", MediaEncodingProfile.CreateWma(AudioEncodingQuality.High)),
        })
        {
            var file = await target.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            var prepared = await new MediaTranscoder().PrepareFileTranscodeAsync(source, file, profile);
            Assert.True(prepared.CanTranscode, name + ": " + prepared.FailureReason);
            await prepared.TranscodeAsync();
            var music = await file.Properties.GetMusicPropertiesAsync();
            (music.Title, music.Artist, music.Album) = ("A tone", "Nobody", "Test sounds");
            await music.SavePropertiesAsync();
        }

        var composition = new MediaComposition();
        foreach (var color in Colors)
        {
            composition.Clips.Add(MediaClip.CreateFromColor(color, TimeSpan.FromSeconds(1)));
        }

        composition.BackgroundAudioTracks.Add(await BackgroundAudioTrack.CreateFromFileAsync(source));
        var video = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Vga);
        (video.Video.Width, video.Video.Height) = (640, 360);
        var reason = await composition.RenderToFileAsync(await target.CreateFileAsync("colors.mp4", CreationCollisionOption.ReplaceExisting), MediaTrimmingPreference.Precise, video);
        Assert.Equal(TranscodeFailureReason.None, reason);

        // A picture with four colours shows which way round a video is.
        var picture = Path.Combine(folder, "corners.bmp");
        File.WriteAllBytes(picture, MakeCorners());
        var corners = new MediaComposition();
        corners.Clips.Add(await MediaClip.CreateFromImageFileAsync(await StorageFile.GetFileFromPathAsync(picture), TimeSpan.FromSeconds(2)));
        reason = await corners.RenderToFileAsync(await target.CreateFileAsync("corners.mp4", CreationCollisionOption.ReplaceExisting), MediaTrimmingPreference.Precise, video);
        Assert.Equal(TranscodeFailureReason.None, reason);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(Folder, recursive: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>640 x 360, 24 bits: red at the top left, green at the top right, blue at the bottom left, yellow at the bottom right.</summary>
    private static byte[] MakeCorners()
    {
        const int Width = 640, Height = 360;
        var data = new byte[54 + (Width * Height * 3)];
        "BM"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), Width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), Height);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(28), 24);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var color = Colors[((y < Height / 2 ? 0 : 2) + (x < Width / 2 ? 0 : 1))];
                (data[54 + (((((Height - 1 - y) * Width) + x) * 3))], data[55 + ((((Height - 1 - y) * Width) + x) * 3)], data[56 + ((((Height - 1 - y) * Width) + x) * 3)]) = (color.B, color.G, color.R);
            }
        }

        return data;
    }

    /// <summary>6 seconds, 48 kHz, stereo, 16 bits: 3 seconds at 80 %, 3 seconds at 10 %.</summary>
    private static byte[] MakeWave()
    {
        const int Rate = 48_000, Seconds = 6, Bytes = Rate * Seconds * 4;
        var data = new byte[44 + Bytes];
        "RIFF"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 36 + Bytes);
        "WAVEfmt "u8.CopyTo(data.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(22), 2);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), Rate * 4);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(32), 4);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(34), 16);
        "data"u8.CopyTo(data.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(40), Bytes);
        for (var i = 0; i < Rate * Seconds; i++)
        {
            var value = (short)(Math.Sin(i * 440 * 2 * Math.PI / Rate) * short.MaxValue * (i < Rate * Seconds / 2 ? 0.8 : 0.1));
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(44 + (i * 4)), value);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(46 + (i * 4)), value);
        }

        return data;
    }
}
