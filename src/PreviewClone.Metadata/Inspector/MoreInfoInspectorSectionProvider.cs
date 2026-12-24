using System.Globalization;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// The Inspector "More Info" tab: grouped EXIF / TIFF / IPTC / GPS / XMP / ICC entries, the decoded coordinates with
/// the availability of one-click Remove Location Info, and for PDFs the document information plus security and
/// permissions (from <see cref="PdfDocState.Security"/>).
/// </summary>
public sealed class MoreInfoInspectorSectionProvider : IInspectorSectionProvider
{
    /// <summary>Group name of the EXIF entries.</summary>
    public const string ExifGroup = "EXIF";

    /// <summary>Group name of the TIFF (IFD0) entries.</summary>
    public const string TiffGroup = "TIFF";

    /// <summary>Group name of the IPTC entries.</summary>
    public const string IptcGroup = "IPTC";

    /// <summary>Group name of the GPS entries and the location.</summary>
    public const string GpsGroup = "GPS";

    /// <summary>Group name of the XMP entries.</summary>
    public const string XmpGroup = "XMP";

    /// <summary>Group name of the ICC profile entries.</summary>
    public const string IccGroup = "ICC Profile";

    /// <summary>Group name of the PDF document information.</summary>
    public const string PdfGroup = "Document";

    /// <summary>Group name of the PDF security and permissions.</summary>
    public const string SecurityGroup = "Security";

    /// <summary>
    /// Label of the Remove Location Info action row. Its <see cref="InspectorField.IsEditable"/> is <see langword="true"/>
    /// when the action is available (see <see cref="CanRemoveLocation"/>); the App wires it to
    /// <see cref="IMetadataService.RemoveLocationAsync"/>.
    /// </summary>
    public const string RemoveLocationLabel = "Remove Location Info";

    private static readonly (MetadataNamespace Namespace, string Group)[] ImageGroups =
    [
        (MetadataNamespace.Exif, ExifGroup), (MetadataNamespace.Tiff, TiffGroup), (MetadataNamespace.Iptc, IptcGroup),
        (MetadataNamespace.Gps, GpsGroup), (MetadataNamespace.Xmp, XmpGroup), (MetadataNamespace.Icc, IccGroup),
    ];

    private static readonly (PdfPermissions Permission, string Label)[] PermissionLabels =
    [
        (PdfPermissions.Print, "Printing"), (PdfPermissions.PrintHighQuality, "High-Quality Printing"),
        (PdfPermissions.Copy, "Content Copying"), (PdfPermissions.ExtractForAccessibility, "Content Accessibility"),
        (PdfPermissions.Annotate, "Commenting"), (PdfPermissions.FillForms, "Form Filling"),
        (PdfPermissions.Assemble, "Document Assembly"), (PdfPermissions.Modify, "Document Changes"),
    ];

    /// <inheritdoc/>
    public InspectorTab Tab => InspectorTab.MoreInfo;

    /// <summary>Returns whether location information can be removed from the document's file right now.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for a writable JPEG/TIFF/PNG image that carries a location.</returns>
    public static bool CanRemoveLocation(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind == DocumentKind.Image
               && !document.IsReadOnly
               && HasLocation(document.Metadata)
               && MetadataService.CanWrite(document.FilePath);
    }

    /// <inheritdoc/>
    public bool AppliesTo(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind is DocumentKind.Image or DocumentKind.Pdf;
    }

    /// <inheritdoc/>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fields = new InspectorFieldBuilder();
        if (document.Payload is PdfDocState pdf)
        {
            BuildPdf(fields, pdf, document.Metadata);
        }
        else
        {
            BuildImage(fields, document);
        }

        return fields.Build();
    }

    private static void BuildImage(InspectorFieldBuilder fields, PreviewDocument document)
    {
        var metadata = document.Metadata;
        foreach (var (ns, group) in ImageGroups)
        {
            if (ns == MetadataNamespace.Gps)
            {
                AddLocation(fields, document);
            }

            foreach (var entry in metadata.GetEntries(ns))
            {
                fields.Add(entry.DisplayName, entry.Value, group);
            }
        }
    }

    private static void AddLocation(InspectorFieldBuilder fields, PreviewDocument document)
    {
        var metadata = document.Metadata;
        if (!HasLocation(metadata))
        {
            return;
        }

        if (metadata.Location is { } location)
        {
            fields.Add("Latitude", FormatCoordinate(location.Latitude, 'N', 'S'), GpsGroup);
            fields.Add("Longitude", FormatCoordinate(location.Longitude, 'E', 'W'), GpsGroup);
            if (location.Altitude is { } altitude)
            {
                fields.Add("Altitude", string.Create(CultureInfo.InvariantCulture, $"{altitude:0.#} m"), GpsGroup);
            }

            fields.Add("Coordinates", location.ToString(), GpsGroup);
        }

        var canRemove = CanRemoveLocation(document);
        fields.Add(RemoveLocationLabel, canRemove ? "Available" : "Not available for this file", canRemove, GpsGroup);
    }

    private static void BuildPdf(InspectorFieldBuilder fields, PdfDocState pdf, DocumentMetadata metadata)
    {
        foreach (var entry in metadata.GetEntries(MetadataNamespace.Pdf))
        {
            if (entry.Key != "Pdf.Encrypted")
            {
                fields.Add(entry.DisplayName, entry.Value, PdfGroup);
            }
        }

        var security = pdf.Security;
        fields.Add("Encrypted", InspectorFormat.YesNo(security.IsEncrypted), SecurityGroup);
        if (security.IsEncrypted)
        {
            fields.Add("Encryption Method", security.EncryptionMethod ?? "Standard", SecurityGroup);
        }

        fields.Add("Requires Password to Open", InspectorFormat.YesNo(security.HasOpenPassword), SecurityGroup);
        fields.Add("Owner Password", InspectorFormat.YesNo(security.HasOwnerPassword), SecurityGroup);
        foreach (var (permission, label) in PermissionLabels)
        {
            fields.Add(label, security.Allows(permission) ? "Allowed" : "Not Allowed", SecurityGroup);
        }

        foreach (var entry in metadata.GetEntries(MetadataNamespace.Xmp))
        {
            fields.Add(entry.DisplayName, entry.Value, XmpGroup);
        }
    }

    private static bool HasLocation(DocumentMetadata metadata)
        => metadata.Location is not null || metadata.Entries.Any(e => e.Namespace == MetadataNamespace.Gps);

    /// <summary>Formats a decimal coordinate as degrees/minutes/seconds ("37° 46′ 29.64″ N").</summary>
    internal static string FormatCoordinate(double value, char positive, char negative)
    {
        var hemisphere = value >= 0 ? positive : negative;
        var abs = Math.Abs(value);
        var degrees = Math.Floor(abs);
        var minutesFull = (abs - degrees) * 60;
        var minutes = Math.Floor(minutesFull);
        var seconds = (minutesFull - minutes) * 60;
        if (seconds >= 59.995)
        {
            seconds = 0;
            minutes++;
        }

        if (minutes >= 60)
        {
            minutes = 0;
            degrees++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{degrees:0}° {minutes:0}′ {seconds:0.00}″ {hemisphere}");
    }
}
