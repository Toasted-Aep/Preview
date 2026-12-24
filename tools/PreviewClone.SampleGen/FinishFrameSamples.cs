using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.SampleGen;

/// <summary>
/// Finish-step fixtures for per-frame image markup and HDR markup colours (no personal content, fully synthetic):
/// <c>finish-frames.gif</c> (4 photo-like frames, 100–400 ms delays), <c>finish-pages.tif</c> (3 pages of different sizes
/// and resolutions) and <c>finish-hdr.exr</c> (a half-float landscape whose sun reaches 6× SDR white).
/// Usage: <c>dotnet run --project tools/PreviewClone.SampleGen -- --finish-frames &lt;outputDir&gt;</c>.
/// </summary>
internal static class FinishFrameSamples
{
    public static async Task<int> RunAsync(string output, IImageCodecRegistry codecs)
    {
        Directory.CreateDirectory(output);
        var frames = new List<ImageFrameBuffer>();
        for (var i = 0; i < 4; i++)
        {
            var frame = Tint(M2Samples.Landscape(480, 320), i);
            frame.FrameDelay = TimeSpan.FromMilliseconds(100 * (i + 1));
            frames.Add(frame);
        }

        await WriteAsync(codecs, Path.Combine(output, "finish-frames.gif"), WellKnownFormatIds.Gif, frames);

        var pages = new[] { (480, 320, 72.0), (400, 400, 150.0), (320, 480, 300.0) }
            .Select((p, i) =>
            {
                var page = Tint(M2Samples.Landscape(p.Item1, p.Item2), i + 1);
                page.DpiX = p.Item3;
                page.DpiY = p.Item3;
                return page;
            })
            .ToArray();
        await WriteAsync(codecs, Path.Combine(output, "finish-pages.tif"), WellKnownFormatIds.Tiff, pages);

        await WriteAsync(codecs, Path.Combine(output, "finish-hdr.exr"), WellKnownFormatIds.OpenExr, [Hdr(M2Samples.Landscape(480, 320))], bitDepth: 16);
        Console.WriteLine($"Finish frame samples written to {output}");
        return 0;
    }

    /// <summary>Rotates the hue of each frame a little so the frame thumbnails are told apart at a glance.</summary>
    private static ImageFrameBuffer Tint(ImageFrameBuffer source, int step)
    {
        var frame = source.Clone();
        for (var y = 0; y < frame.Height; y++)
        {
            var row = frame.GetRow(y);
            for (var x = 0; x < frame.Width; x++)
            {
                var px = row.Slice(x * 4, 4);
                (px[0], px[1], px[2]) = (step % 4) switch
                {
                    1 => (px[1], px[2], px[0]),
                    2 => (px[2], px[0], px[1]),
                    3 => ((byte)(255 - px[0]), px[1], px[2]),
                    _ => (px[0], px[1], px[2]),
                };
            }
        }

        return frame;
    }

    /// <summary>Converts an sRGB frame to half-float linear scRGB and boosts its brightest areas (the sun) up to 6×.</summary>
    private static ImageFrameBuffer Hdr(ImageFrameBuffer sdr)
    {
        var hdr = ImageFrameBuffer.Create(sdr.Width, sdr.Height, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < sdr.Height; y++)
        {
            var source = sdr.GetRowReadOnly(y);
            var target = hdr.GetRow(y);
            for (var x = 0; x < sdr.Width; x++)
            {
                var r = PreviewClone.Core.Color.ColorSpaces.SrgbByteToLinear(source[(x * 4) + 2]);
                var g = PreviewClone.Core.Color.ColorSpaces.SrgbByteToLinear(source[(x * 4) + 1]);
                var b = PreviewClone.Core.Color.ColorSpaces.SrgbByteToLinear(source[x * 4]);
                var luma = (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
                var boost = luma > 0.8f ? 1f + (25f * (luma - 0.8f)) : 1f;
                var px = target.Slice(x * 8, 8);
                BinaryPrimitives.WriteHalfLittleEndian(px, (Half)(r * boost));
                BinaryPrimitives.WriteHalfLittleEndian(px[2..], (Half)(g * boost));
                BinaryPrimitives.WriteHalfLittleEndian(px[4..], (Half)(b * boost));
                BinaryPrimitives.WriteHalfLittleEndian(px[6..], (Half)1f);
            }
        }

        return hdr;
    }

    private static async Task WriteAsync(IImageCodecRegistry codecs, string path, string formatId, IReadOnlyList<ImageFrameBuffer> frames, int bitDepth = 8)
    {
        await using (var stream = File.Create(path))
        {
            await codecs.EncodeAsync(frames, stream, new ImageEncodeOptions(formatId, Quality: 0.95, BitDepth: bitDepth), CancellationToken.None);
        }

        await using var read = File.OpenRead(path);
        var decoded = await codecs.DecodeAsync(read, Path.GetExtension(path), CancellationToken.None);
        if (decoded.Frames.Count != frames.Count)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)}: wrote {frames.Count} frames, read back {decoded.Frames.Count}.");
        }

        Console.WriteLine($"{Path.GetFileName(path)}: {decoded.Frames.Count} frame(s), first {decoded.Frames[0].Width}x{decoded.Frames[0].Height} {decoded.Frames[0].Format}, HDR={decoded.IsHdr}, delays={string.Join(",", decoded.Frames.Select(f => f.FrameDelay?.TotalMilliseconds))}");
    }
}
