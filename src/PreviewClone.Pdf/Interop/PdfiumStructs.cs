using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Interop;

// Blittable mirrors of the PDFium public structs (headers shipped in bblanchon.PDFium.Win32 160.0.8179,
// build/native/include/pdfium). Field order and types follow the headers exactly; "unsigned long" is 32-bit on Windows.

/// <summary><c>FS_MATRIX</c> (fpdfview.h): a PDF transformation matrix [a b c d e f].</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FsMatrix
{
    public float A;
    public float B;
    public float C;
    public float D;
    public float E;
    public float F;

    public FsMatrix(float a, float b, float c, float d, float e, float f)
    {
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
    }
}

/// <summary><c>FS_RECTF</c> (fpdfview.h). In page space <c>top</c> is the larger y value.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FsRectF
{
    public float Left;
    public float Top;
    public float Right;
    public float Bottom;

    public FsRectF(float left, float top, float right, float bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }
}

/// <summary><c>FS_SIZEF</c> (fpdfview.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FsSizeF
{
    public float Width;
    public float Height;
}

/// <summary><c>FS_POINTF</c> (fpdfview.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FsPointF
{
    public float X;
    public float Y;

    public FsPointF(float x, float y)
    {
        X = x;
        Y = y;
    }
}

/// <summary><c>FS_QUADPOINTSF</c> (fpdfview.h): the four corners of a text markup quad.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FsQuadPointsF
{
    public float X1;
    public float Y1;
    public float X2;
    public float Y2;
    public float X3;
    public float Y3;
    public float X4;
    public float Y4;
}

/// <summary>
/// <c>FPDF_LIBRARY_CONFIG</c> (fpdfview.h) up to interface version 2 (the stable level). Later experimental fields are
/// not declared; PDFium only reads the fields of the declared <see cref="Version"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FpdfLibraryConfig
{
    public int Version;
    public byte** UserFontPaths;
    public void* Isolate;
    public uint V8EmbedderSlot;
}

/// <summary>
/// <c>FPDF_FILEWRITE</c> (fpdf_save.h). The callback pointer has the default C calling convention (it is declared
/// without <c>FPDF_CALLCONV</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FpdfFileWrite
{
    public int Version;
    public delegate* unmanaged[Cdecl]<FpdfFileWrite*, void*, uint, int> WriteBlock;
}

/// <summary><c>FPDF_IMAGEOBJ_METADATA</c> (fpdf_edit.h): an image object's size, resolution, depth and colour space.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FpdfImageObjMetadata
{
    public uint Width;
    public uint Height;
    public float HorizontalDpi;
    public float VerticalDpi;
    public uint BitsPerPixel;
    public int Colorspace;
    public int MarkedContentId;
}
