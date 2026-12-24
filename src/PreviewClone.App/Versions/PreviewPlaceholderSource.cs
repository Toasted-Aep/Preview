using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Versions;

/// <summary>
/// Stands in for a document that cannot be drawn on this PC (for example a 3D scene without the native engine or renderer): a
/// <see cref="PagePreviewPane"/> shows the document-type icon with the reason instead of pages.
/// </summary>
/// <param name="glyph">The document-type glyph (Segoe Fluent Icons).</param>
/// <param name="message">Why no preview is drawn.</param>
internal sealed class PreviewPlaceholderSource(string glyph, string message) : IPagePreviewSource
{
    /// <summary>Gets the document-type glyph.</summary>
    public string Glyph { get; } = glyph ?? throw new ArgumentNullException(nameof(glyph));

    /// <summary>Gets the reason shown under the icon.</summary>
    public string Message { get; } = message ?? throw new ArgumentNullException(nameof(message));

    /// <inheritdoc />
    public int PageCount => 0;

    /// <inheritdoc />
    public bool IsPaper => false;

    /// <inheritdoc />
    public SizeD GetPageSize(int index) => throw new ArgumentOutOfRangeException(nameof(index), "A placeholder has no pages.");

    /// <inheritdoc />
    public Task<ImageFrameBuffer> RenderAsync(int index, int pixelWidth, CancellationToken ct)
        => throw new ArgumentOutOfRangeException(nameof(index), "A placeholder has no pages.");
}
