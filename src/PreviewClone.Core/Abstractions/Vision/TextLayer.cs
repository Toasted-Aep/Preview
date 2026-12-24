using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Vision;

/// <summary>Where the text of a <see cref="TextLayer"/> comes from.</summary>
public enum TextLayerSource
{
    /// <summary>The PDF's own text (always wins).</summary>
    Native,

    /// <summary>OCR (images, scanned pages).</summary>
    Ocr,

    /// <summary>Native text plus OCR for regions without native text.</summary>
    Mixed,
}

/// <summary>
/// The Live Text state of one PDF page or image frame (M3-DESIGN §3): lines/words in reading order with quads in
/// <b>document space</b> (<see cref="CoordinateSpaceKind.PdfPagePoints"/> or <see cref="CoordinateSpaceKind.ImagePixels"/>).
/// Immutable; providers cache it by page id + revision.
/// </summary>
/// <param name="PageIndex">The page or frame index.</param>
/// <param name="Space">The coordinate space of the quads.</param>
/// <param name="Lines">The lines in reading order.</param>
/// <param name="Source">Where the text comes from.</param>
/// <param name="LanguageTag">The recognised BCP-47 language, or <see langword="null"/>.</param>
/// <param name="Tier">The OCR tier (<see cref="VisionTier.Unavailable"/> for native-only text).</param>
public sealed record TextLayer(int PageIndex, CoordinateSpaceKind Space, IReadOnlyList<OcrLine> Lines, TextLayerSource Source, string? LanguageTag, VisionTier Tier)
{
    /// <summary>Gets the page index (validated non-negative).</summary>
    public int PageIndex { get; init; } = PageIndex >= 0 ? PageIndex : throw new ArgumentOutOfRangeException(nameof(PageIndex), PageIndex, "The page index must not be negative.");

    /// <summary>Gets the space (validated: PDF points or image pixels).</summary>
    public CoordinateSpaceKind Space { get; init; } = Space is CoordinateSpaceKind.PdfPagePoints or CoordinateSpaceKind.ImagePixels
        ? Space
        : throw new ArgumentOutOfRangeException(nameof(Space), Space, "A text layer lives in PDF page points or image pixels.");

    /// <summary>Gets the lines (validated non-null, no null entries).</summary>
    public IReadOnlyList<OcrLine> Lines { get; init; } = Lines is not null && Lines.All(l => l is not null)
        ? Lines
        : throw new ArgumentException("The lines must not be null.", nameof(Lines));

    /// <summary>Gets the stable page id the layer was computed for (PDF <see cref="PdfPageRef.Id"/>), or <see langword="null"/>.</summary>
    public Guid? PageId { get; init; }

    /// <summary>Gets the content revision the layer was computed for (providers invalidate on a newer revision).</summary>
    public long Revision { get; init; }

    /// <summary>Gets a value indicating whether the layer has no text.</summary>
    public bool IsEmpty => Lines.Count == 0;

    /// <summary>Gets the full text (lines joined by <c>\n</c>).</summary>
    public string Text => string.Join('\n', Lines.Select(l => l.Text));

    /// <summary>Returns an empty layer.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="space">The space.</param>
    /// <returns>The layer.</returns>
    public static TextLayer Empty(int pageIndex, CoordinateSpaceKind space) => new(pageIndex, space, [], TextLayerSource.Native, null, VisionTier.Unavailable);
}

/// <summary>Event data for <see cref="ITextLayerProvider.TextLayerUpdated"/>.</summary>
/// <param name="document">The document.</param>
/// <param name="layer">The new layer.</param>
public sealed class TextLayerUpdatedEventArgs(PreviewDocument document, TextLayer layer) : EventArgs
{
    /// <summary>Gets the document.</summary>
    public PreviewDocument Document { get; } = document;

    /// <summary>Gets the new layer.</summary>
    public TextLayer Layer { get; } = layer;
}

/// <summary>
/// Supplies Live Text layers: the PDF text layer merged with OCR for scanned pages (no/almost no native text, large image
/// coverage) and images; OCR runs in the background at low priority, cancellable, cached by page id + revision, and only
/// when <c>PreviewPreferences.LiveTextEnabled</c>.
/// </summary>
public interface ITextLayerProvider
{
    /// <summary>Raised (on any thread) when a background OCR pass produced or replaced a layer.</summary>
    event EventHandler<TextLayerUpdatedEventArgs>? TextLayerUpdated;

    /// <summary>Returns the text layer of a page/frame, recognising it if needed.</summary>
    /// <param name="document">The document.</param>
    /// <param name="pageIndex">The page or frame index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The layer (empty when nothing is recognised or Live Text is off).</returns>
    Task<TextLayer> GetTextLayerAsync(PreviewDocument document, int pageIndex, CancellationToken ct = default);

    /// <summary>Returns the cached layer without recognising, or <see langword="null"/>.</summary>
    /// <param name="document">The document.</param>
    /// <param name="pageIndex">The page or frame index.</param>
    /// <returns>The cached layer.</returns>
    TextLayer? TryGetCached(PreviewDocument document, int pageIndex);

    /// <summary>Drops cached layers after an edit.</summary>
    /// <param name="document">The document.</param>
    /// <param name="pageIndex">The page, or <see langword="null"/> for all pages.</param>
    void Invalidate(PreviewDocument document, int? pageIndex = null);
}
