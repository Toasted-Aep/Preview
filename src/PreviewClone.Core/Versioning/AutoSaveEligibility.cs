using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Versioning;

/// <summary>Pure rules deciding whether a document may be auto-saved (M3-DESIGN §8).</summary>
public static class AutoSaveEligibility
{
    /// <summary>Returns why <paramref name="document"/> cannot be auto-saved, or <see cref="AutoSaveBlockReason.None"/>.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The block reason.</returns>
    public static AutoSaveBlockReason Evaluate(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsDisposed)
        {
            return AutoSaveBlockReason.Disposed;
        }

        if (document.Kind == DocumentKind.Scene3D && !IsSingleFileUsd(document))
        {
            return AutoSaveBlockReason.UnsupportedKind;
        }

        if (document.PersistenceMode == PersistenceMode.ReadOnly)
        {
            return AutoSaveBlockReason.ReadOnly;
        }

        // A file that holds more than the document (16 bits, layers) is never saved over, also before the first edit has changed
        // the mode.
        if (document.PersistenceMode == PersistenceMode.CopyOnEditForked || ProtectedFilePolicy.ProtectsFile(document))
        {
            return AutoSaveBlockReason.ForkedCopy;
        }

        if (string.IsNullOrEmpty(document.FilePath))
        {
            return AutoSaveBlockReason.NoFile;
        }

        return document.Payload is PdfDocState { StagedRedactions.Count: > 0 } ? AutoSaveBlockReason.StagedRedactions : AutoSaveBlockReason.None;
    }

    /// <summary>
    /// Returns whether a 3D document is a single-file USD stage (usd/usda/usdc/usdz, one layer), the only 3D documents that are
    /// edited in place and may be auto-saved and versioned (M4-DESIGN §1 Versioning). Forked and view-only documents are still
    /// blocked by their persistence mode; multi-layer stages and imports (PLY, STL, VDB, glTF) are unsupported.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether the document is single-file USD.</returns>
    public static bool IsSingleFileUsd(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is Scene3DState { IsMultiLayerUsd: false } scene
               && scene.SourceFormat is Format3D.Usd or Format3D.Usda or Format3D.Usdc or Format3D.Usdz;
    }

    /// <summary>Returns whether the document should be auto-saved now: eligible and dirty.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when a flush would save.</returns>
    public static bool ShouldFlush(PreviewDocument document) => Evaluate(document) == AutoSaveBlockReason.None && document.IsDirty;
}
