using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class LinearMarkupBlendTests
{
    private static ImageFrameBuffer HalfFrame(int width, int height, float r, float g, float b, float a = 1f)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < height; y++)
        {
            var row = frame.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteHalfLittleEndian(row[(x * 8)..], (Half)r);
                BinaryPrimitives.WriteHalfLittleEndian(row[((x * 8) + 2)..], (Half)g);
                BinaryPrimitives.WriteHalfLittleEndian(row[((x * 8) + 4)..], (Half)b);
                BinaryPrimitives.WriteHalfLittleEndian(row[((x * 8) + 6)..], (Half)a);
            }
        }

        return frame;
    }

    private static float[] ReadHalf(ImageFrameBuffer frame, int x, int y)
    {
        var px = frame.GetPixel(x, y);
        return [(float)BinaryPrimitives.ReadHalfLittleEndian(px), (float)BinaryPrimitives.ReadHalfLittleEndian(px[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(px[4..]), (float)BinaryPrimitives.ReadHalfLittleEndian(px[6..])];
    }

    private static float[] ReadSingle(ImageFrameBuffer frame, int x, int y)
    {
        var px = frame.GetPixel(x, y);
        return [BinaryPrimitives.ReadSingleLittleEndian(px), BinaryPrimitives.ReadSingleLittleEndian(px[4..]), BinaryPrimitives.ReadSingleLittleEndian(px[8..]), BinaryPrimitives.ReadSingleLittleEndian(px[12..])];
    }

    [Fact]
    public void ToScRgb_IsSdrWhiteReferencedLinearLight()
    {
        var red = LinearMarkupBlend.ToScRgb(new ColorRgba(255, 0, 0, 255));
        Assert.Equal((1f, 0f, 0f, 1f), red);

        var mid = LinearMarkupBlend.ToScRgb(new ColorRgba(188, 188, 188, 128));
        Near(ColorSpaces.SrgbToLinear(188 / 255.0), mid.R, 1e-6); // ≈ 0.503, not the raw code value 0.737
        Near(128 / 255.0, mid.A, 1e-6);
    }

    [Fact]
    public void Opaque_RedMarkup_LandsAtSdrRedAndLeavesHighlightsAlone()
    {
        var frame = HalfFrame(3, 1, 4f, 4f, 4f); // a 4x SDR-white highlight
        var layer = ImageFrameBuffer.Create(3, 1, PixelFormatKind.Bgra8Premultiplied);
        layer.GetPixel(1, 0)[2] = 255; // R
        layer.GetPixel(1, 0)[3] = 255; // A

        var result = LinearMarkupBlend.CompositeOver(frame, layer);

        Assert.Equal(new[] { 4f, 4f, 4f, 1f }, ReadHalf(result, 0, 0));
        Assert.Equal(new[] { 1f, 0f, 0f, 1f }, ReadHalf(result, 1, 0));
        Assert.Equal(new[] { 4f, 4f, 4f, 1f }, ReadHalf(result, 2, 0));
        Assert.Equal(new[] { 4f, 4f, 4f, 1f }, ReadHalf(frame, 1, 0)); // the input is not modified
    }

    [Fact]
    public void MidGrey_IsDecodedNotCopied()
    {
        var frame = HalfFrame(1, 1, 0f, 0f, 0f);
        var layer = ImageFrameBuffer.CreateFilled(1, 1, 188, 188, 188, 255);

        var px = ReadHalf(LinearMarkupBlend.CompositeOver(frame, layer), 0, 0);

        Near(ColorSpaces.SrgbToLinear(188 / 255.0), px[0], 2e-3);
    }

    [Fact]
    public void Translucent_PremultipliedMarkup_BlendsInLinearLight()
    {
        var frame = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba32Float, 72, 144);
        frame.FrameDelay = TimeSpan.FromMilliseconds(70);
        var px = frame.GetPixel(0, 0);
        BinaryPrimitives.WriteSingleLittleEndian(px, 2f);
        BinaryPrimitives.WriteSingleLittleEndian(px[4..], 2f);
        BinaryPrimitives.WriteSingleLittleEndian(px[8..], 2f);
        BinaryPrimitives.WriteSingleLittleEndian(px[12..], 1f);

        // 50 % blue, premultiplied: B = 128, A = 128.
        var layer = ImageFrameBuffer.CreateFilled(1, 1, 128, 0, 0, 128);

        var result = LinearMarkupBlend.CompositeOver(frame, layer);
        var a = 128 / 255f;
        var value = ReadSingle(result, 0, 0);
        Near(2f * (1 - a), value[0], 1e-5);
        Near(1f * a + (2f * (1 - a)), value[2], 1e-5);
        Near(1f, value[3], 1e-5);
        Assert.Equal(72, result.DpiX);
        Assert.Equal(144, result.DpiY);
        Assert.Equal(TimeSpan.FromMilliseconds(70), result.FrameDelay);
    }

    [Fact]
    public void Transparency_IsDetected()
    {
        var layer = ImageFrameBuffer.Create(4, 2, PixelFormatKind.Bgra8Premultiplied);
        Assert.True(LinearMarkupBlend.IsFullyTransparent(layer));
        layer.GetPixel(3, 1)[3] = 1;
        Assert.False(LinearMarkupBlend.IsFullyTransparent(layer));
        Assert.Throws<ArgumentException>(() => LinearMarkupBlend.IsFullyTransparent(ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba16Float)));
    }

    [Fact]
    public void Contract_IsEnforced()
    {
        var hdr = HalfFrame(2, 2, 1f, 1f, 1f);
        Assert.Throws<ArgumentException>(() => LinearMarkupBlend.CompositeOver(ImageFrameBuffer.Create(2, 2, PixelFormatKind.Bgra8Premultiplied), ImageFrameBuffer.Create(2, 2, PixelFormatKind.Bgra8Premultiplied)));
        Assert.Throws<ArgumentException>(() => LinearMarkupBlend.CompositeOver(hdr, ImageFrameBuffer.Create(2, 2, PixelFormatKind.Gray8)));
        Assert.Throws<ArgumentException>(() => LinearMarkupBlend.CompositeOver(hdr, ImageFrameBuffer.Create(3, 2, PixelFormatKind.Bgra8Premultiplied)));
        Assert.Throws<ArgumentNullException>(() => LinearMarkupBlend.CompositeOver(null!, hdr));
    }
}
