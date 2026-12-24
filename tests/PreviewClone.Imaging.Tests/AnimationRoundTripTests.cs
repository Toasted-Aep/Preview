using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Pixels;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

/// <summary>Animated GIF and WebP files keep their pictures, transparency, delays and repeat count through decode and encode.</summary>
public sealed class AnimationRoundTripTests
{
    private static readonly byte[] Red = [255, 0, 0, 255];
    private static readonly byte[] Clear = [0, 0, 0, 0];

    [Fact]
    public async Task Gif_MovingSquareOverTransparency_LooksTheSameAfterASave()
    {
        ImageFrameBuffer[] frames = [Square(24, 8, 0), Square(24, 8, 8), Square(24, 8, 16)];

        var gif = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames);

        Assert.Equal(["R..", ".R.", "..R"], ReferencePattern(gif));
        Assert.Equal(["R..", ".R.", "..R"], Pattern((await Fixtures.DecodeAsync(gif)).Frames));

        // The save path: decode, edit nothing, encode, decode again.
        var decoded = await Fixtures.DecodeAsync(gif);
        var again = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), [.. decoded.Frames]);
        Assert.Equal(["R..", ".R.", "..R"], ReferencePattern(again));
        Assert.Equal(["R..", ".R.", "..R"], Pattern((await Fixtures.DecodeAsync(again)).Frames));
    }

    [Fact]
    public async Task Gif_RotatedTransparentAnimation_KeepsEveryFrame()
    {
        var transforms = new ImageTransformService();
        var gif = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), Square(24, 8, 0), Square(24, 8, 8), Square(24, 8, 16));
        var rotated = (await Fixtures.DecodeAsync(gif)).Frames.Select(f => transforms.Rotate90(f, 1)).ToArray();

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), rotated));

        Assert.Equal((8, 24, 3), (saved.Width, saved.Height, saved.Frames.Count));
        for (var frame = 0; frame < 3; frame++)
        {
            for (var cell = 0; cell < 3; cell++)
            {
                Assert.Equal(cell == frame ? (255, 0, 0, 255) : (0, 0, 0, 0), saved.Pixel(frame, 4, (cell * 8) + 4));
            }
        }
    }

    [Fact]
    public async Task Gif_ErasedPixelsInAnOpaqueAnimation_AreTransparentOnlyInTheirFrame()
    {
        // Three opaque frames; a hole is erased from the middle one.
        ImageFrameBuffer[] frames = [Solid(16, 8, 10, 20, 30), Solid(16, 8, 10, 20, 30), Solid(16, 8, 10, 20, 30)];
        for (var y = 2; y < 6; y++)
        {
            for (var x = 4; x < 12; x++)
            {
                frames[1].GetPixel(x, y).Clear();
            }
        }

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames));

        Assert.Equal((30, 20, 10, 255), saved.Pixel(0, 8, 4));
        Assert.Equal((0, 0, 0, 0), saved.Pixel(1, 8, 4));
        Assert.Equal((30, 20, 10, 255), saved.Pixel(1, 0, 0));
        Assert.Equal((30, 20, 10, 255), saved.Pixel(2, 8, 4));
    }

    [Fact]
    public async Task Gif_PartialFramesWithMixedDisposal_LooksTheSameFrameByFrame()
    {
        var original = MixedDisposalGif();
        var expected = GifReference.Decode(original);
        Assert.Equal([1, 2, 3, 0, 2, 1], expected.Frames.Select(f => f.Disposal));

        var decoded = await Fixtures.DecodeAsync(original);
        Assert.Equal(expected.Frames.Count, decoded.Frames.Count);
        for (var i = 0; i < expected.Frames.Count; i++)
        {
            Assert.Equal(expected.Frames[i].Rgba, ToRgba(decoded.Frames[i]));
        }

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), [.. decoded.Frames]));
        Assert.Equal((expected.Width, expected.Height), (saved.Width, saved.Height));
        Assert.Equal(expected.Frames.Select(f => f.Delay), saved.Frames.Select(f => f.Delay));
        for (var i = 0; i < expected.Frames.Count; i++)
        {
            Assert.Equal(expected.Frames[i].Rgba, saved.Frames[i].Rgba);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(99)]
    public async Task Gif_RandomAnimations_LookTheSameFrameByFrame(int seed)
    {
        var random = new Random(seed);
        var frames = Enumerable.Range(0, 12).Select(_ => RandomFrame(random, 23, 17)).ToArray();

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames));

        Assert.Equal(frames.Length, saved.Frames.Count);
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.Equal(ToRgba(frames[i]), saved.Frames[i].Rgba);
        }
    }

    [Fact]
    public async Task Gif_OpaqueAnimation_IsNeverClearedAndDoesNotGrow()
    {
        // A still background with a small moving block: the usual screen recording.
        var frames = Enumerable.Range(0, 8).Select(i =>
        {
            var frame = Noise(96, 64, 16, seed: 5);
            for (var y = 20; y < 28; y++)
            {
                for (var x = i * 8; x < (i * 8) + 8; x++)
                {
                    ((ReadOnlySpan<byte>)[0, 0, 255, 255]).CopyTo(frame.GetPixel(x, y));
                }
            }

            return frame;
        }).ToArray();

        var gif = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames);
        var saved = GifReference.Decode(gif);
        var single = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames[0]);

        Assert.All(saved.Frames, f => Assert.True(f.Disposal is 0 or 1, $"Disposal {f.Disposal} clears the picture between two opaque frames."));
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.Equal(ToRgba(frames[i]), saved.Frames[i].Rgba);
        }

        Assert.True(gif.Length < single.Length * 3, $"8 nearly equal frames take {gif.Length} bytes, one frame takes {single.Length}.");
    }

    [Fact]
    public async Task Gif_With256ColoursAndTransparency_KeepsTheColoursOfOpaqueFrames()
    {
        // 256 distinct colours leave no palette entry for transparency: the second frame differs in one pixel only.
        var first = Palette256();
        var second = first.Clone();
        second.GetPixel(0, 0)[0] ^= 0xFF;

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), first, second));

        Assert.Equal(ToRgba(first), saved.Frames[0].Rgba);
        Assert.Equal(ToRgba(second), saved.Frames[1].Rgba);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, null)]
    [InlineData(2, 1)]
    [InlineData(5, 4)]
    public async Task Gif_RepeatCount_SurvivesDecodeAndEncode(int plays, int? netscape)
    {
        using var images = new MagickImageCollection();
        for (var i = 0; i < 3; i++)
        {
            images.Add(new MagickImage(i == 1 ? MagickColors.Blue : MagickColors.Red, 8, 8) { AnimationDelay = 5, AnimationIterations = (uint)plays });
        }

        var source = Fixtures.Encode(images, MagickFormat.Gif);
        Assert.Equal(netscape, GifReference.Decode(source).NetscapeLoop);

        var decoded = await Fixtures.DecodeAsync(source);
        Assert.Equal(plays, decoded.LoopCount);
        var saved = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif) { LoopCount = decoded.LoopCount }, [.. decoded.Frames]);
        Assert.Equal(netscape, GifReference.Decode(saved).NetscapeLoop);
    }

    [Fact]
    public async Task Gif_Delays_SurviveDecodeAndEncode()
    {
        int[] delays = [0, 1, 2, 7, 150, 65535];
        using var images = new MagickImageCollection();
        foreach (var delay in delays)
        {
            images.Add(new MagickImage(delay % 2 == 0 ? MagickColors.Blue : MagickColors.Red, 8, 8) { AnimationDelay = (uint)delay });
        }

        var decoded = await Fixtures.DecodeAsync(Fixtures.Encode(images, MagickFormat.Gif));
        Assert.Equal(delays, decoded.Frames.Select(f => (int)f.FrameDelay!.Value.TotalMilliseconds / 10));

        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), [.. decoded.Frames]));
        Assert.Equal(delays, saved.Frames.Select(f => f.Delay));
    }

    [Fact]
    public async Task Gif_FramesWithMoreThan256Colours_StayCloseAndKeepTheirTransparency()
    {
        var frames = Enumerable.Range(0, 4).Select(i =>
        {
            var frame = Fixtures.Gradient(80, 60);
            for (var y = 0; y < 60; y++)
            {
                for (var x = i * 20; x < (i * 20) + 20; x++)
                {
                    frame.GetPixel(x, y).Clear();
                }
            }

            return frame;
        }).ToArray();

        var gif = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), frames);
        var saved = GifReference.Decode(gif);
        var decoded = await Fixtures.DecodeAsync(gif);

        for (var i = 0; i < frames.Length; i++)
        {
            Assert.InRange(Fixtures.MeanAbsoluteError(frames[i], decoded.Frames[i]), 0, 6.0);
            Assert.Equal(ToRgba(decoded.Frames[i]), saved.Frames[i].Rgba);
            for (var x = 0; x < 80; x++)
            {
                Assert.Equal(x / 20 == i ? 0 : 255, saved.Pixel(i, x, 30).A);
            }
        }
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Gif)]
    [InlineData(WellKnownFormatIds.WebP)]
    public async Task Animation_KeepsItsColourProfile(string formatId)
    {
        Fixtures.RequireEncoder(formatId);
        var icc = ColorProfiles.AdobeRGB1998.ToByteArray();
        var options = new ImageEncodeOptions(formatId, Profile: new ColorProfileInfo("Adobe RGB (1998)", ColorSpaceKind.AdobeRgb, icc));

        var decoded = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(options, Square(24, 8, 0), Square(24, 8, 8)));

        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal(icc, decoded.Profile.IccProfile);
    }

    [Fact]
    public async Task Gif_FramesOfDifferentSizes_ShareOneCanvas()
    {
        var saved = GifReference.Decode(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Gif), Solid(8, 8, 0, 0, 255), Solid(16, 4, 255, 0, 0)));

        Assert.Equal((16, 8), (saved.Width, saved.Height));
        Assert.Equal((255, 0, 0, 255), saved.Pixel(0, 4, 4));
        Assert.Equal((0, 0, 0, 0), saved.Pixel(0, 12, 2));
        Assert.Equal((0, 0, 255, 255), saved.Pixel(1, 12, 2));
        Assert.Equal((0, 0, 0, 0), saved.Pixel(1, 4, 6));
    }

    [Fact]
    public async Task WebP_AnimationWithTransparency_KeepsEveryFrameDelayAndRepeatCount()
    {
        Fixtures.RequireEncoder(WellKnownFormatIds.WebP);
        ImageFrameBuffer[] frames = [Square(24, 8, 0, 130), Square(24, 8, 8, 40), Square(24, 8, 16, 250)];

        var webp = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.WebP, Quality: 1.0) { LoopCount = 3 }, frames);
        var decoded = await Fixtures.DecodeAsync(webp);

        Assert.Equal(3, decoded.LoopCount);
        Assert.Equal([130, 40, 250], decoded.Frames.Select(f => (int)f.FrameDelay!.Value.TotalMilliseconds));
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.Equal(ToRgba(frames[i]), ToRgba(decoded.Frames[i]));
        }

        var again = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.WebP, Quality: 1.0) { LoopCount = decoded.LoopCount }, [.. decoded.Frames]));
        Assert.Equal(["R..", ".R.", "..R"], Pattern(again.Frames));
        Assert.Equal(3, again.LoopCount);
    }

    [Fact]
    public async Task WebP_LossyAnimationWithSoftEdges_StaysClose()
    {
        Fixtures.RequireEncoder(WellKnownFormatIds.WebP);
        var frames = Enumerable.Range(0, 4).Select(i => SoftDisc(64, 48, 12 + (i * 12), 24, 10, i * 20)).ToArray();

        var decoded = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.WebP, Quality: 0.92), frames));

        Assert.Equal(frames.Length, decoded.Frames.Count);
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.InRange(Fixtures.MeanAbsoluteError(frames[i], decoded.Frames[i]), 0, 3.0);
            Assert.Equal(0, decoded.Frames[i].GetPixel(1, 1)[3]);
        }
    }

    [Fact]
    public async Task WebP_StillImage_IsNotAnimated()
    {
        Fixtures.RequireEncoder(WellKnownFormatIds.WebP);
        var webp = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.WebP), Fixtures.Gradient(16, 16));
        Assert.DoesNotContain("ANMF", System.Text.Encoding.Latin1.GetString(webp), StringComparison.Ordinal);
        var decoded = await Fixtures.DecodeAsync(webp);
        Assert.Null(Assert.Single(decoded.Frames).FrameDelay);
    }

    /// <summary>A red square on a transparent canvas.</summary>
    private static ImageFrameBuffer Square(int width, int height, int left, int delay = 100)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        frame.FrameDelay = TimeSpan.FromMilliseconds(delay);
        for (var y = 0; y < height; y++)
        {
            for (var x = left; x < left + 8; x++)
            {
                ((ReadOnlySpan<byte>)[0, 0, 255, 255]).CopyTo(frame.GetPixel(x, y));
            }
        }

        return frame;
    }

    private static ImageFrameBuffer Solid(int width, int height, byte b, byte g, byte r) => ImageFrameBuffer.CreateFilled(width, height, b, g, r, 255);

    private static ImageFrameBuffer RandomFrame(Random random, int width, int height)
    {
        byte[][] colours = [[0, 0, 255, 255], [0, 255, 0, 255], [255, 0, 0, 255], [20, 40, 60, 255], [0, 0, 0, 0]];
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        frame.FrameDelay = TimeSpan.FromMilliseconds(random.Next(1, 20) * 10);
        for (var rectangle = 0; rectangle < 4; rectangle++)
        {
            int x0 = random.Next(width), y0 = random.Next(height), x1 = random.Next(x0, width) + 1, y1 = random.Next(y0, height) + 1;
            var colour = colours[random.Next(colours.Length)];
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    colour.CopyTo(frame.GetPixel(x, y));
                }
            }
        }

        return frame;
    }

    private static ImageFrameBuffer Noise(int width, int height, int colours, int seed)
    {
        var random = new Random(seed);
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = (byte)(random.Next(colours) * 255 / (colours - 1));
                ((ReadOnlySpan<byte>)[c, c, c, 255]).CopyTo(frame.GetPixel(x, y));
            }
        }

        return frame;
    }

    private static ImageFrameBuffer Palette256()
    {
        var frame = ImageFrameBuffer.Create(32, 32, PixelFormatKind.Bgra8Premultiplied);
        for (var i = 0; i < 1024; i++)
        {
            var c = i % 256;
            ((ReadOnlySpan<byte>)[(byte)c, (byte)(255 - c), (byte)((c * 7) & 0xFF), 255]).CopyTo(frame.GetPixel(i % 32, i / 32));
        }

        return frame;
    }

    private static ImageFrameBuffer SoftDisc(int width, int height, double cx, double cy, double radius, int blue)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Straight);
        frame.FrameDelay = TimeSpan.FromMilliseconds(80);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var a = Math.Clamp((radius - Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)))) / 4, 0, 1);
                ((ReadOnlySpan<byte>)[(byte)blue, 120, 200, (byte)Math.Round(a * 255)]).CopyTo(frame.GetPixel(x, y));
            }
        }

        return PixelConverter.Convert(frame, PixelFormatKind.Bgra8Premultiplied);
    }

    /// <summary>Six partial frames with the disposal codes None, Background, Previous, unspecified, Background and None.</summary>
    private static byte[] MixedDisposalGif()
    {
        using var images = new MagickImageCollection();
        void Add(IMagickColor<float> colour, uint width, uint height, int x, int y, GifDisposeMethod disposal, uint delay)
        {
            var image = new MagickImage(colour, width, height) { AnimationDelay = delay, GifDisposeMethod = disposal };
            image.Page = new MagickGeometry(x, y, 24, 16);
            images.Add(image);
        }

        Add(MagickColors.Blue, 16, 12, 2, 2, GifDisposeMethod.None, 10);
        Add(MagickColors.Red, 8, 8, 0, 0, GifDisposeMethod.Background, 20);
        Add(MagickColors.Lime, 10, 6, 6, 5, GifDisposeMethod.Previous, 30);
        Add(MagickColors.Yellow, 4, 4, 20, 12, GifDisposeMethod.Undefined, 40);
        Add(MagickColors.Cyan, 12, 3, 3, 3, GifDisposeMethod.Background, 50);
        Add(MagickColors.White, 2, 2, 12, 0, GifDisposeMethod.None, 60);
        return Fixtures.Encode(images, MagickFormat.Gif);
    }

    private static string[] ReferencePattern(byte[] gif)
    {
        var reference = GifReference.Decode(gif);
        return reference.Frames.Select(f => Cells(f.Rgba, reference.Width)).ToArray();
    }

    private static string[] Pattern(IReadOnlyList<ImageFrameBuffer> frames) => frames.Select(f => Cells(ToRgba(f), f.Width)).ToArray();

    /// <summary>Describes three 8-pixel cells: R = red, . = transparent, ? = anything else.</summary>
    private static string Cells(byte[] rgba, int width)
        => string.Concat(Enumerable.Range(0, 3).Select(cell =>
        {
            var pixel = rgba.AsSpan(((4 * width) + (cell * 8) + 4) * 4, 4);
            return pixel.SequenceEqual(Red) ? 'R' : pixel.SequenceEqual(Clear) ? '.' : '?';
        }));

    private static byte[] ToRgba(ImageFrameBuffer frame)
    {
        var straight = PixelConverter.Convert(frame, PixelFormatKind.Bgra8Straight);
        var result = new byte[frame.Width * frame.Height * 4];
        for (var y = 0; y < frame.Height; y++)
        {
            var row = straight.GetRowReadOnly(y);
            for (var x = 0; x < frame.Width; x++)
            {
                var o = ((y * frame.Width) + x) * 4;
                if (row[(x * 4) + 3] == 0)
                {
                    continue;
                }

                result[o] = row[(x * 4) + 2];
                result[o + 1] = row[(x * 4) + 1];
                result[o + 2] = row[x * 4];
                result[o + 3] = row[(x * 4) + 3];
            }
        }

        return result;
    }
}
