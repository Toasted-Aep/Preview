using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Versioning;

/// <summary>
/// How a picture may be edited and saved whose file holds more than the document: finer tones
/// (<see cref="ImageDocState.IsDepthReduced"/>) or layers, extra channels, further pictures and the like
/// (<see cref="ImageDocState.FileOnlyContent"/>). Such a file is never saved over: the first edit turns the document into a copy
/// (<see cref="PersistenceMode.CopyOnEditForked"/>), Save asks where to save it, Auto-Save leaves it alone and the original stays.
/// </summary>
public static class ProtectedFilePolicy
{
    /// <summary>The text shown in place of "Edited" for such a copy.</summary>
    public const string ForkedSubtitle = "Edited copy";

    /// <summary>Returns whether the document's file holds more than the document and must not be saved over.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether the file is protected.</returns>
    public static bool ProtectsFile(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is ImageDocState image
               && (image.IsDepthReduced || image.FileOnlyContent != FileOnlyContent.None)
               && !string.IsNullOrEmpty(document.FilePath);
    }

    /// <summary>Returns whether Save has to ask for a new file (the document is protected and has edits).</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether to use Save As.</returns>
    public static bool SaveRequiresSaveAs(PreviewDocument document) => ProtectsFile(document) && document.IsDirty;

    /// <summary>
    /// Returns the persistence mode an image document should have now: a copy while a protected document has edits, and the
    /// normal mode again when they are undone, saved elsewhere or discarded. Read-only documents and other kinds keep theirs.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="editableMode">The mode of an ordinary editable document (explicit Save or Auto-Save).</param>
    /// <returns>The mode.</returns>
    public static PersistenceMode Resolve(PreviewDocument document, PersistenceMode editableMode)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Payload is not ImageDocState || document.PersistenceMode == PersistenceMode.ReadOnly)
        {
            return document.PersistenceMode;
        }

        if (SaveRequiresSaveAs(document))
        {
            return PersistenceMode.CopyOnEditForked;
        }

        return document.PersistenceMode == PersistenceMode.CopyOnEditForked && ProtectsFile(document) ? editableMode : document.PersistenceMode;
    }

    /// <summary>
    /// Returns the notice for opening such a picture, or <see langword="null"/>. Only reduced tones change what is on screen; the
    /// other content matters with the first edit (<see cref="ForkNotice"/>).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The notice.</returns>
    public static string? OpenNotice(PreviewDocument document)
        => ProtectsFile(document) && document.Payload is ImageDocState { IsDepthReduced: true }
            ? $"“{document.DisplayName}” has 16 bits per channel, but it is too large to open that way, so you see it with 8. The file itself is not changed."
            : null;

    /// <summary>Returns the notice shown when the first edit makes the document a copy.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The notice.</returns>
    public static string ForkNotice(PreviewDocument document)
        => IsOnlyDepth(document)
            ? "Editing a copy with 8 bits per channel — Save will ask where to save it. The original keeps its 16 bits."
            : $"Editing a copy — Save will ask where to save it. The original keeps {Describe(document)}.";

    /// <summary>Returns why the file was not saved over.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The message.</returns>
    public static string OverwriteRefusal(PreviewDocument document)
    {
        var name = Path.GetFileName(document.FilePath) ?? document.DisplayName;
        return IsOnlyDepth(document)
            ? $"“{name}” has 16 bits per channel, but it was too large to open with more than 8. Saving over it would lose the finer tones for good, so it was left as it is. Use Save As with another name or folder."
            : $"“{name}” holds {Describe(document)}, which a save would remove for good, so it was left as it is. Use Save As with another name or folder.";
    }

    /// <summary>Returns the note about a copy that was saved to another file.</summary>
    /// <param name="document">The document, still with the path of its original.</param>
    /// <returns>The note.</returns>
    public static string SavedCopyNote(PreviewDocument document)
    {
        var name = Path.GetFileName(document.FilePath) ?? document.DisplayName;
        return IsOnlyDepth(document)
            ? $"The new file has 8 bits per channel, because the picture is too large to edit with 16. The original “{name}” was not changed and keeps its 16 bits."
            : $"The new file holds the picture as you see it. The original “{name}” was not changed and keeps {Describe(document)}.";
    }

    /// <summary>Returns the ending of the file name proposed for the copy, such as " (flat copy)".</summary>
    /// <param name="document">The document.</param>
    /// <returns>The ending; empty when the document may be saved over its file.</returns>
    public static string CopyNameSuffix(PreviewDocument document)
        => !SaveRequiresSaveAs(document) ? string.Empty
            : IsOnlyDepth(document) ? " (8-bit copy)"
            : (((ImageDocState)document.Payload).FileOnlyContent & FileOnlyContent.Layers) != 0 ? " (flat copy)"
            : " (copy)";

    /// <summary>Names what the file holds and the document does not, such as "its layers and its extra channels".</summary>
    /// <param name="document">The document.</param>
    /// <returns>The list; empty when there is nothing.</returns>
    public static string Describe(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Payload is not ImageDocState image)
        {
            return string.Empty;
        }

        var names = new List<string>();
        Add(FileOnlyContent.Layers, "its layers");
        Add(FileOnlyContent.ExtraChannels, "its extra channels");
        Add(FileOnlyContent.ExtraPictures, "its further pictures");
        Add(FileOnlyContent.Animation, "its animation");
        Add(FileOnlyContent.Video, "its video");
        Add(FileOnlyContent.MapPosition, "its position on the map");
        Add(FileOnlyContent.PrintColors, "its print colours");
        Add(FileOnlyContent.FinerValues, "its 32-bit values");
        if (image.IsDepthReduced)
        {
            names.Add("its 16 bits per channel");
        }

        return names.Count < 2 ? string.Concat(names) : string.Join(", ", names.SkipLast(1)) + " and " + names[^1];

        void Add(FileOnlyContent content, string name)
        {
            if ((image.FileOnlyContent & content) != 0)
            {
                names.Add(name);
            }
        }
    }

    private static bool IsOnlyDepth(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is ImageDocState { IsDepthReduced: true, FileOnlyContent: FileOnlyContent.None };
    }
}
