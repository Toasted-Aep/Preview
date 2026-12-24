using System.Globalization;

namespace PreviewClone.Core.Documents;

/// <summary>
/// A CPU pixel buffer crossing layer boundaries (decoded frames, rendered PDF tiles, readbacks). The layout is explicit:
/// <see cref="Format"/>, <see cref="Stride"/> (bytes per row, at least <c>Width × BytesPerPixel</c>) and rows stored top
/// to bottom.
/// </summary>
/// <remarks>
/// The pixel array is owned by the buffer. Producers must not mutate a buffer after handing it to another layer;
/// transforms return new buffers (<see cref="Clone"/> makes a deep copy).
/// </remarks>
public sealed class ImageFrameBuffer
{
    /// <summary>The resolution assumed when a source carries none (Windows convention).</summary>
    public const double DefaultDpi = 96.0;

    private double _dpiX;
    private double _dpiY;
    private TimeSpan? _frameDelay;

    /// <summary>Initializes a buffer over an existing pixel array (the array is not copied).</summary>
    /// <param name="width">The width in pixels (&gt; 0).</param>
    /// <param name="height">The height in pixels (&gt; 0).</param>
    /// <param name="stride">The bytes per row (≥ <c>width × BytesPerPixel</c>).</param>
    /// <param name="format">The pixel format.</param>
    /// <param name="pixels">The pixel data; at least <c>(height - 1) × stride + width × BytesPerPixel</c> bytes.</param>
    /// <param name="dpiX">The horizontal resolution in pixels per inch.</param>
    /// <param name="dpiY">The vertical resolution in pixels per inch.</param>
    /// <param name="frameDelay">The display duration of this frame in an animation, if any.</param>
    /// <exception cref="ArgumentOutOfRangeException">A dimension, the stride, the array length or a resolution is invalid.</exception>
    public ImageFrameBuffer(
        int width,
        int height,
        int stride,
        PixelFormatKind format,
        byte[] pixels,
        double dpiX = DefaultDpi,
        double dpiY = DefaultDpi,
        TimeSpan? frameDelay = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var bpp = format.BytesPerPixel();
        var rowBytes = (long)width * bpp;
        if (stride < rowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), stride, string.Create(CultureInfo.InvariantCulture, $"Stride must be at least width × bytes-per-pixel ({rowBytes})."));
        }

        var required = ((long)(height - 1) * stride) + rowBytes;
        if (pixels.LongLength < required)
        {
            throw new ArgumentOutOfRangeException(nameof(pixels), pixels.LongLength, string.Create(CultureInfo.InvariantCulture, $"The pixel array must hold at least {required} bytes."));
        }

        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        Pixels = pixels;
        DpiX = dpiX;
        DpiY = dpiY;
        FrameDelay = frameDelay;
    }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the number of bytes per row.</summary>
    public int Stride { get; }

    /// <summary>Gets the pixel format.</summary>
    public PixelFormatKind Format { get; }

    /// <summary>Gets the pixel data (rows top to bottom, <see cref="Stride"/> bytes apart).</summary>
    public byte[] Pixels { get; }

    /// <summary>Gets the bytes per pixel of <see cref="Format"/>.</summary>
    public int BytesPerPixel => Format.BytesPerPixel();

    /// <summary>Gets the number of meaningful bytes per row (<c>Width × BytesPerPixel</c>).</summary>
    public int RowBytes => Width * BytesPerPixel;

    /// <summary>Gets the size of the pixel data in bytes as described by the layout (<c>Stride × Height</c>).</summary>
    public long ByteCount => (long)Stride * Height;

    /// <summary>Gets or sets the horizontal resolution in pixels per inch (positive and finite).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double DpiX
    {
        get => _dpiX;
        set => _dpiX = RequireDpi(value);
    }

    /// <summary>Gets or sets the vertical resolution in pixels per inch (positive and finite).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double DpiY
    {
        get => _dpiY;
        set => _dpiY = RequireDpi(value);
    }

    /// <summary>Gets or sets the display duration of this frame in an animation (GIF), or <see langword="null"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan? FrameDelay
    {
        get => _frameDelay;
        set => _frameDelay = value is { } d && d < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(value), value, "Frame delay must not be negative.")
            : value;
    }

    /// <summary>Allocates a zero-filled buffer with a tightly packed stride.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="format">The pixel format.</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <returns>The new buffer.</returns>
    /// <exception cref="ImageTooLargeException">The buffer is over <see cref="ImageBufferLimit"/>, or there is not enough free memory.</exception>
    public static ImageFrameBuffer Create(int width, int height, PixelFormatKind format, double dpiX = DefaultDpi, double dpiY = DefaultDpi)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var pixels = ImageBufferLimit.Allocate(width, height, format);
        return new ImageFrameBuffer(width, height, width * format.BytesPerPixel(), format, pixels, dpiX, dpiY);
    }

    /// <summary>Allocates a buffer filled with one BGRA colour (8-bit formats only).</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="b">Blue.</param>
    /// <param name="g">Green.</param>
    /// <param name="r">Red.</param>
    /// <param name="a">Alpha.</param>
    /// <param name="format">A BGRA8 format.</param>
    /// <returns>The new buffer.</returns>
    /// <exception cref="ArgumentException"><paramref name="format"/> is not a BGRA8 format.</exception>
    public static ImageFrameBuffer CreateFilled(int width, int height, byte b, byte g, byte r, byte a, PixelFormatKind format = PixelFormatKind.Bgra8Premultiplied)
    {
        if (format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight))
        {
            throw new ArgumentException("Only BGRA8 formats can be filled with a BGRA colour.", nameof(format));
        }

        var buffer = Create(width, height, format);
        var span = buffer.Pixels.AsSpan();
        for (var i = 0; i < span.Length; i += 4)
        {
            span[i] = b;
            span[i + 1] = g;
            span[i + 2] = r;
            span[i + 3] = a;
        }

        return buffer;
    }

    /// <summary>Returns the meaningful bytes of row <paramref name="y"/> (without stride padding).</summary>
    /// <param name="y">The row index.</param>
    /// <returns>A writable span over the row.</returns>
    public Span<byte> GetRow(int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return Pixels.AsSpan(y * Stride, RowBytes);
    }

    /// <summary>Returns the meaningful bytes of row <paramref name="y"/> as a read-only span.</summary>
    /// <param name="y">The row index.</param>
    /// <returns>A read-only span over the row.</returns>
    public ReadOnlySpan<byte> GetRowReadOnly(int y) => GetRow(y);

    /// <summary>Returns the bytes of pixel (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <param name="x">The column.</param>
    /// <param name="y">The row.</param>
    /// <returns>A writable span of <see cref="BytesPerPixel"/> bytes.</returns>
    public Span<byte> GetPixel(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Width);
        return GetRow(y).Slice(x * BytesPerPixel, BytesPerPixel);
    }

    /// <summary>Creates a deep copy (pixels, resolution and frame delay) with a tightly packed stride.</summary>
    /// <returns>The copy.</returns>
    /// <exception cref="ImageTooLargeException">There is not enough free memory for the copy.</exception>
    public ImageFrameBuffer Clone()
    {
        var rowBytes = RowBytes;
        var pixels = ImageBufferLimit.Allocate(Width, Height, Format);
        if (rowBytes == Stride)
        {
            Pixels.AsSpan(0, pixels.Length).CopyTo(pixels);
        }
        else
        {
            for (var y = 0; y < Height; y++)
            {
                GetRowReadOnly(y).CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
            }
        }

        return new ImageFrameBuffer(Width, Height, rowBytes, Format, pixels, DpiX, DpiY, FrameDelay);
    }

    /// <summary>Returns <see langword="true"/> when both buffers have the same dimensions, format and row contents.</summary>
    /// <param name="other">The buffer to compare with.</param>
    /// <returns>Whether the pixel contents are equal (stride padding and metadata are ignored).</returns>
    public bool ContentEquals(ImageFrameBuffer other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Width != Width || other.Height != Height || other.Format != Format)
        {
            return false;
        }

        for (var y = 0; y < Height; y++)
        {
            if (!GetRowReadOnly(y).SequenceEqual(other.GetRowReadOnly(y)))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height} {Format} (stride {Stride}, {DpiX}x{DpiY} dpi)");

    private static double RequireDpi(double value)
        => value > 0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Resolution must be positive and finite.");
}
