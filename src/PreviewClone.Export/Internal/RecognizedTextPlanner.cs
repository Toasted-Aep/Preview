using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;

namespace PreviewClone.Export.Internal;

/// <summary>Decides which Live Text layers a PDF export embeds as invisible text (M3 Export › "Embed recognised text").</summary>
internal static class RecognizedTextPlanner
{
    /// <summary>
    /// Returns whether a layer is embedded: OCR text in PDF page points with at least one line. Native layers are already
    /// searchable; <see cref="TextLayerSource.Mixed"/> layers do not say which lines are recognised, so embedding them would
    /// duplicate the native text and they are left alone.
    /// </summary>
    /// <param name="layer">The layer, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the layer's words are written as invisible text.</returns>
    public static bool IsEmbeddable(TextLayer? layer)
        => layer is { Source: TextLayerSource.Ocr, IsEmpty: false, Space: CoordinateSpaceKind.PdfPagePoints };

    /// <summary>
    /// Renumbers layers of the source document to the page order of an extracted copy: copy page <c>i</c> is source page
    /// <c>pages[i]</c> (a source page listed twice gets its layer twice).
    /// </summary>
    /// <param name="layers">The layers, indexed by source page.</param>
    /// <param name="pages">The source pages in copy order.</param>
    /// <returns>The layers indexed by copy page.</returns>
    public static IReadOnlyList<TextLayer> Renumber(IReadOnlyList<TextLayer> layers, IReadOnlyList<int> pages)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(pages);
        var bySource = new Dictionary<int, TextLayer>();
        foreach (var layer in layers)
        {
            bySource.TryAdd(layer.PageIndex, layer);
        }

        var result = new List<TextLayer>(layers.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            if (bySource.TryGetValue(pages[i], out var layer))
            {
                // The stable page id belongs to the source document's page, not to the copy's.
                result.Add(layer with { PageIndex = i, PageId = null });
            }
        }

        return result;
    }
}
