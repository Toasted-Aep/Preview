using System.Globalization;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Bmp;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.FileType;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Heif;
using MetadataExtractor.Formats.Icc;
using MetadataExtractor.Formats.Ico;
using MetadataExtractor.Formats.Iptc;
using MetadataExtractor.Formats.Jfif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Photoshop;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.Tga;
using MetadataExtractor.Formats.WebP;
using MetadataExtractor.Formats.Xmp;
using PreviewClone.Core.Documents;
using PreviewClone.Metadata.Inspector;
using XmpCore;
using GeoLocation = PreviewClone.Core.Documents.GeoLocation;
using MeDirectory = MetadataExtractor.Directory;

namespace PreviewClone.Metadata.Reading;

/// <summary>Raw keyword / description / GPS sources of a file (used to build <see cref="DocumentMetadata"/> and to verify writes).</summary>
/// <param name="Metadata">The metadata shown by the Inspector.</param>
/// <param name="XmpKeywords">XMP <c>dc:subject</c> items in order.</param>
/// <param name="IptcKeywords">IPTC Keywords datasets in order.</param>
/// <param name="WindowsKeywords">EXIF XPKeywords items.</param>
/// <param name="XmpDescription">XMP <c>dc:description</c> (x-default), if any.</param>
/// <param name="ExifDescription">EXIF ImageDescription, if any.</param>
/// <param name="HasExifGps">Whether an EXIF GPS IFD with tags is present.</param>
/// <param name="HasXmpGps">Whether any XMP <c>exif:GPS*</c> property is present.</param>
internal sealed record MetadataSnapshot(
    DocumentMetadata Metadata,
    IReadOnlyList<string> XmpKeywords,
    IReadOnlyList<string> IptcKeywords,
    IReadOnlyList<string> WindowsKeywords,
    string? XmpDescription,
    string? ExifDescription,
    bool HasExifGps,
    bool HasXmpGps)
{
    /// <summary>Gets the XMP <c>Iptc4xmpCore:AltTextAccessibility</c> (x-default), if any.</summary>
    public string? XmpAltText { get; init; }
}

/// <summary>Builds <see cref="DocumentMetadata"/> from MetadataExtractor directories (images).</summary>
internal static class ImageMetadataParser
{
    /// <summary>Reads a file. Unknown formats yield the general file facts only.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public static MetadataSnapshot Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The file does not exist.", path);
        }

        IReadOnlyList<MeDirectory> directories;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920);
        try
        {
            directories = ImageMetadataReader.ReadMetadata(stream, info.Name);
        }
        catch (Exception ex) when (ex is ImageProcessingException or InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            // Truncated or malformed content ("End of data reached", bad offsets): report the general file facts only.
            directories = [];
        }

        return Build(info, directories);
    }

    internal static MetadataSnapshot Build(FileInfo file, IReadOnlyList<MeDirectory> directories)
    {
        var metadata = new DocumentMetadata { FileSizeBytes = file.Length };
        var entries = new EntryBuilder(metadata);
        var facts = ImageFacts.From(directories);

        metadata.PixelWidth = facts.Width;
        metadata.PixelHeight = facts.Height;
        metadata.PageCount = facts.FrameCount;
        metadata.ColorSpace = facts.ColorSpace;

        entries.Add(MetadataNamespace.General, "FileName", "Name", file.Name);
        var fileType = directories.OfType<FileTypeDirectory>().FirstOrDefault();
        if (fileType is not null)
        {
            entries.Add(MetadataNamespace.General, "Kind", "Kind", fileType.GetDescription(FileTypeDirectory.TagDetectedFileTypeLongName) ?? fileType.GetDescription(FileTypeDirectory.TagDetectedFileTypeName));
            entries.Add(MetadataNamespace.General, "MimeType", "MIME Type", fileType.GetDescription(FileTypeDirectory.TagDetectedFileMimeType));
        }

        entries.Add(MetadataNamespace.General, "FileSize", "Size", InspectorFormat.FileSize(file.Length));
        if (facts.Width is { } w && facts.Height is { } h)
        {
            entries.Add(MetadataNamespace.General, "Dimensions", "Dimensions", string.Create(CultureInfo.InvariantCulture, $"{w} × {h} pixels"));
            entries.Add(MetadataNamespace.General, "PixelWidth", "Width", w.ToString(CultureInfo.InvariantCulture));
            entries.Add(MetadataNamespace.General, "PixelHeight", "Height", h.ToString(CultureInfo.InvariantCulture));
        }

        if (facts.DpiX is { } dx && facts.DpiY is { } dy)
        {
            entries.Add(MetadataNamespace.General, "Resolution", "Resolution", InspectorFormat.Dpi(dx, dy));
        }

        entries.Add(MetadataNamespace.General, "ColorSpace", "Color Space", facts.ColorSpace);
        entries.Add(MetadataNamespace.General, "ColorModel", "Color Model", facts.ColorModel);
        if (facts.BitsPerChannel is { } bits)
        {
            entries.Add(MetadataNamespace.General, "BitDepth", "Depth", string.Create(CultureInfo.InvariantCulture, $"{bits} bits per channel"));
        }

        if (facts.HasAlpha is { } alpha)
        {
            entries.Add(MetadataNamespace.General, "HasAlpha", "Alpha Channel", alpha ? "Yes" : "No");
        }

        if (facts.FrameCount is > 1)
        {
            entries.Add(MetadataNamespace.General, "FrameCount", "Frames", facts.FrameCount.Value.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var directory in directories)
        {
            var ns = GetNamespace(directory);
            if (ns is null)
            {
                continue;
            }

            if (directory is XmpDirectory xmpDirectory)
            {
                AddXmpEntries(entries, xmpDirectory);
                continue;
            }

            foreach (var tag in directory.Tags)
            {
                if (!tag.HasName || IsBinaryNoise(directory, tag))
                {
                    continue;
                }

                entries.Add(ns.Value, Sanitize(tag.Name), tag.Name, tag.Description);
            }
        }

        // Location.
        var gps = directories.OfType<GpsDirectory>().FirstOrDefault();
        var hasExifGps = directories.OfType<GpsDirectory>().Any(d => d.TagCount > 0);
        if (gps is not null && gps.TryGetGeoLocation(out var location))
        {
            double? altitude = null;
            if (gps.TryGetRational(GpsDirectory.TagAltitude, out var alt))
            {
                var below = gps.TryGetByte(GpsDirectory.TagAltitudeRef, out var altRef) && altRef == 1;
                altitude = below ? -alt.ToDouble() : alt.ToDouble();
            }

            var geo = new GeoLocation(location.Latitude, location.Longitude, altitude);
            if (geo.IsValid)
            {
                metadata.Location = geo;
            }
        }

        // Keywords and description.
        var xmp = directories.OfType<XmpDirectory>().Select(d => d.XmpMeta).FirstOrDefault(m => m is not null);
        var xmpKeywords = ReadXmpArray(xmp, XmpConstants.NsDC, "subject");
        var iptc = directories.OfType<IptcDirectory>().FirstOrDefault();
        var iptcKeywords = iptc?.GetStringArray(IptcDirectory.TagKeywords)?.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToArray() ?? [];
        var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
        var windowsKeywords = (ifd0?.GetDescription(ExifDirectoryBase.TagWinKeywords) ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var keyword in xmpKeywords.Concat(iptcKeywords).Concat(windowsKeywords).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            metadata.Keywords.Add(keyword);
        }

        var xmpDescription = ReadLocalized(xmp, XmpConstants.NsDC, "description");
        var exifDescription = NullIfBlank(ifd0?.GetString(ExifDirectoryBase.TagImageDescription, Encoding.UTF8));
        var xmpAltText = XmpAltText.Read(xmp);

        // The accessibility property wins; files written before it existed fall back to their description/caption.
        metadata.AltText = xmpAltText ?? xmpDescription ?? exifDescription ?? NullIfBlank(iptc?.GetString(IptcDirectory.TagCaption));

        var hasXmpGps = xmp is not null && XmpGpsPresent(xmp);
        return new MetadataSnapshot(metadata, xmpKeywords, iptcKeywords, windowsKeywords, xmpDescription, exifDescription, hasExifGps, hasXmpGps)
        {
            XmpAltText = xmpAltText,
        };
    }

    private static bool XmpGpsPresent(IXmpMeta xmp)
    {
        foreach (var name in Writing.XmpGpsProperties.Names)
        {
            if (xmp.DoesPropertyExist(XmpConstants.NsExif, name))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ReadXmpArray(IXmpMeta? xmp, string ns, string name)
    {
        if (xmp is null || !xmp.DoesPropertyExist(ns, name))
        {
            return [];
        }

        try
        {
            var count = xmp.CountArrayItems(ns, name);
            var result = new List<string>(count);
            for (var i = 1; i <= count; i++)
            {
                var value = xmp.GetArrayItem(ns, name, i)?.Value;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    result.Add(value.Trim());
                }
            }

            return result;
        }
        catch (XmpException)
        {
            // dc:subject written as a simple property by a non-conforming writer.
            var single = xmp.GetPropertyString(ns, name);
            return string.IsNullOrWhiteSpace(single) ? [] : [single.Trim()];
        }
    }

    private static string? ReadLocalized(IXmpMeta? xmp, string ns, string name)
    {
        if (xmp is null || !xmp.DoesPropertyExist(ns, name))
        {
            return null;
        }

        try
        {
            return NullIfBlank(xmp.GetLocalizedText(ns, name, null, "x-default")?.Value);
        }
        catch (XmpException)
        {
            return NullIfBlank(xmp.GetPropertyString(ns, name));
        }
    }

    private static void AddXmpEntries(EntryBuilder entries, XmpDirectory directory)
    {
        if (directory.XmpMeta is not { } meta)
        {
            return;
        }

        foreach (var property in meta.Properties)
        {
            if (string.IsNullOrEmpty(property.Path) || string.IsNullOrWhiteSpace(property.Value) || property.Options.IsQualifier)
            {
                continue;
            }

            entries.Add(MetadataNamespace.Xmp, property.Path, HumanizeXmpPath(property.Path), property.Value);
        }
    }

    private static MetadataNamespace? GetNamespace(MeDirectory directory)
        => directory switch
        {
            ExifIfd0Directory => MetadataNamespace.Tiff,
            ExifSubIfdDirectory or ExifInteropDirectory => MetadataNamespace.Exif,
            GpsDirectory => MetadataNamespace.Gps,
            IptcDirectory => MetadataNamespace.Iptc,
            XmpDirectory => MetadataNamespace.Xmp,
            IccDirectory => MetadataNamespace.Icc,
            JpegCommentDirectory => MetadataNamespace.General,
            _ => null,
        };

    private static bool IsBinaryNoise(MeDirectory directory, Tag tag)
    {
        var description = tag.Description;
        if (description is null)
        {
            return true;
        }

        // Undecoded binary blobs ("[1234 values]", "(1234 bytes binary data)") are not useful to users.
        return description.Length > 512
            || (description.StartsWith('[') && description.EndsWith(" values]", StringComparison.Ordinal))
            || description.EndsWith("bytes binary data)", StringComparison.Ordinal);
    }

    internal static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }

        return sb.Length == 0 ? "Unknown" : sb.ToString();
    }

    internal static string HumanizeXmpPath(string path)
    {
        // "dc:subject[2]" → "Subject 2", "exif:GPSLatitude" → "GPS Latitude", "xmp:CreateDate" → "Create Date".
        var local = path;
        var slash = local.LastIndexOf('/');
        if (slash >= 0)
        {
            local = local[(slash + 1)..];
        }

        var colon = local.IndexOf(':');
        if (colon >= 0)
        {
            local = local[(colon + 1)..];
        }

        string? index = null;
        var bracket = local.IndexOf('[');
        if (bracket >= 0)
        {
            index = local[(bracket + 1)..].TrimEnd(']');
            local = local[..bracket];
        }

        var sb = new StringBuilder();
        for (var i = 0; i < local.Length; i++)
        {
            var c = local[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(local[i - 1]) || (i + 1 < local.Length && char.IsLower(local[i + 1]) && char.IsUpper(local[i - 1]))))
            {
                sb.Append(' ');
            }

            sb.Append(i == 0 ? char.ToUpperInvariant(c) : c);
        }

        if (index is not null && !index.StartsWith('@') && !index.StartsWith('?'))
        {
            sb.Append(' ').Append(index);
        }

        return sb.ToString();
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('\0');

    /// <summary>Adds entries with unique keys.</summary>
    private sealed class EntryBuilder(DocumentMetadata metadata)
    {
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void Add(MetadataNamespace ns, string key, string displayName, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var baseKey = $"{ns}.{key}";
            var unique = baseKey;
            for (var n = 2; !_keys.Add(unique); n++)
            {
                unique = string.Create(CultureInfo.InvariantCulture, $"{baseKey}#{n}");
            }

            metadata.Entries.Add(new MetadataEntry(ns, unique, displayName, value.Trim(), false));
        }
    }

    /// <summary>Format-independent image facts gathered from the format-specific directories.</summary>
    private sealed record ImageFacts(int? Width, int? Height, double? DpiX, double? DpiY, int? BitsPerChannel, string? ColorModel, string? ColorSpace, bool? HasAlpha, int? FrameCount)
    {
        public static ImageFacts From(IReadOnlyList<MeDirectory> directories)
        {
            int? width = null, height = null, bits = null, frames = null;
            double? dpiX = null, dpiY = null;
            string? model = null;
            bool? alpha = null;

            foreach (var d in directories)
            {
                switch (d)
                {
                    case JpegDirectory j:
                        width ??= TryInt(j, JpegDirectory.TagImageWidth);
                        height ??= TryInt(j, JpegDirectory.TagImageHeight);
                        bits ??= TryInt(j, JpegDirectory.TagDataPrecision);
                        model ??= TryInt(j, JpegDirectory.TagNumberOfComponents) switch { 1 => "Gray", 3 => "RGB", 4 => "CMYK", _ => null };
                        alpha ??= false;
                        frames ??= 1;
                        break;
                    case PngDirectory p when p.ContainsTag(PngDirectory.TagImageWidth):
                        width ??= TryInt(p, PngDirectory.TagImageWidth);
                        height ??= TryInt(p, PngDirectory.TagImageHeight);
                        bits ??= TryInt(p, PngDirectory.TagBitsPerSample);
                        var colorType = TryInt(p, PngDirectory.TagColorType);
                        model ??= colorType switch { 0 => "Gray", 2 => "RGB", 3 => "Indexed", 4 => "Gray", 6 => "RGB", _ => null };
                        alpha ??= colorType is 4 or 6;
                        frames ??= 1;
                        break;
                    case PngDirectory p when p.ContainsTag(PngDirectory.TagPixelsPerUnitX) && dpiX is null:
                        if (TryInt(p, PngDirectory.TagUnitSpecifier) == 1)
                        {
                            dpiX = TryDouble(p, PngDirectory.TagPixelsPerUnitX) * 0.0254;
                            dpiY = TryDouble(p, PngDirectory.TagPixelsPerUnitY) * 0.0254;
                        }

                        break;
                    case GifHeaderDirectory g:
                        width ??= TryInt(g, GifHeaderDirectory.TagImageWidth);
                        height ??= TryInt(g, GifHeaderDirectory.TagImageHeight);
                        bits ??= TryInt(g, GifHeaderDirectory.TagBitsPerPixel);
                        model ??= "Indexed";
                        break;
                    case BmpHeaderDirectory b:
                        width ??= TryInt(b, BmpHeaderDirectory.TagImageWidth);
                        height ??= Math.Abs(TryInt(b, BmpHeaderDirectory.TagImageHeight) ?? 0) is var bh and > 0 ? bh : null;
                        var bpp = TryInt(b, BmpHeaderDirectory.TagBitsPerPixel);
                        bits ??= bpp is >= 24 ? 8 : bpp;
                        alpha ??= bpp == 32 && b.ContainsTag(BmpHeaderDirectory.TagAlphaMask);
                        if (dpiX is null && TryDouble(b, BmpHeaderDirectory.TagXPixelsPerMeter) is > 0 and var xm)
                        {
                            dpiX = xm * 0.0254;
                            dpiY = (TryDouble(b, BmpHeaderDirectory.TagYPixelsPerMeter) ?? xm) * 0.0254;
                        }

                        break;
                    case WebPDirectory wp:
                        width ??= TryInt(wp, WebPDirectory.TagImageWidth);
                        height ??= TryInt(wp, WebPDirectory.TagImageHeight);
                        alpha ??= wp.TryGetBoolean(WebPDirectory.TagHasAlpha, out var hasAlpha) ? hasAlpha : null;
                        bits ??= 8;
                        break;
                    case HeicImagePropertiesDirectory hp when hp.ContainsTag(HeicImagePropertiesDirectory.TagImageWidth):
                        width ??= TryInt(hp, HeicImagePropertiesDirectory.TagImageWidth);
                        height ??= TryInt(hp, HeicImagePropertiesDirectory.TagImageHeight);
                        break;
                    case HeicImagePropertiesDirectory hp when hp.ContainsTag(HeicImagePropertiesDirectory.TagBitDepthLuma):
                        bits ??= TryInt(hp, HeicImagePropertiesDirectory.TagBitDepthLuma);
                        break;
                    case PsdHeaderDirectory psd:
                        width ??= TryInt(psd, PsdHeaderDirectory.TagImageWidth);
                        height ??= TryInt(psd, PsdHeaderDirectory.TagImageHeight);
                        bits ??= TryInt(psd, PsdHeaderDirectory.TagBitsPerChannel);
                        break;
                    case IcoDirectory ico:
                        width ??= TryInt(ico, IcoDirectory.TagImageWidth);
                        height ??= TryInt(ico, IcoDirectory.TagImageHeight);
                        break;
                    case TgaHeaderDirectory tga:
                        width ??= TryInt(tga, TgaHeaderDirectory.TagImageWidth);
                        height ??= TryInt(tga, TgaHeaderDirectory.TagImageHeight);
                        break;
                }
            }

            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null)
            {
                width ??= TryInt(ifd0, ExifDirectoryBase.TagImageWidth);
                height ??= TryInt(ifd0, ExifDirectoryBase.TagImageHeight);
                if (bits is null && ifd0.ContainsTag(ExifDirectoryBase.TagBitsPerSample))
                {
                    var samples = ifd0.GetObject(ExifDirectoryBase.TagBitsPerSample);
                    bits = samples switch
                    {
                        ushort[] u when u.Length > 0 => u[0],
                        int[] i when i.Length > 0 => i[0],
                        _ => TryInt(ifd0, ExifDirectoryBase.TagBitsPerSample),
                    };
                }

                if (model is null)
                {
                    model = TryInt(ifd0, ExifDirectoryBase.TagPhotometricInterpretation) switch
                    {
                        0 or 1 => "Gray",
                        2 or 6 => "RGB",
                        3 => "Indexed",
                        5 => "CMYK",
                        8 => "Lab",
                        _ => null,
                    };
                }

                if (alpha is null && ifd0.ContainsTag(ExifDirectoryBase.TagExtraSamples))
                {
                    alpha = true;
                }

                if (dpiX is null && ifd0.TryGetRational(ExifDirectoryBase.TagXResolution, out var rx) && rx.ToDouble() > 0)
                {
                    var ry = ifd0.TryGetRational(ExifDirectoryBase.TagYResolution, out var ryv) && ryv.ToDouble() > 0 ? ryv.ToDouble() : rx.ToDouble();
                    var unit = TryInt(ifd0, ExifDirectoryBase.TagResolutionUnit) ?? 2;
                    var factor = unit == 3 ? 2.54 : 1.0;
                    if (unit is 2 or 3)
                    {
                        dpiX = rx.ToDouble() * factor;
                        dpiY = ry * factor;
                    }
                }

                if (frames is null)
                {
                    frames = 1 + directories.OfType<ExifImageDirectory>().Count();
                }
            }

            var jfif = directories.OfType<JfifDirectory>().FirstOrDefault();
            if (dpiX is null && jfif is not null && TryDouble(jfif, JfifDirectory.TagResX) is > 0 and var jx)
            {
                var jy = TryDouble(jfif, JfifDirectory.TagResY) ?? jx;
                var units = TryInt(jfif, JfifDirectory.TagUnits);
                if (units is 1 or 2)
                {
                    var factor = units == 2 ? 2.54 : 1.0;
                    dpiX = jx * factor;
                    dpiY = jy * factor;
                }
            }

            var gifFrames = directories.OfType<GifImageDirectory>().Count();
            if (gifFrames > 0)
            {
                frames = gifFrames;
            }

            var sub = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (sub is not null)
            {
                width ??= TryInt(sub, ExifDirectoryBase.TagExifImageWidth);
                height ??= TryInt(sub, ExifDirectoryBase.TagExifImageHeight);
            }

            var icc = directories.OfType<IccDirectory>().FirstOrDefault();
            var colorSpace = NullIfBlank(icc?.GetDescription(IccDirectory.TagTagDesc))
                ?? (sub is not null && TryInt(sub, ExifDirectoryBase.TagColorSpace) == 1 ? "sRGB IEC61966-2.1" : null)
                ?? model;

            return new ImageFacts(width, height, dpiX, dpiY, bits, model, colorSpace, alpha, frames);
        }

        private static int? TryInt(MeDirectory d, int tag) => d.TryGetInt32(tag, out var v) ? v : null;

        private static double? TryDouble(MeDirectory d, int tag) => d.TryGetDouble(tag, out var v) ? v : null;
    }
}
