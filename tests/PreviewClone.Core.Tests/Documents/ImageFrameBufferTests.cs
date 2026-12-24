using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.Documents;

public sealed class ImageFrameBufferTests
{
    [Theory]
    [InlineData(PixelFormatKind.Bgra8Premultiplied, 4)]
    [InlineData(PixelFormatKind.Bgra8Straight, 4)]
    [InlineData(PixelFormatKind.Rgba16Float, 8)]
    [InlineData(PixelFormatKind.Rgba32Float, 16)]
    [InlineData(PixelFormatKind.Gray8, 1)]
    public void Create_UsesPackedStrideForFormat(PixelFormatKind format, int bpp)
    {
        var buffer = ImageFrameBuffer.Create(7, 3, format);

        Assert.Equal(bpp, format.BytesPerPixel());
        Assert.Equal(bpp, buffer.BytesPerPixel);
        Assert.Equal(7 * bpp, buffer.Stride);
        Assert.Equal(7 * bpp * 3, buffer.Pixels.Length);
        Assert.Equal(buffer.Stride * 3L, buffer.ByteCount);
        Assert.Equal(ImageFrameBuffer.DefaultDpi, buffer.DpiX);
        Assert.Null(buffer.FrameDelay);
    }

    [Fact]
    public void Constructor_RejectsStrideSmallerThanRow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageFrameBuffer(10, 2, 39, PixelFormatKind.Bgra8Premultiplied, new byte[80]));
    }

    [Fact]
    public void Constructor_RequiresPixelsUpToLastRowEndOnly()
    {
        // Stride 16 with 12 used bytes per row: the final row's padding need not exist (16 + 12 = 28 bytes).
        var buffer = new ImageFrameBuffer(3, 2, 16, PixelFormatKind.Bgra8Straight, new byte[28]);
        Assert.Equal(16, buffer.Stride);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageFrameBuffer(3, 2, 16, PixelFormatKind.Bgra8Straight, new byte[27]));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-3, 4)]
    public void Constructor_RejectsNonPositiveDimensions(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageFrameBuffer(width, height, 64, PixelFormatKind.Gray8, new byte[256]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageFrameBuffer.Create(width, height, PixelFormatKind.Gray8));
    }

    [Fact]
    public void Constructor_RejectsNullPixels()
    {
        Assert.Throws<ArgumentNullException>(() => new ImageFrameBuffer(1, 1, 4, PixelFormatKind.Bgra8Premultiplied, null!));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-72.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Dpi_MustBePositiveAndFinite(double dpi)
    {
        var buffer = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Gray8);

        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.DpiX = dpi);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.DpiY = dpi);
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageFrameBuffer.Create(1, 1, PixelFormatKind.Gray8, dpi));
    }

    [Fact]
    public void FrameDelay_MustNotBeNegative()
    {
        var buffer = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Gray8);
        buffer.FrameDelay = TimeSpan.FromMilliseconds(40);

        Assert.Equal(TimeSpan.FromMilliseconds(40), buffer.FrameDelay);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.FrameDelay = TimeSpan.FromMilliseconds(-1));
    }

    [Fact]
    public void GetRowAndPixel_AddressStridedMemory()
    {
        var pixels = new byte[(16 * 2) + 12];
        var buffer = new ImageFrameBuffer(3, 3, 16, PixelFormatKind.Bgra8Straight, pixels);

        buffer.GetPixel(2, 1)[3] = 0xAB;
        var row = buffer.GetRow(1);

        Assert.Equal(12, row.Length);
        Assert.Equal(0xAB, pixels[16 + 8 + 3]);
        Assert.Equal(0xAB, buffer.GetRowReadOnly(1)[11]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetRow(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetPixel(3, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetPixel(-1, 0));
    }

    [Fact]
    public void Clone_IsDeepPackedAndKeepsMetadata()
    {
        var pixels = new byte[(16 * 1) + 12];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)i;
        }

        var source = new ImageFrameBuffer(3, 2, 16, PixelFormatKind.Bgra8Straight, pixels, 144, 300, TimeSpan.FromMilliseconds(100));

        var clone = source.Clone();

        Assert.NotSame(source.Pixels, clone.Pixels);
        Assert.Equal(12, clone.Stride);
        Assert.Equal(24, clone.Pixels.Length);
        Assert.True(clone.ContentEquals(source));
        Assert.Equal((144.0, 300.0), (clone.DpiX, clone.DpiY));
        Assert.Equal(TimeSpan.FromMilliseconds(100), clone.FrameDelay);
        Assert.Equal(source.GetRowReadOnly(1).ToArray(), clone.GetRowReadOnly(1).ToArray());

        clone.GetPixel(0, 0)[0] = 0xFF;
        Assert.Equal(0, source.Pixels[0]);
        Assert.False(clone.ContentEquals(source));
    }

    [Fact]
    public void ContentEquals_ComparesGeometryFormatAndRows()
    {
        var a = ImageFrameBuffer.CreateFilled(2, 2, 1, 2, 3, 255);
        var b = ImageFrameBuffer.CreateFilled(2, 2, 1, 2, 3, 255);
        var differentFormat = ImageFrameBuffer.CreateFilled(2, 2, 1, 2, 3, 255, PixelFormatKind.Bgra8Straight);
        var differentSize = ImageFrameBuffer.CreateFilled(2, 1, 1, 2, 3, 255);

        Assert.True(a.ContentEquals(b));
        Assert.False(a.ContentEquals(differentFormat));
        Assert.False(a.ContentEquals(differentSize));
    }

    [Fact]
    public void CreateFilled_WritesBgraAndRejectsOtherFormats()
    {
        var buffer = ImageFrameBuffer.CreateFilled(2, 1, 10, 20, 30, 40);

        Assert.Equal(new byte[] { 10, 20, 30, 40, 10, 20, 30, 40 }, buffer.Pixels);
        Assert.Throws<ArgumentException>(() => ImageFrameBuffer.CreateFilled(1, 1, 0, 0, 0, 0, PixelFormatKind.Rgba16Float));
    }

    [Fact]
    public void PixelFormatHelpers_DescribeFormats()
    {
        Assert.True(PixelFormatKind.Bgra8Premultiplied.IsPremultiplied());
        Assert.False(PixelFormatKind.Bgra8Straight.IsPremultiplied());
        Assert.False(PixelFormatKind.Gray8.HasAlphaChannel());
        Assert.True(PixelFormatKind.Rgba16Float.IsFloatingPoint());
        Assert.False(PixelFormatKind.Bgra8Straight.IsFloatingPoint());
        Assert.Equal(16, PixelFormatKind.Rgba16Float.BitsPerChannel());
        Assert.Equal(32, PixelFormatKind.Rgba32Float.BitsPerChannel());
        Assert.Equal(8, PixelFormatKind.Gray8.BitsPerChannel());
    }
}
