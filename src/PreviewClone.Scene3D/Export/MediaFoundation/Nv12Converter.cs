using PreviewClone.Core.Documents;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>
/// BGRA8 ⇄ NV12 (4:2:0, BT.709, limited range 16–235 / 16–240) conversion for the H.264/HEVC encoders and for decoding
/// verification. Premultiplied pixels are composited over black (they already are); straight alpha is multiplied in.
/// </summary>
internal static class Nv12Converter
{
    // BT.709 limited range, 8-bit, fixed point ×2^16.
    private const int YR = 11966;   // 0.2126 × 219/255
    private const int YG = 40254;   // 0.7152 × 219/255
    private const int YB = 4064;    // 0.0722 × 219/255
    private const int UR = -6596;   // -0.1146 × 224/255
    private const int UG = -22189;  // -0.3854 × 224/255
    private const int UB = 28785;   // 0.5 × 224/255
    private const int VR = 28785;   // 0.5 × 224/255
    private const int VG = -26145;  // -0.4542 × 224/255
    private const int VB = -2640;   // -0.0458 × 224/255

    /// <summary>Returns the NV12 byte size of a frame (even dimensions).</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>The size.</returns>
    public static int GetSize(int width, int height) => checked(width * height * 3 / 2);

    /// <summary>Converts the top-left <paramref name="width"/> × <paramref name="height"/> pixels of a BGRA8 frame to NV12.</summary>
    /// <param name="source">The frame (BGRA8 straight or premultiplied).</param>
    /// <param name="width">The even output width (≤ the frame width).</param>
    /// <param name="height">The even output height (≤ the frame height).</param>
    /// <param name="destination">The NV12 output, <see cref="GetSize"/> bytes.</param>
    public static void FromBgra(ImageFrameBuffer source, int width, int height, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight))
        {
            throw new ArgumentException("NV12 conversion needs a BGRA8 frame.", nameof(source));
        }

        if ((width & 1) != 0 || (height & 1) != 0 || width <= 0 || height <= 0 || width > source.Width || height > source.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The NV12 size must be even and fit inside the frame.");
        }

        if (destination.Length < GetSize(width, height))
        {
            throw new ArgumentException("The NV12 buffer is too small.", nameof(destination));
        }

        var straight = source.Format == PixelFormatKind.Bgra8Straight;
        var yPlane = destination[..(width * height)];
        var uvPlane = destination.Slice(width * height, width * height / 2);
        Span<int> r = stackalloc int[4];
        Span<int> g = stackalloc int[4];
        Span<int> b = stackalloc int[4];
        for (var y = 0; y < height; y += 2)
        {
            var row0 = source.GetRowReadOnly(y);
            var row1 = source.GetRowReadOnly(y + 1);
            var yRow0 = yPlane.Slice(y * width, width);
            var yRow1 = yPlane.Slice((y + 1) * width, width);
            var uvRow = uvPlane.Slice(y / 2 * width, width);
            for (var x = 0; x < width; x += 2)
            {
                Read(row0, x, straight, out r[0], out g[0], out b[0]);
                Read(row0, x + 1, straight, out r[1], out g[1], out b[1]);
                Read(row1, x, straight, out r[2], out g[2], out b[2]);
                Read(row1, x + 1, straight, out r[3], out g[3], out b[3]);
                yRow0[x] = Luma(r[0], g[0], b[0]);
                yRow0[x + 1] = Luma(r[1], g[1], b[1]);
                yRow1[x] = Luma(r[2], g[2], b[2]);
                yRow1[x + 1] = Luma(r[3], g[3], b[3]);
                var ra = (r[0] + r[1] + r[2] + r[3] + 2) >> 2;
                var ga = (g[0] + g[1] + g[2] + g[3] + 2) >> 2;
                var ba = (b[0] + b[1] + b[2] + b[3] + 2) >> 2;
                uvRow[x] = Clamp(128 + (((UR * ra) + (UG * ga) + (UB * ba) + 32768) >> 16));
                uvRow[x + 1] = Clamp(128 + (((VR * ra) + (VG * ga) + (VB * ba) + 32768) >> 16));
            }
        }
    }

    /// <summary>Converts an NV12 image (with a row pitch and a chroma plane offset) to an opaque BGRA8 frame.</summary>
    /// <param name="nv12">The NV12 bytes.</param>
    /// <param name="pitch">The bytes per row of both planes.</param>
    /// <param name="chromaOffset">The offset of the interleaved UV plane.</param>
    /// <param name="width">The output width.</param>
    /// <param name="height">The output height.</param>
    /// <returns>The frame.</returns>
    public static ImageFrameBuffer ToBgra(ReadOnlySpan<byte> nv12, int pitch, int chromaOffset, int width, int height)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            var yRow = nv12.Slice(y * pitch, width);
            var uvRow = nv12.Slice(chromaOffset + (y / 2 * pitch), width + (width & 1));
            var target = frame.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var c = (yRow[x] - 16) * 76309;          // 255/219 × 2^16
                var d = uvRow[x & ~1] - 128;
                var e = uvRow[(x & ~1) + 1] - 128;
                target[(x * 4) + 2] = Clamp((c + (117489 * e) + 32768) >> 16);              // R = Y + 1.5748 × 255/224 × Cr
                target[(x * 4) + 1] = Clamp((c - (13975 * d) - (34925 * e) + 32768) >> 16); // G
                target[x * 4] = Clamp((c + (138438 * d) + 32768) >> 16);                    // B = Y + 1.8556 × 255/224 × Cb
                target[(x * 4) + 3] = 255;
            }
        }

        return frame;
    }

    private static void Read(ReadOnlySpan<byte> row, int x, bool straight, out int r, out int g, out int b)
    {
        var i = x * 4;
        b = row[i];
        g = row[i + 1];
        r = row[i + 2];
        if (straight)
        {
            var a = row[i + 3];
            r = ((r * a) + 127) / 255;
            g = ((g * a) + 127) / 255;
            b = ((b * a) + 127) / 255;
        }
    }

    private static byte Luma(int r, int g, int b) => Clamp(16 + (((YR * r) + (YG * g) + (YB * b) + 32768) >> 16));

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);
}
