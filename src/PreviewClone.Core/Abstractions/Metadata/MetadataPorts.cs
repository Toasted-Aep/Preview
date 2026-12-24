using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Metadata;

/// <summary>Reads and writes file metadata (EXIF / IPTC / XMP / GPS / PDF info).</summary>
public interface IMetadataService
{
    /// <summary>Reads the metadata of a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The metadata.</returns>
    Task<DocumentMetadata> ReadAsync(string path, CancellationToken ct);

    /// <summary>Removes GPS location information from a file (Remove Location Info).</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is rewritten.</returns>
    Task RemoveLocationAsync(string path, CancellationToken ct);

    /// <summary>Writes the keywords (IPTC/XMP) of a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="keywords">The keywords.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is rewritten.</returns>
    Task WriteKeywordsAsync(string path, IReadOnlyList<string> keywords, CancellationToken ct);

    /// <summary>Writes the image description (alt text) of a file; <see langword="null"/> removes it.</summary>
    /// <param name="path">The file.</param>
    /// <param name="altText">The description.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is rewritten.</returns>
    Task WriteAltTextAsync(string path, string? altText, CancellationToken ct);
}

/// <summary>Reads and writes <c>System.Keywords</c> through the Windows property system (Windows Search).</summary>
public interface IWindowsSearchKeywordService
{
    /// <summary>Returns whether the file's property handler supports keywords.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Whether keywords are supported.</returns>
    bool IsSupported(string path);

    /// <summary>Reads the keywords.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The keywords.</returns>
    Task<IReadOnlyList<string>> GetKeywordsAsync(string path, CancellationToken ct);

    /// <summary>Replaces the keywords.</summary>
    /// <param name="path">The file.</param>
    /// <param name="keywords">The keywords.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the property is written.</returns>
    Task SetKeywordsAsync(string path, IReadOnlyList<string> keywords, CancellationToken ct);
}

/// <summary>The Inspector tabs.</summary>
public enum InspectorTab
{
    /// <summary>General info (dimensions, DPI, colour space, size, counts).</summary>
    General,

    /// <summary>More info (EXIF, TIFF, IPTC, GPS, PDF security).</summary>
    MoreInfo,

    /// <summary>Keywords.</summary>
    Keywords,

    /// <summary>Annotations list and comment editor.</summary>
    Annotations,

    /// <summary>Selection / crop telemetry.</summary>
    Crop,

    /// <summary>3D object editor (Milestone 4).</summary>
    Object3D,

    /// <summary>3D material editor (Milestone 4).</summary>
    Material3D,

    /// <summary>3D camera editor (Milestone 4).</summary>
    Camera3D,
}

/// <summary>One labelled value in an Inspector section.</summary>
/// <param name="Label">The label.</param>
/// <param name="Value">The formatted value.</param>
/// <param name="IsEditable">Whether the value can be edited.</param>
/// <param name="Group">The group heading, or <see langword="null"/>.</param>
public sealed record InspectorField(string Label, string? Value, bool IsEditable, string? Group);

/// <summary>Builds the fields of one Inspector tab for a document.</summary>
public interface IInspectorSectionProvider
{
    /// <summary>Gets the tab this provider fills.</summary>
    InspectorTab Tab { get; }

    /// <summary>Returns whether the tab applies to the document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether the tab is shown.</returns>
    bool AppliesTo(PreviewDocument document);

    /// <summary>Builds the fields.</summary>
    /// <param name="document">The document.</param>
    /// <param name="viewState">The document's view state (current page/frame, selection), if available.</param>
    /// <returns>The fields in display order.</returns>
    IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState);
}
