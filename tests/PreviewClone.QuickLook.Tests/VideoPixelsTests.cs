using PreviewClone.QuickLook.Media;

namespace PreviewClone.QuickLook.Tests;

/// <summary>From the memory of a video decoder to a small picture.</summary>
public sealed class VideoPixelsTests
{
    private const byte Grey = 128;

    /// <summary>The corners of a picture with 4 x 2 blocks of 2 x 2 pixels: each has its own brightness.</summary>
    private static byte[] Blocks(int pitch, int lines, int depth)
    {
        var data = new byte[pitch * (lines + (lines / 2))];
        Array.Fill(data, Grey);
        Array.Clear(data, 0, pitch * lines);
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                data[(y * pitch) + (x * depth) + depth - 1] = (byte)(((y / 2 * 4) + (x / 2)) * 10);
            }
        }

        return data;
    }

    private static int[] Light(FilmstripPicture picture) => [.. Enumerable.Range(0, picture.Width * picture.Height).Select(i => (int)picture.Pixels[(i * 4) + 1])];

    [Theory]
    [InlineData(1, 8, 4)]
    [InlineData(1, 32, 16)] // the decoder rounds up
    [InlineData(2, 16, 4)]
    [InlineData(2, 64, 16)]
    public void Every_kind_of_memory_gives_the_same_picture(int depth, int pitch, int lines)
    {
        var pixels = new VideoPixels(pitch, lines, depth, 8, 4, IsHighDefinition: true, IsFullRange: true);
        var picture = pixels.ToPicture(Blocks(pitch, lines, depth), 4, 2, 0);
        Assert.Equal((4, 2), (picture.Width, picture.Height));
        Assert.Equal([0, 10, 20, 30, 40, 50, 60, 70], Light(picture));
        Assert.All(Enumerable.Range(0, 8), i => Assert.Equal(255, picture.Pixels[(i * 4) + 3]));
    }

    [Theory]
    [InlineData(90, 2, 4, new[] { 40, 0, 50, 10, 60, 20, 70, 30 })]
    [InlineData(180, 4, 2, new[] { 70, 60, 50, 40, 30, 20, 10, 0 })]
    [InlineData(270, 2, 4, new[] { 30, 70, 20, 60, 10, 50, 0, 40 })]
    public void The_picture_is_turned_to_the_right(int rotation, int width, int height, int[] expected)
    {
        var picture = new VideoPixels(8, 4, 1, 8, 4, IsHighDefinition: true, IsFullRange: true).ToPicture(Blocks(8, 4, 1), 4, 2, rotation);
        Assert.Equal((width, height), (picture.Width, picture.Height));
        Assert.Equal(expected, Light(picture));
    }

    [Theory]
    [InlineData(16, 128, 128, false, false, 0, 0, 0)]
    [InlineData(235, 128, 128, true, false, 255, 255, 255)]
    [InlineData(255, 128, 128, true, true, 255, 255, 255)]
    [InlineData(81, 90, 240, false, false, 254, 0, 0)] // red in BT.601
    [InlineData(63, 102, 240, true, false, 255, 1, 0)] // red in BT.709
    [InlineData(32, 240, 118, true, false, 1, 0, 255)] // blue in BT.709
    public void The_colours_are_those_of_the_standard(byte light, byte blue, byte red, bool isHighDefinition, bool isFullRange, int r, int g, int b)
    {
        byte[] data = [light, light, light, light, blue, red];
        var picture = new VideoPixels(2, 2, 1, 2, 2, isHighDefinition, isFullRange).ToPicture(data, 2, 2, 0);
        Assert.InRange(picture.Pixels[2], r - 2, r + 2);
        Assert.InRange(picture.Pixels[1], g - 2, g + 2);
        Assert.InRange(picture.Pixels[0], b - 2, b + 2);
    }

    [Fact]
    public void A_picture_that_is_not_complete_is_refused()
    {
        var pixels = new VideoPixels(8, 4, 1, 8, 4, IsHighDefinition: true, IsFullRange: false);
        Assert.Throws<InvalidDataException>(() => pixels.ToPicture(new byte[47], 4, 2, 0));
        Assert.Throws<InvalidDataException>(() => (pixels with { Lines = 3 }).ToPicture(new byte[48], 4, 2, 0));
        Assert.Throws<InvalidDataException>(() => (pixels with { Depth = 2 }).ToPicture(new byte[48], 4, 2, 0));
    }
}
