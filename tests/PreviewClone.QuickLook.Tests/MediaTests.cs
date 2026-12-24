using System.Buffers.Binary;
using System.Text;
using PreviewClone.QuickLook.Media;
using Windows.UI;
using Windows.Win32;

namespace PreviewClone.QuickLook.Tests;

/// <summary>Information about sound and video, cutting it, turning it, and the videos inside photos.</summary>
public sealed class MediaTests(MediaSamples samples) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("quicklook-trim-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Information_about_a_video_is_read()
    {
        var info = await MediaInfo.ReadAsync(samples["colors.mp4"], Ct);
        Assert.True(info is { HasVideo: true, HasAudio: true, Width: 640, Height: 360, Rotation: 0, IsHdr: false }, info.ToString());
        Assert.InRange(info.Duration.TotalSeconds, 5.9, 6.2);
    }

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.m4a")]
    [InlineData("tone.flac")]
    [InlineData("tone.wma")]
    public async Task Information_about_a_sound_file_is_read(string name)
    {
        var info = await MediaInfo.ReadAsync(samples[name], Ct);
        Assert.True(info is { HasVideo: false, HasAudio: true, Title: "A tone", Artist: "Nobody", Album: "Test sounds" }, info.ToString());
        Assert.InRange(info.Duration.TotalSeconds, 5.8, 6.3);
    }

    [Fact]
    public async Task Files_without_sound_and_video_are_refused()
    {
        var path = Path.Combine(_folder, "text.mp4");
        await File.WriteAllTextAsync(path, "This is no video.", Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaInfo.ReadAsync(path, Ct));
    }

    [Fact]
    public async Task The_waveform_shows_where_a_file_is_loud()
    {
        var calls = 0;
        var peaks = await WaveformReader.ReadAsync(samples["tone.wav"], 60, _ => calls++, Ct);
        Assert.All(peaks[2..28], p => Assert.InRange(p, 0.78f, 0.82f));
        Assert.All(peaks[32..58], p => Assert.InRange(p, 0.08f, 0.12f));
        var compressed = await WaveformReader.ReadAsync(samples["colors.mp4"], 60, null, Ct);
        Assert.True(compressed[10] > 0.5 && compressed[50] < 0.2, string.Join(' ', compressed));
    }

    /// <summary>For the checks of the App.</summary>
    [Fact(Explicit = true)]
    public Task Write_the_media_samples_for_the_checks_of_the_app() => MediaSamples.MakeAsync(Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKLOOK_SAMPLES") ?? throw new InvalidOperationException("Set QUICKLOOK_SAMPLES.")));

    // ------------------------------------------------------------ cutting

    [Theory]
    [InlineData("tone.mp3", true)]
    [InlineData("tone.m4a", true)]
    [InlineData("tone.wav", true)]
    [InlineData("tone.wma", true)]
    [InlineData("tone.flac", false)]
    public async Task Sound_is_cut_with_its_notes(string name, bool isCopied)
    {
        var target = Path.Combine(_folder, name);
        var values = new List<double>();
        var result = await MediaTrimmer.TrimAsync(samples[name], target, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), new Collect(values), Ct);
        Assert.Equal(isCopied, result.IsCopied);
        var info = await MediaInfo.ReadAsync(target, Ct);
        Assert.InRange(info.Duration.TotalSeconds, name == "tone.wma" ? 2.7 : 2.9, 3.15); // WMA has long blocks
        if (name != "tone.wav" && name != "tone.wma")
        {
            Assert.Equal(("A tone", "Nobody"), (info.Title, info.Artist));
        }

        // Second 2 to 3 is loud, 3 to 5 is quiet.
        var peaks = await WaveformReader.ReadAsync(target, 30, null, Ct);
        Assert.True(peaks[5] > 0.7 && peaks[14] < 0.2 && peaks[25] < 0.2, string.Join(' ', peaks));
        Assert.All(values, v => Assert.InRange(v, 0, 1));
    }

    [Fact]
    public async Task A_video_is_copied_when_it_begins_with_a_key_frame()
    {
        var target = Path.Combine(_folder, "cut.mp4");
        var result = await MediaTrimmer.TrimAsync(samples["colors.mp4"], target, TimeSpan.Zero, TimeSpan.FromSeconds(2.5), null, Ct);
        Assert.Equal(new TrimResult(true, TimeSpan.Zero), result);
        var info = await MediaInfo.ReadAsync(target, Ct);
        Assert.True(info is { HasVideo: true, HasAudio: true, Width: 640, Height: 360 }, info.ToString());
        Assert.InRange(info.Duration.TotalSeconds, 2.4, 2.7);
        AssertColor(MediaSamples.Colors[0], ColorAt(target, 0.5));
        AssertColor(MediaSamples.Colors[2], ColorAt(target, 2.2));
    }

    [Fact]
    public async Task A_video_is_encoded_again_when_it_begins_between_key_frames()
    {
        var target = Path.Combine(_folder, "cut.mp4");
        var values = new List<double>();
        var result = await MediaTrimmer.TrimAsync(samples["colors.mp4"], target, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4.5), new Collect(values), Ct);
        Assert.Equal(new TrimResult(false, TimeSpan.FromSeconds(1.5)), result);
        var info = await MediaInfo.ReadAsync(target, Ct);
        Assert.True(info is { HasVideo: true, HasAudio: true, Width: 640, Height: 360 }, info.ToString());
        Assert.InRange(info.Duration.TotalSeconds, 2.9, 3.2);
        AssertColor(MediaSamples.Colors[1], ColorAt(target, 0.2));
        AssertColor(MediaSamples.Colors[2], ColorAt(target, 1));
        AssertColor(MediaSamples.Colors[4], ColorAt(target, 2.8));
        Assert.NotEmpty(values);

        // The clip is as bright as the original.
        var pictures = new SortedDictionary<int, FilmstripPicture>();
        await FilmstripReader.ReadAsync(target, 6, 90, (i, p) => pictures[i] = p, Ct);
        Assert.Equal(6, pictures.Count);
        Assert.All(pictures, p => AssertSame(MediaSamples.Colors[1 + ((p.Key + 1) / 2)], At(p.Value, 0.5, 0.5)));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1.5, 3.5)]
    public async Task A_turned_video_stays_turned_when_it_is_cut(double start, double end)
    {
        var source = Path.Combine(_folder, "turned.mp4");
        File.Copy(samples["colors.mp4"], source);
        Assert.True(Mp4File.SetRotation(source, 90));
        var target = Path.Combine(_folder, "cut.mp4");
        var result = await MediaTrimmer.TrimAsync(source, target, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), null, Ct);
        Assert.Equal(start == 0, result.IsCopied);
        var info = await MediaInfo.ReadAsync(target, Ct);
        Assert.Equal((360, 640), (info.Width, info.Height));
    }

    [Fact]
    public async Task A_stopped_cut_leaves_no_file()
    {
        var target = Path.Combine(_folder, "cut.mp4");
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaTrimmer.TrimAsync(samples["colors.mp4"], target, TimeSpan.Zero, TimeSpan.FromSeconds(2), null, stop.Token));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData(@"C:\a.MOV", true, ".MOV")]
    [InlineData(@"C:\a.mkv", true, ".mp4")]
    [InlineData(@"C:\a.ogg", false, ".m4a")]
    [InlineData(@"C:\a.mp3", false, ".mp3")]
    public void Types_that_Windows_cannot_write_become_others(string path, bool hasVideo, string expected) => Assert.Equal(expected, MediaTrimmer.GetTargetExtension(path, hasVideo));

    // ------------------------------------------------------------ the pictures of the timeline

    [Fact]
    public async Task The_filmstrip_shows_the_video_from_the_beginning_to_the_end()
    {
        var pictures = new SortedDictionary<int, FilmstripPicture>();
        await FilmstripReader.ReadAsync(samples["colors.mp4"], 6, 90, (i, p) => pictures[i] = p, Ct);
        Assert.Equal([0, 1, 2, 3, 4, 5], pictures.Keys);
        Assert.All(pictures.Values, p => Assert.Equal((160, 90), (p.Width, p.Height)));
        Assert.All(pictures, p => AssertSame(MediaSamples.Colors[p.Key], At(p.Value, 0.5, 0.5)));
        using var free = new FileStream(samples["colors.mp4"], FileMode.Open, FileAccess.ReadWrite, FileShare.None); // nothing holds the file any more
    }

    [Theory]
    [InlineData(0, 0, 1, 2, 3)]
    [InlineData(90, 2, 0, 3, 1)]
    [InlineData(180, 3, 2, 1, 0)]
    [InlineData(270, 1, 3, 0, 2)]
    public async Task The_filmstrip_is_the_right_way_round(int rotation, int topLeft, int topRight, int bottomLeft, int bottomRight)
    {
        var path = Path.Combine(_folder, "corners.mp4");
        File.Copy(samples["corners.mp4"], path);
        Assert.True(rotation == 0 || Mp4File.SetRotation(path, rotation));
        var info = await MediaInfo.ReadAsync(path, Ct);
        Assert.Equal(rotation, info.Rotation);
        FilmstripPicture? picture = null;
        await FilmstripReader.ReadAsync(path, 1, 90, (_, p) => picture = p, Ct);
        Assert.Equal(info.Width > info.Height, picture!.Width > picture.Height);
        AssertColor(MediaSamples.Colors[topLeft], At(picture, 0.25, 0.25));
        AssertColor(MediaSamples.Colors[topRight], At(picture, 0.75, 0.25));
        AssertColor(MediaSamples.Colors[bottomLeft], At(picture, 0.25, 0.75));
        AssertColor(MediaSamples.Colors[bottomRight], At(picture, 0.75, 0.75));
    }

    [Fact]
    public async Task A_sound_file_has_no_filmstrip()
    {
        await FilmstripReader.ReadAsync(samples["tone.mp3"], 4, 90, (_, _) => Assert.Fail("There are no pictures."), Ct);
    }

    private static Color At(FilmstripPicture picture, double x, double y)
    {
        var i = ((((int)(picture.Height * y)) * picture.Width) + (int)(picture.Width * x)) * 4;
        return Color.FromArgb(picture.Pixels[i + 3], picture.Pixels[i + 2], picture.Pixels[i + 1], picture.Pixels[i]);
    }

    // ------------------------------------------------------------ turning and notes

    [Fact]
    public async Task A_video_is_turned_without_encoding()
    {
        var path = Path.Combine(_folder, "turned.mp4");
        File.Copy(samples["colors.mp4"], path);
        var before = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, Mp4File.GetRotation(path));
        foreach (var degrees in (int[])[90, 180, 270, 360])
        {
            Assert.True(Mp4File.SetRotation(path, degrees));
            Assert.Equal(degrees % 360, Mp4File.GetRotation(path));
            var info = await MediaInfo.ReadAsync(path, Ct);
            Assert.Equal((degrees % 180 == 0 ? 640 : 360, degrees % 360), (info.Width, info.Rotation));
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct)); // all the way round
        Assert.Null(Mp4File.GetRotation(samples["tone.m4a"]));
        Assert.Null(Mp4File.GetRotation(samples["tone.wav"]));
    }

    // ------------------------------------------------------------ videos inside photos

    [Fact]
    public async Task The_video_behind_a_photo_is_found()
    {
        var video = await File.ReadAllBytesAsync(samples["colors.mp4"], Ct);
        byte[] picture = [0xFF, 0xD8, 0xFF, 0xE1, 0, 60, .. "http://ns.adobe.com/xap/1.0/\0 Camera:MotionPhoto=\"1\""u8, .. new byte[2_000_000], 0xFF, 0xD9];
        var google = Path.Combine(_folder, "google.jpg");
        await File.WriteAllBytesAsync(google, [.. picture, .. video], Ct);
        Assert.Equal(new MotionClip(google, picture.Length, video.Length), MotionPhotoReader.Find(google));
        Assert.Equal(video, await MotionPhotoReader.Find(google)!.ReadAsync(Ct));

        byte[] plain = [0xFF, 0xD8, .. new byte[1_048_570], 0xFF, 0xD9]; // the mark of the video lies across two blocks
        var samsung = Path.Combine(_folder, "samsung.JPG");
        await File.WriteAllBytesAsync(samsung, [.. plain, .. "MotionPhoto_Data"u8, .. video, .. "SEFH"u8, .. new byte[30], .. "SEFT"u8], Ct);
        Assert.Equal(new MotionClip(samsung, plain.Length + 16, video.Length), MotionPhotoReader.Find(samsung));

        var usual = Path.Combine(_folder, "usual.jpg");
        await File.WriteAllBytesAsync(usual, plain, Ct);
        Assert.Null(MotionPhotoReader.Find(usual));
    }

    [Fact]
    public async Task The_video_in_a_heic_photo_is_found()
    {
        var video = await File.ReadAllBytesAsync(samples["colors.mp4"], Ct);
        byte[] head = [.. Box("ftyp", [.. "heic"u8, 0, 0, 0, 0, .. "mif1heic"u8]), .. Box("meta", new byte[500]), .. Box("mdat", new byte[5000])];
        var path = Path.Combine(_folder, "photo.heic");
        await File.WriteAllBytesAsync(path, [.. head, .. Box("mpvd", video)], Ct);
        Assert.Equal(new MotionClip(path, head.Length + 8, video.Length), MotionPhotoReader.Find(path));
        await File.WriteAllBytesAsync(path, head, Ct);
        Assert.Null(MotionPhotoReader.Find(path));

        static byte[] Box(string type, byte[] content)
        {
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, content.Length + 8);
            return [.. size, .. Encoding.ASCII.GetBytes(type), .. content];
        }
    }

    [Fact]
    public async Task The_film_next_to_a_live_photo_is_found()
    {
        var path = Path.Combine(_folder, "IMG_0001.HEIC");
        await File.WriteAllBytesAsync(path, new byte[100], Ct);
        Assert.Null(MotionPhotoReader.Find(path));
        File.Copy(samples["colors.mp4"], Path.Combine(_folder, "IMG_0001.MOV"));
        Assert.Equal((0, new FileInfo(samples["colors.mp4"]).Length), (MotionPhotoReader.Find(path)!.Offset, MotionPhotoReader.Find(path)!.Length));
        Assert.Null(MotionPhotoReader.Find(Path.Combine(_folder, "IMG_0001.png")));
        Assert.Null(MotionPhotoReader.Find(Path.Combine(_folder, "missing.jpg")));
    }

    /// <summary>Decodes the video up to a moment and returns the colour in the middle of the picture.</summary>
    private static unsafe Color ColorAt(string path, double seconds)
    {
        MediaFoundation.Release(MediaFoundation.Open(path)); // starts Media Foundation
        PInvoke.MFCreateAttributes(out var attributes, 1).ThrowOnFailure();
        attributes.SetUINT32(PInvoke.MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);
        PInvoke.MFCreateSourceReaderFromURL(path, attributes, out var reader).ThrowOnFailure();
        try
        {
            uint stream = 0;
            foreach (var type in MediaFoundation.GetStreams(reader))
            {
                type.GetGUID(PInvoke.MF_MT_MAJOR_TYPE, out var major);
                if (major == PInvoke.MFMediaType_Video)
                {
                    break;
                }

                stream++;
            }

            PInvoke.MFCreateMediaType(out var output).ThrowOnFailure();
            output.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
            output.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_RGB32);
            reader.SetCurrentMediaType(stream, null, output);
            Color? color = null;
            while (true)
            {
                var (sample, _, time, isEnd) = MediaFoundation.Read(reader, stream);
                if (sample is not null && (color is null || time <= TimeSpan.FromSeconds(seconds).Ticks))
                {
                    sample.ConvertToContiguousBuffer(out var buffer);
                    byte* data;
                    uint length;
                    buffer.Lock(&data, null, &length);
                    var middle = (int)(length / 2) + 1280;
                    middle -= middle % 4;
                    color = Color.FromArgb(255, data[middle + 2], data[middle + 1], data[middle]);
                    buffer.Unlock();
                    MediaFoundation.Release(buffer);
                }

                MediaFoundation.Release(sample);
                if (isEnd || time > TimeSpan.FromSeconds(seconds).Ticks)
                {
                    return color ?? default;
                }
            }
        }
        finally
        {
            MediaFoundation.Release(reader);
        }
    }

    private static void AssertSame(Color expected, Color actual)
        => Assert.True(Math.Abs(expected.R - actual.R) + Math.Abs(expected.G - actual.G) + Math.Abs(expected.B - actual.B) <= 15, $"Expected {expected}, got {actual}");

    /// <summary>The exact colour depends on the video format; which one it is, does not.</summary>
    private static void AssertColor(Color expected, Color actual)
        => Assert.True((expected.R > 100, expected.G > 100, expected.B > 100) == (actual.R > 100, actual.G > 100, actual.B > 100), $"Expected {expected}, got {actual}");

    private sealed class Collect(List<double> values) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (values)
            {
                values.Add(value);
            }
        }
    }
}
