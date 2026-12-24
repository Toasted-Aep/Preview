using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// The Inspector "Keywords" tab: one row per keyword (XMP <c>dc:subject</c> / IPTC / PDF Keywords), the alt-text
/// description, and whether the keywords are mirrored into Windows Search (<c>System.Keywords</c>).
/// </summary>
public sealed class KeywordsInspectorSectionProvider : IInspectorSectionProvider
{
    /// <summary>Group of the keyword rows.</summary>
    public const string KeywordsGroup = "Keywords";

    /// <summary>Group of the description (alt text) row.</summary>
    public const string DescriptionGroup = "Description";

    /// <summary>Group of the Windows Search status row.</summary>
    public const string SearchGroup = "Windows Search";

    /// <summary>Label of each keyword row.</summary>
    public const string KeywordLabel = "Keyword";

    /// <summary>Label of the alt-text row.</summary>
    public const string AltTextLabel = "Alt Text";

    private readonly IWindowsSearchKeywordService? _search;

    /// <summary>Initializes a new instance of the <see cref="KeywordsInspectorSectionProvider"/> class.</summary>
    /// <param name="search">Optional Windows Search keyword service used to report sync availability.</param>
    public KeywordsInspectorSectionProvider(IWindowsSearchKeywordService? search = null)
    {
        _search = search;
    }

    /// <inheritdoc/>
    public InspectorTab Tab => InspectorTab.Keywords;

    /// <inheritdoc/>
    public bool AppliesTo(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind is DocumentKind.Image or DocumentKind.Pdf;
    }

    /// <summary>Returns whether keywords and alt text of the document can be edited (written back to its file).</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for writable JPEG, TIFF and PNG images.</returns>
    public static bool CanEdit(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind == DocumentKind.Image && !document.IsReadOnly && MetadataService.CanWrite(document.FilePath);
    }

    /// <inheritdoc/>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fields = new InspectorFieldBuilder();
        var editable = CanEdit(document);
        foreach (var keyword in MetadataService.NormalizeKeywords(document.Metadata.Keywords))
        {
            fields.AddRow(KeywordLabel, keyword, editable, KeywordsGroup);
        }

        fields.Add(AltTextLabel, document.Metadata.AltText, editable, DescriptionGroup);

        var path = document.FilePath;
        var synced = _search is not null && path is not null && _search.IsSupported(path);
        fields.Add(
            "Sync",
            synced ? "Keywords are saved to Windows Search tags" : "Not available for this file",
            SearchGroup);
        return fields.Build();
    }
}
