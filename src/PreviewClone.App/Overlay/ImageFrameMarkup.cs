using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Per-frame markup of multi-frame images (GIF frames, TIFF pages, icon sizes): every frame owns the overlay items whose
/// <c>PageIndex</c> is its frame index. The canvas shows and edits the active frame's items; this helper resolves that frame
/// and ties markup commands to the frame they edit, so undo and redo switch the canvas to it.
/// </summary>
internal static class ImageFrameMarkup
{
    /// <summary>Returns the frame (overlay page) shown for <paramref name="document"/>: the active frame of an image, clamped; 0 otherwise.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The frame index.</returns>
    public static int ActiveFrame(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is ImageDocState image ? Math.Clamp(document.ViewState.ActiveIndex, 0, Math.Max(0, image.Frames.Count - 1)) : 0;
    }

    /// <summary>
    /// Wraps a markup command of a multi-frame image in a <see cref="FrameScopedCommand"/> for the frame whose items it
    /// edits (the active frame when the command names none). Call before the command executes. Other documents, single-frame
    /// images and already scoped commands are returned unchanged.
    /// </summary>
    /// <param name="document">The document the command is executed on.</param>
    /// <param name="command">The command.</param>
    /// <returns>The command to push on the document's undo stack.</returns>
    public static IDocumentCommand ScopeToFrame(PreviewDocument document, IDocumentCommand command)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(command);
        if (command is FrameScopedCommand || document.Payload is not ImageDocState { Frames.Count: > 1 } || document.Overlay is not OverlaySceneGraph graph)
        {
            return command;
        }

        var frame = OverlayCommandPages.ResolvePageIndex(command, graph) ?? ActiveFrame(document);
        return new FrameScopedCommand(command, document.ViewState, frame);
    }

    /// <summary>
    /// Wraps an edit of one frame's pixels (Remove Background, Erase) of a multi-frame image in a
    /// <see cref="FrameScopedCommand"/>, so undo and redo show the frame they change. Other documents are returned unchanged.
    /// </summary>
    /// <param name="document">The document the command is executed on.</param>
    /// <param name="command">The command.</param>
    /// <param name="frameIndex">The frame the command edits.</param>
    /// <returns>The command to push on the document's undo stack.</returns>
    public static IDocumentCommand ScopeToFrame(PreviewDocument document, IDocumentCommand command, int frameIndex)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(command);
        return command is FrameScopedCommand || document.Payload is not ImageDocState { Frames.Count: > 1 } image || frameIndex < 0 || frameIndex >= image.Frames.Count
            ? command
            : new FrameScopedCommand(command, document.ViewState, frameIndex);
    }
}
