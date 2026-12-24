using System.Buffers.Binary;
using PreviewClone.QuickLook.Media;

namespace PreviewClone.QuickLook.Tests;

public sealed class FileReplacementTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ql-replace").FullName;

    [Fact]
    public void The_new_file_takes_the_place_and_the_old_one_is_gone()
    {
        var (temporary, target) = (Write("new.tmp", "new"), Write("clip.mp4", "old"));
        var created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetCreationTimeUtc(target, created);
        FileReplacement.Commit(temporary, target);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(_folder));
        Assert.Equal(created, File.GetCreationTimeUtc(target));
    }

    [Fact]
    public void It_also_works_when_nothing_is_there_yet()
    {
        var target = Path.Combine(_folder, "clip.mp4");
        FileReplacement.Commit(Write("new.tmp", "new"), target);
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void A_file_that_another_program_holds_stays_as_it_is()
    {
        var (temporary, target) = (Write("new.tmp", "new"), Write("clip.mp4", "old"));
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<Exception>(() => FileReplacement.Commit(temporary, target));
        }

        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(temporary));
    }

    [Fact]
    public void The_last_copy_is_never_deleted()
    {
        var (temporary, original) = (Write("new.tmp", "new"), Write("clip.mp4", "old"));
        Assert.True(FileReplacement.CleanUp(temporary, original));
        Assert.False(File.Exists(temporary));
        Assert.True(FileReplacement.CleanUp(temporary, original));

        Write("new.tmp", "new");
        File.Delete(original);
        Assert.False(FileReplacement.CleanUp(temporary, original));
        Assert.Equal("new", File.ReadAllText(temporary));
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }
}

public sealed class Mp4MatrixTests(MediaSamples samples) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ql-matrix").FullName;

    [Theory]
    [InlineData(-1, 0, 0, 1)] // mirrored, as front cameras do
    [InlineData(1, 0, 0, -1)]
    [InlineData(0, 1, 1, 0)]
    [InlineData(2, 0, 0, 2)]
    public void A_mirrored_or_scaled_video_is_not_turned(int a, int b, int c, int d)
    {
        var path = Path.Combine(_folder, "mirrored.mp4");
        var bytes = File.ReadAllBytes(samples["colors.mp4"]);
        var plain = Matrix(1, 0, 0, 1);
        var at = IndexOfVideo(bytes, plain);
        Matrix(a, b, c, d).CopyTo(bytes, at);
        File.WriteAllBytes(path, bytes);
        Assert.Null(Mp4File.GetRotation(path));
        Assert.False(Mp4File.SetRotation(path, 90));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private static byte[] Matrix(int a, int b, int c, int d)
    {
        var data = new byte[36];
        foreach (var (index, value) in new[] { (0, a << 16), (1, b << 16), (3, c << 16), (4, d << 16), (8, 1 << 30) })
        {
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(index * 4), value);
        }

        return data;
    }

    /// <summary>The file has a matrix for the movie and one for each track; the one of the video is followed by its size.</summary>
    private static int IndexOfVideo(byte[] bytes, byte[] matrix)
    {
        for (var i = 0; (i = i + bytes.AsSpan(i).IndexOf(matrix)) >= 0; i++)
        {
            if (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(i + 36)) == 640 << 16)
            {
                return i;
            }
        }

        throw new InvalidDataException();
    }
}
