using PreviewClone.Core.Documents;

namespace PreviewClone.App.Views;

/// <summary>What the Export sheet offers and says about bits per channel, so a 16-bit image is not narrowed unnoticed.</summary>
internal static class ExportDepth
{
    /// <summary>Returns the bits per channel of the deepest 16-bit integer frame in the documents, or 8 when there is none.</summary>
    /// <param name="documents">The documents to export.</param>
    /// <returns>16 or 8. Floating-point (HDR) images count as 8: the sheet's HDR row covers them.</returns>
    public static int SourceBits(IEnumerable<PreviewDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return documents.Any(d => d.Payload is ImageDocState image && image.Frames.Any(f => f.Format.IsInteger16())) ? 16 : 8;
    }

    /// <summary>Returns the position of the depth to preselect: the deepest one that is not above the source's.</summary>
    /// <param name="depths">The depths the format offers.</param>
    /// <param name="sourceBits">The source depth (see <see cref="SourceBits"/>).</param>
    /// <returns>The index, 0 when every depth is above the source's.</returns>
    public static int PreferredIndex(IReadOnlyList<int> depths, int sourceBits)
    {
        ArgumentNullException.ThrowIfNull(depths);
        var best = 0;
        for (var i = 0; i < depths.Count; i++)
        {
            if (depths[i] <= sourceBits && (depths[best] > sourceBits || depths[i] > depths[best]))
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>Returns the note for an export that rounds 16-bit pixels to 8 bits, or <see langword="null"/>.</summary>
    /// <param name="sourceBits">The source depth.</param>
    /// <param name="targetBits">The depth the export writes.</param>
    /// <returns>The note.</returns>
    public static string? Note(int sourceBits, int targetBits)
        => sourceBits > 8 && targetBits <= 8 ? "This image has 16 bits per channel. The exported file will have 8." : null;
}
