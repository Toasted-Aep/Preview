using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vision.Forms;

/// <summary>What is already on a page, in the pixel space of the raster given to the flat-form detector.</summary>
/// <param name="TextLines">The page's text lines (native PDF text or OCR) for label lookup and overlap rejection.</param>
/// <param name="ExistingWidgets">Rectangles of existing AcroForm widgets; detected fields overlapping them are discarded.</param>
public sealed record FormDetectionContext(IReadOnlyList<OcrLine> TextLines, IReadOnlyList<RectD> ExistingWidgets)
{
    /// <summary>Gets an empty context.</summary>
    public static FormDetectionContext Empty { get; } = new([], []);

    /// <summary>Gets the text lines.</summary>
    public IReadOnlyList<OcrLine> TextLines { get; init; } = TextLines ?? throw new ArgumentNullException(nameof(TextLines));

    /// <summary>Gets the existing widget rectangles.</summary>
    public IReadOnlyList<RectD> ExistingWidgets { get; init; } = ExistingWidgets ?? throw new ArgumentNullException(nameof(ExistingWidgets));
}
