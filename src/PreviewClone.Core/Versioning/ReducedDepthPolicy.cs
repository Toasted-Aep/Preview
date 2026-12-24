using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Versioning;

/// <summary>
/// How a 16-bit picture that was opened with 8 bits per channel, because it is too large for 16
/// (<see cref="ImageDocState.IsDepthReduced"/>), may be edited and saved. The file still holds the 16 bits, so it is never saved
/// over with the 8-bit pixels: the first edit turns the document into a copy
/// (<see cref="PersistenceMode.CopyOnEditForked"/>), Save asks where to save it and Auto-Save leaves it alone.
/// The rules are those of <see cref="ProtectedFilePolicy"/>, which also covers layers and other content; new code uses that.
/// </summary>
public static class ReducedDepthPolicy
{
    /// <summary>The notice shown when the first edit makes the document a copy.</summary>
    public const string ForkNotice = "Editing a copy with 8 bits per channel — Save will ask where to save it. The original keeps its 16 bits.";

    /// <summary>The text shown in place of "Edited" for such a copy.</summary>
    public const string ForkedSubtitle = ProtectedFilePolicy.ForkedSubtitle;

    /// <summary>Returns whether the document's file holds more than the document and must not be saved over.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether the file is protected.</returns>
    public static bool ProtectsFile(PreviewDocument document) => ProtectedFilePolicy.ProtectsFile(document);

    /// <summary>Returns whether Save has to ask for a new file (the document is protected and has edits).</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether to use Save As.</returns>
    public static bool SaveRequiresSaveAs(PreviewDocument document) => ProtectedFilePolicy.SaveRequiresSaveAs(document);

    /// <summary>Returns the persistence mode an image document should have now (<see cref="ProtectedFilePolicy.Resolve"/>).</summary>
    /// <param name="document">The document.</param>
    /// <param name="editableMode">The mode of an ordinary editable document (explicit Save or Auto-Save).</param>
    /// <returns>The mode.</returns>
    public static PersistenceMode Resolve(PreviewDocument document, PersistenceMode editableMode) => ProtectedFilePolicy.Resolve(document, editableMode);

    /// <summary>Returns the notice shown when such a picture is opened.</summary>
    /// <param name="displayName">The document's name.</param>
    /// <returns>The notice.</returns>
    public static string OpenNotice(string displayName)
        => $"“{displayName}” has 16 bits per channel, but it is too large to open that way, so you see it with 8. The file itself is not changed.";

    /// <summary>Returns why the file was not saved over.</summary>
    /// <param name="fileName">The file's name.</param>
    /// <returns>The message.</returns>
    public static string OverwriteRefusal(string fileName)
        => $"“{fileName}” has 16 bits per channel, but it was too large to open with more than 8. Saving over it would lose the finer tones for good, so it was left as it is. Use Save As with another name or folder.";

    /// <summary>Returns the note about a copy that was saved with 8 bits per channel.</summary>
    /// <param name="originalName">The name of the 16-bit file.</param>
    /// <returns>The note.</returns>
    public static string SavedCopyNote(string originalName)
        => $"The new file has 8 bits per channel, because the picture is too large to edit with 16. The original “{originalName}” was not changed and keeps its 16 bits.";
}
