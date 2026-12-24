using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export;

/// <summary>
/// Chooses the format the Export sheet starts with. Like macOS Preview, a document is first offered in its own format: a PDF
/// exports as PDF, a PNG as PNG. When its own format cannot be written, the first format of the list is used.
/// </summary>
public static class ExportFormatDefaults
{
    private static readonly Dictionary<string, string> ExtensionAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpeg"] = ".jpg",
        [".jpe"] = ".jpg",
        [".jfif"] = ".jpg",
        [".tif"] = ".tiff",
        [".jpf"] = ".jp2",
        [".jpx"] = ".jp2",
    };

    /// <summary>Returns the format a document is offered in first.</summary>
    /// <param name="formats">The formats the sheet lists, in display order.</param>
    /// <param name="kind">The document kind.</param>
    /// <param name="sourcePath">The document's file path or display name (only its extension is used), if any.</param>
    /// <returns>The document's own format when it is listed; otherwise the first format, or <see langword="null"/> for an empty list.</returns>
    public static ExportFormatInfo? ForDocument(IReadOnlyList<ExportFormatInfo> formats, DocumentKind kind, string? sourcePath)
    {
        ArgumentNullException.ThrowIfNull(formats);
        if (formats.Count == 0)
        {
            return null;
        }

        if (kind == DocumentKind.Pdf)
        {
            return formats.FirstOrDefault(f => f.IsPdf) ?? formats[0];
        }

        var extension = Normalize(Path.GetExtension(sourcePath ?? string.Empty));
        if (extension.Length > 0)
        {
            foreach (var format in formats)
            {
                if (string.Equals(Normalize(format.Extension), extension, StringComparison.OrdinalIgnoreCase))
                {
                    return format;
                }
            }
        }

        return formats[0];
    }

    private static string Normalize(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return string.Empty;
        }

        var dotted = extension.StartsWith('.') ? extension : "." + extension;
        return ExtensionAliases.TryGetValue(dotted, out var canonical) ? canonical : dotted.ToLowerInvariant();
    }
}
