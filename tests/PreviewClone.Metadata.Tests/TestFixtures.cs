using System.Text;
using ImageMagick;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Metadata.Tests;

/// <summary>A temporary directory deleted on dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PreviewCloneMetadataTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Generates image fixtures with EXIF / GPS / IPTC / XMP metadata through Magick.NET.</summary>
internal static class TestFixtures
{
    public const double Latitude = 37.7749;
    public const double Longitude = -122.4194;

    public static string CreateImage(
        string path,
        MagickFormat format,
        bool withGps = true,
        IReadOnlyList<string>? iptcKeywords = null,
        IReadOnlyList<string>? xmpKeywords = null,
        string? xmpDescription = null,
        bool xmpGps = false)
    {
        const uint width = 64, height = 48;
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * (int)width) + x) * 3;
                pixels[i] = (byte)(x * 4);
                pixels[i + 1] = (byte)(y * 5);
                pixels[i + 2] = (byte)((x ^ y) * 3);
            }
        }

        using var image = new MagickImage(MagickColors.White, width, height);
        image.ImportPixels(pixels, new PixelImportSettings(width, height, StorageType.Char, PixelMapping.RGB));
        image.Density = new Density(300, 300, DensityUnit.PixelsPerInch);

        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "PreviewCloneCam");
        exif.SetValue(ExifTag.Model, "Fixture 1");
        if (withGps)
        {
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLatitude, Dms(Latitude));
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            exif.SetValue(ExifTag.GPSLongitude, Dms(Math.Abs(Longitude)));
        }

        image.SetProfile(exif);

        if (iptcKeywords is { Count: > 0 })
        {
            var iptc = new IptcProfile();
            foreach (var keyword in iptcKeywords)
            {
                iptc.SetValue(IptcTag.Keyword, keyword);
            }

            image.SetProfile(iptc);
        }

        if (xmpKeywords is { Count: > 0 } || xmpDescription is not null || xmpGps)
        {
            image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(Xmp(xmpKeywords ?? [], xmpDescription, xmpGps))));
        }

        if (format == MagickFormat.Jpeg)
        {
            image.Quality = 90;
        }

        image.Write(path, format);
        return path;
    }

    /// <summary>Decodes an image to packed RGBA8 bytes (Magick.NET, independent of WIC).</summary>
    public static byte[] DecodePixels(string path)
    {
        using var image = new MagickImage(path);
        using var pixels = image.GetPixels();
        return pixels.ToByteArray(0, 0, image.Width, image.Height, PixelMapping.RGBA)!;
    }

    public static string Xmp(IReadOnlyList<string> keywords, string? description, bool gps)
    {
        var sb = new StringBuilder();
        sb.Append("<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>");
        sb.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">");
        sb.Append("<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:exif=\"http://ns.adobe.com/exif/1.0/\"");
        if (gps)
        {
            sb.Append(" exif:GPSLatitude=\"37,46.494N\" exif:GPSLongitude=\"122,25.164W\"");
        }

        sb.Append('>');
        if (keywords.Count > 0)
        {
            sb.Append("<dc:subject><rdf:Bag>");
            foreach (var k in keywords)
            {
                sb.Append("<rdf:li>").Append(System.Security.SecurityElement.Escape(k)).Append("</rdf:li>");
            }

            sb.Append("</rdf:Bag></dc:subject>");
        }

        if (description is not null)
        {
            sb.Append("<dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">")
              .Append(System.Security.SecurityElement.Escape(description))
              .Append("</rdf:li></rdf:Alt></dc:description>");
        }

        sb.Append("</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>");
        return sb.ToString();
    }

    /// <summary>Writes a small, valid, uncompressed PDF with a document information dictionary.</summary>
    public static string CreatePdf(string path, string title, string author, string keywords)
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            $"<< /Title ({title}) /Author ({author}) /Keywords ({keywords}) /CreationDate (D:20240102030405Z) >>",
        };

        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.Latin1.GetByteCount(sb.ToString()));
            sb.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }

        var xref = Encoding.Latin1.GetByteCount(sb.ToString());
        sb.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            sb.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        sb.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R /Info 4 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(sb.ToString()));
        return path;
    }

    public static PreviewDocument CreateImageDocument(string? path, int width = 600, int height = 300, double dpi = 300)
    {
        var state = new ImageDocState([ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied, dpi, dpi)])
        {
            SourceFormatId = "jpeg",
            DpiX = dpi,
            DpiY = dpi,
        };
        return new PreviewDocument(state, path);
    }

    public static PreviewDocument CreatePdfDocument(int pages = 2, PdfSecurityInfo? security = null)
    {
        var state = new PdfDocState(Enumerable.Range(0, pages).Select(i => PdfPageRef.Create(i, PdfPageGeometry.Letter)));
        if (security is not null)
        {
            state.Security = security;
        }

        return new PreviewDocument(state, "C:\\docs\\sample.pdf");
    }

    private static Rational[] Dms(double value)
    {
        var degrees = Math.Floor(value);
        var minutes = Math.Floor((value - degrees) * 60);
        var seconds = (((value - degrees) * 60) - minutes) * 60;
        return [new Rational((uint)degrees, 1), new Rational((uint)minutes, 1), new Rational((uint)Math.Round(seconds * 1000), 1000)];
    }
}
