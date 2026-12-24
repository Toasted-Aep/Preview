namespace PreviewClone.Core.Documents;

/// <summary>
/// The largest pixel buffer an <see cref="ImageFrameBuffer"/> may have. A buffer is one array, which cannot be larger than
/// 2 GB: about 268 megapixels with 16 bits per channel and 536 megapixels with 8. Tests (and the App's
/// <c>--image-buffer-limit</c> switch) lower the limit, so that the behaviour at the limit can be checked with small pictures.
/// </summary>
public static class ImageBufferLimit
{
    private static readonly AsyncLocal<long?> Scoped = new();
    private static long s_process = Array.MaxLength;

    /// <summary>Gets the limit in bytes that applies to the current asynchronous flow.</summary>
    public static long MaxBytes => Scoped.Value ?? Interlocked.Read(ref s_process);

    /// <summary>Returns whether a tightly packed buffer of this size is within the limit (free memory is not checked).</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="format">The pixel format.</param>
    /// <returns>Whether it fits.</returns>
    public static bool Fits(int width, int height, PixelFormatKind format)
        => SizeOf(width, height, format) <= MaxBytes;

    /// <summary>Lowers the limit for the current asynchronous flow and everything it starts, until the result is disposed.</summary>
    /// <param name="maxBytes">The limit in bytes (at least 1; values above the largest array have no effect).</param>
    /// <returns>Restores the previous limit when disposed.</returns>
    public static IDisposable Use(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        var previous = Scoped.Value;
        Scoped.Value = Math.Min(maxBytes, Array.MaxLength);
        return new Scope(previous);
    }

    /// <summary>Sets the limit of the whole process.</summary>
    /// <param name="maxBytes">The limit in bytes (at least 1; values above the largest array have no effect).</param>
    public static void SetProcessLimit(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        Interlocked.Exchange(ref s_process, Math.Min(maxBytes, Array.MaxLength));
    }

    /// <summary>Allocates the pixels of a tightly packed buffer.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="format">The pixel format.</param>
    /// <returns>The zeroed array.</returns>
    /// <exception cref="ImageTooLargeException">The buffer is over the limit, or there is not enough free memory.</exception>
    internal static byte[] Allocate(int width, int height, PixelFormatKind format)
    {
        var size = SizeOf(width, height, format);
        if (size > MaxBytes || (long)width * format.BytesPerPixel() > int.MaxValue)
        {
            throw ImageTooLargeException.OverLimit(width, height, format);
        }

        try
        {
            return new byte[size];
        }
        catch (OutOfMemoryException ex)
        {
            throw ImageTooLargeException.NotEnoughMemory(width, height, size, ex);
        }
    }

    private static long SizeOf(int width, int height, PixelFormatKind format)
    {
        // Two 31-bit numbers fit into 62 bits; the bytes per pixel (at most 16) can take the product over 63.
        var pixels = (long)width * height;
        return pixels > long.MaxValue / 16 ? long.MaxValue : pixels * format.BytesPerPixel();
    }

    private sealed class Scope(long? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}
