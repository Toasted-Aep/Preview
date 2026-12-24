using System.Globalization;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// The Inspector "General Info" tab: name, kind, location, size and dates of the file, plus dimensions, resolution,
/// colour space, depth and alpha for images, and page count, page size and document info for PDFs.
/// </summary>
public sealed class GeneralInspectorSectionProvider : IInspectorSectionProvider
{
    private static readonly HashSet<string> PayloadCoveredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "General.FileName", "General.FileSize", "General.PixelWidth", "General.PixelHeight", "General.Dimensions",
        "General.Resolution", "General.ColorSpace", "General.BitDepth", "General.HasAlpha", "General.FrameCount",
    };

    private static readonly (string Key, string Label)[] PdfInfoKeys =
    [
        ("Pdf.Title", "Title"), ("Pdf.Author", "Author"), ("Pdf.Subject", "Subject"), ("Pdf.Keywords", "Keywords"),
        ("Pdf.Creator", "Content Creator"), ("Pdf.Producer", "Encoding Software"), ("Pdf.Version", "Version"),
        ("Pdf.CreationDate", "Created"), ("Pdf.ModDate", "Modified"),
    ];

    /// <summary>Label of the editable alt-text field of images (same label as the Keywords tab's description field).</summary>
    public const string AltTextLabel = KeywordsInspectorSectionProvider.AltTextLabel;

    /// <summary>Group of the alt-text field.</summary>
    public const string AccessibilityGroup = "Accessibility";

    /// <inheritdoc/>
    public InspectorTab Tab => InspectorTab.General;

    /// <inheritdoc/>
    public bool AppliesTo(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return true;
    }

    /// <inheritdoc/>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fields = new InspectorFieldBuilder();
        var metadata = document.Metadata;
        var file = TryGetFile(document.FilePath);

        fields.Add("Name", document.DisplayName);
        fields.Add("Kind", DescribeKind(document));
        if (document.FilePath is { } path)
        {
            fields.Add("Where", Path.GetDirectoryName(Path.GetFullPath(path)));
        }

        var size = file?.Length ?? (metadata.FileSizeBytes > 0 ? metadata.FileSizeBytes : (long?)null);
        fields.Add("Size", size is { } bytes ? InspectorFormat.FileSize(bytes) : "Not saved");
        if (file is not null)
        {
            fields.Add("Created", file.CreationTime.ToString("g", CultureInfo.CurrentCulture));
            fields.Add("Modified", file.LastWriteTime.ToString("g", CultureInfo.CurrentCulture));
        }

        switch (document.Payload)
        {
            case ImageDocState image:
                AddImage(fields, image, metadata);

                // M3 §5: the accessibility alt text (XMP Iptc4xmpCore:AltTextAccessibility), editable where it can be
                // written back losslessly; the host offers Generate next to it when the vision service can describe images.
                fields.Add(AltTextLabel, metadata.AltText, KeywordsInspectorSectionProvider.CanEdit(document), AccessibilityGroup);
                break;
            case PdfDocState pdf:
                AddPdf(fields, pdf, metadata, viewState ?? document.ViewState);
                break;
        }

        if (document.IsReadOnly)
        {
            fields.Add("Access", "Read only");
        }

        foreach (var entry in metadata.GetEntries(MetadataNamespace.General))
        {
            if (!PayloadCoveredKeys.Contains(entry.Key) && !fields.Contains(entry.DisplayName))
            {
                fields.Add(entry.DisplayName, entry.Value);
            }
        }

        return fields.Build();
    }

    private static void AddImage(InspectorFieldBuilder fields, ImageDocState image, DocumentMetadata metadata)
    {
        var width = image.PixelWidth > 0 ? image.PixelWidth : metadata.PixelWidth ?? 0;
        var height = image.PixelHeight > 0 ? image.PixelHeight : metadata.PixelHeight ?? 0;
        if (width > 0 && height > 0)
        {
            fields.Add("Dimensions", string.Create(CultureInfo.InvariantCulture, $"{width} × {height} pixels"));
        }

        var dpiX = AdjustSizeCalculator.SanitizeDpi(image.DpiX);
        var dpiY = AdjustSizeCalculator.SanitizeDpi(image.DpiY);
        fields.Add("Resolution", InspectorFormat.Dpi(dpiX, dpiY));
        if (width > 0 && height > 0)
        {
            fields.Add("Print Size", string.Create(CultureInfo.InvariantCulture, $"{width / dpiX:0.##} × {height / dpiY:0.##} in"));
        }

        var profileName = image.SourceProfile.Kind == ColorSpaceKind.Unknown ? metadata.ColorSpace : image.SourceProfile.Name;
        fields.Add("Color Space", profileName);
        fields.Add("Color Profile", image.SourceProfile.HasEmbeddedProfile ? "Embedded" : "None");
        if (image.Frames.Count > 0)
        {
            var bits = image.Frames[0].Format.BitsPerChannel();
            fields.Add("Depth", string.Create(CultureInfo.InvariantCulture, $"{bits} bits per channel") + (image.IsDepthReduced ? " (16 in the file)" : string.Empty));
        }
        else
        {
            fields.Add("Depth", metadata.Find("General.BitDepth")?.Value);
        }

        fields.Add("Alpha Channel", InspectorFormat.YesNo(image.SourceHasAlpha));
        if (image.Frames.Count > 1)
        {
            fields.Add("Frames", image.Frames.Count.ToString(CultureInfo.InvariantCulture));
        }

        if (image.IsHdrContent)
        {
            fields.Add("High Dynamic Range", string.Create(CultureInfo.InvariantCulture, $"Yes (peak headroom {image.PeakHeadroom:0.#}×)"));
        }
    }

    private static void AddPdf(InspectorFieldBuilder fields, PdfDocState pdf, DocumentMetadata metadata, DocumentViewState viewState)
    {
        var pageCount = pdf.PageCount > 0 ? pdf.PageCount : metadata.PageCount ?? 0;
        fields.Add("Pages", pageCount.ToString(CultureInfo.InvariantCulture));
        if (pdf.PageCount > 0)
        {
            var index = Math.Clamp(viewState.ActiveIndex, 0, pdf.PageCount - 1);
            var page = pdf.PageOrder[index];
            var geometry = pdf.GetEffectiveGeometry(page);
            fields.Add("Page Size", InspectorFormat.PageSize(geometry.DisplaySizePoints));
            if (geometry.Rotation != Core.Geometry.PageRotation.None)
            {
                fields.Add("Page Rotation", string.Create(CultureInfo.InvariantCulture, $"{(int)geometry.Rotation}°"));
            }
        }

        foreach (var (key, label) in PdfInfoKeys)
        {
            fields.Add(label, metadata.Find(key)?.Value);
        }

        fields.Add("Security", pdf.Security.IsEncrypted ? "Password protected" : "None");
    }

    private static string DescribeKind(PreviewDocument document)
        => document.Payload switch
        {
            ImageDocState { SourceFormatId: { Length: > 0 } id } => FormatDisplayName(id) + " image",
            ImageDocState => "Image",
            PdfDocState => "PDF document",
            _ => document.Kind == DocumentKind.Scene3D ? "3D scene" : document.Kind.ToString(),
        };

    private static string FormatDisplayName(string formatId)
        => formatId switch
        {
            WellKnownFormatIds.Jpeg => "JPEG",
            WellKnownFormatIds.Png => "PNG",
            WellKnownFormatIds.Tiff => "TIFF",
            WellKnownFormatIds.Gif => "GIF",
            WellKnownFormatIds.Bmp => "BMP",
            WellKnownFormatIds.Ico => "ICO",
            WellKnownFormatIds.Heic => "HEIC",
            WellKnownFormatIds.WebP => "WebP",
            WellKnownFormatIds.Jpeg2000 => "JPEG-2000",
            WellKnownFormatIds.OpenExr => "OpenEXR",
            WellKnownFormatIds.RadianceHdr => "Radiance HDR",
            WellKnownFormatIds.Psd => "Photoshop",
            WellKnownFormatIds.Tga => "TGA",
            WellKnownFormatIds.JpegXr => "JPEG XR",
            WellKnownFormatIds.Dds => "DDS",
            WellKnownFormatIds.Raw => "Camera RAW",
            _ => formatId.ToUpperInvariant(),
        };

    private static FileInfo? TryGetFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
