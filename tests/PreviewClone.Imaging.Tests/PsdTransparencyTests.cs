using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Tests.TestSupport;

namespace PreviewClone.Imaging.Tests;

/// <summary>
/// PSD files with partly transparent pixels (review finding F4). The merged image of a PSD holds its colours blended with white;
/// Magick.NET writes them plain, although its own reader (like Photoshop) removes the white again, so every save changed them.
/// The files are checked with <see cref="PsdReference"/>, which knows nothing about Magick.NET.
/// </summary>
public sealed class PsdTransparencyTests : IDisposable
{
    private const int Width = 64;
    private const int Height = 70; // more than one strip of rows

    private readonly ImageCodecRegistry _codecs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _codecs.Dispose();

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public async Task Write_StoresTheMergedImageBlendedWithWhite_AndTheLayerPlain(int bits)
    {
        var frame = Pattern(bits);

        var psd = PsdReference.Read(await EncodeAsync(frame, bits));

        Assert.Equal((Width, Height, bits, 3), (psd.Width, psd.Height, psd.Depth, psd.Mode));
        Assert.Equal(-1, psd.LayerCount);
        Assert.Equal(4, psd.Merged.Count);
        var layer = Assert.Single(psd.Layers);
        Assert.Equal((0, 0, Width, Height), (layer.Left, layer.Top, layer.Right, layer.Bottom));
        for (var i = 0; i < Width * Height; i++)
        {
            var alpha = psd.Merged[3][i];
            Assert.Equal(alpha, layer.Channels[-1][i]);
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(PsdReference.OverWhite(layer.Channels[c][i], alpha, bits), psd.Merged[c][i]);
            }

            if (bits == 16)
            {
                var pixel = MemoryMarshal.Cast<byte, ushort>(frame.GetPixel(i % Width, i / Width));
                Assert.Equal([pixel[0], pixel[1], pixel[2], pixel[3]], [layer.Channels[0][i], layer.Channels[1][i], layer.Channels[2][i], alpha]);
            }
        }
    }

    /// <summary>The numbers of the review: alpha 34455 of 65535 turned 44337,0,10111 into 25215,0,0.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public async Task TenSaves_ChangeNoPixel(int bits)
    {
        var frame = Pattern(bits);
        var current = frame;

        for (var save = 1; save <= 10; save++)
        {
            var decoded = await _codecs.DecodeAsync(new MemoryStream(await EncodeAsync(current, bits)), WellKnownFormatIds.Psd, Ct);
            current = Assert.Single(decoded.Frames);
            Assert.True(decoded.HasAlpha);
            Assert.True(frame.ContentEquals(current), $"The picture changed with save {save}.");
        }
    }

    /// <summary>
    /// A file like Photoshop's, with layers that only together make the picture: the merged image counts, white removed. Saving
    /// it again and again keeps every value (removing the white rounds once).
    /// </summary>
    [Theory]
    [InlineData(8, 3)]
    [InlineData(16, 3)]
    [InlineData(8, 1)]
    [InlineData(16, 1)]
    public async Task Read_MergedImageOfSeveralLayers_RemovesTheWhite(int bits, int mode)
    {
        var top = bits == 16 ? 65535 : 255;
        var plain = Planes(bits, mode == 1 ? 1 : 3, out var alpha);
        var merged = plain.Select(p => p.Zip(alpha, (c, a) => PsdReference.OverWhite(c, a, bits)).ToArray()).Append(alpha).ToArray();
        var other = new Dictionary<int, int[]> { [-1] = new int[alpha.Length] };
        for (var c = 0; c < plain.Length; c++)
        {
            other[c] = new int[alpha.Length];
        }

        var file = PsdReference.Write(Width, Height, bits, mode, merged, layers: [other, other]);

        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Psd, Ct);

        var frame = decoded.Frames[0];
        for (var i = 0; i < alpha.Length; i++)
        {
            var (r, g, b, a) = Straight(frame, i);
            Assert.Equal(alpha[i], a);
            if (a == 0)
            {
                continue;
            }

            // One step of the merged image is worth top / alpha steps of the plain colour.
            var tolerance = (0.5 * top / a) + 1.0;
            Assert.InRange(r - plain[0][i], -tolerance, tolerance);
            Assert.InRange(g - plain[plain.Length == 1 ? 0 : 1][i], -tolerance, tolerance);
            Assert.InRange(b - plain[plain.Length == 1 ? 0 : 2][i], -tolerance, tolerance);
        }

        var current = frame;
        for (var save = 1; save <= 10; save++)
        {
            current = (await _codecs.DecodeAsync(new MemoryStream(await EncodeAsync(current, bits)), WellKnownFormatIds.Psd, Ct)).Frames[0];
            Assert.True(frame.ContentEquals(current), $"The picture changed with save {save}.");
        }
    }

    /// <summary>Files that ImageMagick (and earlier versions of the App) wrote have plain colours in the merged image; the layer tells.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public async Task Read_FileWithPlainMergedColours_UsesTheLayer(int bits)
    {
        var frame = Pattern(bits);
        var plain = Planes(bits, 3, out var alpha);
        var layer = new Dictionary<int, int[]> { [0] = plain[0], [1] = plain[1], [2] = plain[2], [-1] = alpha };
        var file = PsdReference.Write(Width, Height, bits, 3, [.. plain, alpha], layers: [layer]);

        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Psd, Ct);

        Assert.True(frame.ContentEquals(decoded.Frames[0]));
    }

    /// <summary>
    /// The colour mode belongs to the whole file, so the merged image and the layer must have the same channels: gray only when
    /// the picture itself is gray, also where it is transparent, and never next to an RGB profile.
    /// </summary>
    [Theory]
    [InlineData(8, "gray", false, 1)]
    [InlineData(16, "gray", false, 1)]
    [InlineData(8, "gray", true, 3)]
    [InlineData(16, "gray", true, 3)]
    [InlineData(8, "colour under full transparency", false, 3)]
    [InlineData(16, "colour under full transparency", false, 3)]
    [InlineData(8, "opaque gray", false, 1)]
    [InlineData(8, "opaque gray", true, 3)]
    public async Task Write_MergedImageAndLayer_HaveTheSameColourMode(int bits, string content, bool rgbProfile, int expectedMode)
    {
        var top = bits == 16 ? 65535 : 255;
        var frame = ImageFrameBuffer.Create(4, 2, bits == 16 ? PixelFormatKind.Rgba16Straight : PixelFormatKind.Bgra8Straight);
        for (var i = 0; i < 8; i++)
        {
            var isHidden = i == 3 && content != "opaque gray";
            int[] pixel = [i * 30, i * 30, i * 30, isHidden ? 0 : i == 5 && content != "opaque gray" ? top / 3 : top];
            if (isHidden && content != "gray")
            {
                pixel[0] = 200;
            }

            for (var c = 0; c < 4; c++)
            {
                if (bits == 16)
                {
                    MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan())[(i * 4) + c] = (ushort)pixel[c];
                }
                else
                {
                    frame.Pixels[(i * 4) + (c < 3 ? 2 - c : 3)] = (byte)pixel[c];
                }
            }
        }

        var profile = rgbProfile ? new ColorProfileInfo("sRGB", ColorSpaceKind.Srgb, ColorProfiles.SRGB.ToByteArray()) : null;
        using var stream = new MemoryStream();
        await _codecs.EncodeAsync([frame], stream, new ImageEncodeOptions(WellKnownFormatIds.Psd, 1, true, bits, Profile: profile), Ct);

        var psd = PsdReference.Read(stream.ToArray());
        Assert.Equal(expectedMode, psd.Mode);
        Assert.Equal(expectedMode + 1, psd.Merged.Count);
        Assert.Equal(expectedMode + 1, psd.Layers[0].Channels.Count);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(stream.ToArray()), WellKnownFormatIds.Psd, Ct);
        Assert.Equal(rgbProfile, decoded.Profile.IccProfile is { Length: > 0 });
    }

    /// <summary>What Magick.NET writes on its own is still the reason for all this; this test tells when it changes.</summary>
    [Fact]
    public void MagickAlone_StillWritesPlainMergedColours()
    {
        using var image = new MagickImage(new MagickColor(Quantum.Max, 0, 0, Quantum.Max / 2), 4, 4) { Depth = 8 };

        var psd = PsdReference.Read(image.ToByteArray(MagickFormat.Psd));

        Assert.Equal(0, psd.Merged[1][0]); // blended with white it would be 127
    }

    /// <summary>A positive layer count: the extra channel is a saved selection, not transparency, and the picture is opaque.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task Read_ExtraChannelThatIsNoTransparency_IsOpaque(int? layerCount)
    {
        var plain = Planes(8, 3, out var alpha);
        var layer = new Dictionary<int, int[]> { [0] = plain[0], [1] = plain[1], [2] = plain[2] };
        var file = PsdReference.Write(Width, Height, 8, 3, [.. plain, alpha], layerCount, layerCount is null ? null : [layer]);

        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Psd, Ct);

        Assert.False(decoded.HasAlpha);
        for (var i = 0; i < alpha.Length; i++)
        {
            Assert.Equal((plain[0][i], plain[1][i], plain[2][i], 255), Straight(decoded.Frames[0], i));
        }
    }

    /// <summary>Saved without "maximum compatibility": the merged image is only a white page, the layers are the picture.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Read_WithoutMergedImage_CombinesTheLayers(int mode)
    {
        var plain = Planes(8, mode == 1 ? 1 : 3, out var alpha);
        var layer = new Dictionary<int, int[]> { [-1] = alpha };
        for (var c = 0; c < plain.Length; c++)
        {
            layer[c] = plain[c];
        }

        var white = Enumerable.Repeat(255, alpha.Length).ToArray();
        var file = PsdReference.Write(Width, Height, 8, mode, [.. plain.Select(_ => white), white], layers: [layer], hasMergedData: false);

        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Psd, Ct);

        for (var i = 0; i < alpha.Length; i++)
        {
            var (r, _, _, a) = Straight(decoded.Frames[0], i);
            Assert.InRange(a - alpha[i], -1, 1);
            if (a > 0)
            {
                Assert.InRange(r - plain[0][i], -(128.0 / a) - 1, (128.0 / a) + 1);
            }
        }
    }

    /// <summary>An opaque picture needs no blending and stays a plain, exact file.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public async Task Opaque_IsUnchanged(int bits)
    {
        var frame = Pattern(bits, opaque: true);
        var file = await EncodeAsync(frame, bits);

        var psd = PsdReference.Read(file);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Psd, Ct);

        Assert.True(frame.ContentEquals(decoded.Frames[0]));
        Assert.Equal(psd.Layers[0].Channels[0], psd.Merged[0]);
        Assert.False(decoded.HasAlpha);
    }

    /// <summary>Resolution and colour profile survive with and without transparency.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolutionAndProfile_AreKept(bool opaque)
    {
        var frame = Pattern(16, opaque);
        var icc = ColorProfiles.SRGB.ToByteArray();
        using var stream = new MemoryStream();
        await _codecs.EncodeAsync([frame], stream, new ImageEncodeOptions(WellKnownFormatIds.Psd, 1, true, 16, 300, 300, new ColorProfileInfo("sRGB", ColorSpaceKind.Srgb, icc)), Ct);

        var decoded = await _codecs.DecodeAsync(new MemoryStream(stream.ToArray()), WellKnownFormatIds.Psd, Ct);

        Assert.Equal(300, decoded.Frames[0].DpiX, 0.1);
        Assert.Equal(300, decoded.Frames[0].DpiY, 0.1);
        Assert.Equal(icc, decoded.Profile.IccProfile);
        Assert.True(frame.ContentEquals(decoded.Frames[0]));
    }

    private async Task<byte[]> EncodeAsync(ImageFrameBuffer frame, int bits)
    {
        using var stream = new MemoryStream();
        await _codecs.EncodeAsync([frame], stream, new ImageEncodeOptions(WellKnownFormatIds.Psd, 1, true, bits), Ct);
        return stream.ToArray();
    }

    /// <summary>The frame the App holds for <see cref="Planes"/>: 16 bits straight, or 8 bits premultiplied.</summary>
    private static ImageFrameBuffer Pattern(int bits, bool opaque = false)
    {
        var planes = Planes(bits, 3, out var alpha);
        var frame = ImageFrameBuffer.Create(Width, Height, bits == 16 ? PixelFormatKind.Rgba16Straight : PixelFormatKind.Bgra8Premultiplied);
        for (var i = 0; i < alpha.Length; i++)
        {
            var a = opaque ? (bits == 16 ? 65535 : 255) : alpha[i];
            if (bits == 16)
            {
                var pixel = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan(i * 8, 8));
                pixel[0] = (ushort)planes[0][i];
                pixel[1] = (ushort)planes[1][i];
                pixel[2] = (ushort)planes[2][i];
                pixel[3] = (ushort)a;
            }
            else
            {
                var pixel = frame.Pixels.AsSpan(i * 4, 4);
                pixel[0] = (byte)(((planes[2][i] * a) + 127) / 255);
                pixel[1] = (byte)(((planes[1][i] * a) + 127) / 255);
                pixel[2] = (byte)(((planes[0][i] * a) + 127) / 255);
                pixel[3] = (byte)a;
            }
        }

        return frame;
    }

    /// <summary>Plain colours and every kind of alpha: none, almost none, partial, almost full and full.</summary>
    private static int[][] Planes(int bits, int colors, out int[] alpha)
    {
        var top = bits == 16 ? 65535 : 255;
        var random = new Random(4711);
        var count = Width * Height;
        var planes = Enumerable.Range(0, colors).Select(_ => Enumerable.Range(0, count).Select(_ => random.Next(top + 1)).ToArray()).ToArray();
        alpha = [.. Enumerable.Range(0, count).Select(i => (i % 5) switch { 0 => top, 1 => 0, 2 => random.Next(1, 21), 3 => top - random.Next(1, 5), _ => random.Next(top + 1) })];
        if (bits == 16)
        {
            alpha[0] = 34455;
            planes[0][0] = 44337;
            if (colors == 3)
            {
                planes[1][0] = 0;
                planes[2][0] = 10111;
            }
        }

        return planes;
    }

    private static (int R, int G, int B, int A) Straight(ImageFrameBuffer frame, int index)
    {
        var bytes = frame.GetPixel(index % frame.Width, index / frame.Width);
        if (frame.Format == PixelFormatKind.Rgba16Straight)
        {
            var pixel = MemoryMarshal.Cast<byte, ushort>(bytes);
            return (pixel[0], pixel[1], pixel[2], pixel[3]);
        }

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, frame.Format);
        int a = bytes[3];
        return a == 0 ? (0, 0, 0, 0) : (Plain(bytes[2]), Plain(bytes[1]), Plain(bytes[0]), a);

        int Plain(int value) => (int)Math.Round(value * 255.0 / a);
    }
}
