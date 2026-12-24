using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Vision.Tests.TestSupport;

/// <summary>Renders black text on white into an <see cref="ImageFrameBuffer"/> with GDI (a 32-bpp top-down DIB section).</summary>
internal static partial class TextRaster
{
    public static ImageFrameBuffer Render(int width, int height, IReadOnlyList<(int X, int Y, string Text)> runs, int fontPixels = 48, string face = "Arial")
    {
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        var dc = CreateCompatibleDC(0);
        var info = new BitmapInfoHeader
        {
            Size = 40, // sizeof(BITMAPINFOHEADER); the trailing field stands in for bmiColors[1]
            Width = width,
            Height = -height,
            Planes = 1,
            BitCount = 32,
        };
        var dib = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
        var font = CreateFontW(-fontPixels, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /* CLEARTYPE */, 0, face);
        try
        {
            var oldBitmap = SelectObject(dc, dib);
            var oldFont = SelectObject(dc, font);
            var stride = width * 4;
            var white = new byte[stride * height];
            Array.Fill(white, (byte)255);
            Marshal.Copy(white, 0, bits, white.Length);
            SetBkMode(dc, 1);
            SetTextColor(dc, 0);
            foreach (var (x, y, text) in runs)
            {
                TextOutW(dc, x, y, text, text.Length);
            }

            GdiFlush();
            var buffer = new byte[stride * height];
            Marshal.Copy(bits, buffer, 0, buffer.Length);
            for (var y = 0; y < height; y++)
            {
                var row = image.GetRow(y);
                buffer.AsSpan(y * stride, stride).CopyTo(row);
                for (var x = 0; x < width; x++)
                {
                    row[(x * 4) + 3] = 255;
                }
            }

            SelectObject(dc, oldFont);
            SelectObject(dc, oldBitmap);
        }
        finally
        {
            DeleteObject(font);
            DeleteObject(dib);
            DeleteDC(dc);
        }

        return image;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
        public uint Colors;
    }

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint hdc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);

    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TextOutW(nint hdc, int x, int y, string text, int length);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);
}
