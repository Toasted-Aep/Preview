using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Interaction;

/// <summary>A follow-up the App must perform after a pointer event.</summary>
public enum ToolRequestKind
{
    /// <summary>Nothing to do besides executing <see cref="ToolResult.Command"/>.</summary>
    None,

    /// <summary>Start in-place text editing of <see cref="ToolResult.ItemId"/> (a new or double-clicked text box or note).</summary>
    BeginTextEdit,

    /// <summary>
    /// Resolve the PDF text under <see cref="ToolResult.DocumentRect"/> on <see cref="ToolResult.PageIndex"/> into quads
    /// and call <see cref="ToolController.CreateTextMarkup"/> with <see cref="ToolResult.MarkupKind"/>.
    /// </summary>
    ResolveTextMarkup,
}

/// <summary>The outcome of a pointer event sent to the <see cref="ToolController"/>.</summary>
/// <param name="Handled">Whether the controller consumed the event (the App should not pan or select text).</param>
/// <param name="Command">
/// The undoable command to execute on the document's <see cref="UnifiedCommandStack"/>, or <see langword="null"/>.
/// Executing it is required for the edit to become undoable; it is safe when the edit is already visible (live drags).
/// </param>
public sealed record ToolResult(bool Handled, IDocumentCommand? Command = null)
{
    /// <summary>Gets the result of an event the controller ignored.</summary>
    public static ToolResult NotHandled { get; } = new(false);

    /// <summary>Gets the result of an event consumed without a command.</summary>
    public static ToolResult Consumed { get; } = new(true);

    /// <summary>Gets the follow-up request.</summary>
    public ToolRequestKind Request { get; init; }

    /// <summary>Gets the item the request refers to.</summary>
    public Guid? ItemId { get; init; }

    /// <summary>Gets the page the request refers to.</summary>
    public int? PageIndex { get; init; }

    /// <summary>Gets the PDF page identifier the request refers to.</summary>
    public Guid? PageId { get; init; }

    /// <summary>Gets the document-space rectangle of a text-markup drag.</summary>
    public RectD? DocumentRect { get; init; }

    /// <summary>Gets the markup kind of a <see cref="ToolRequestKind.ResolveTextMarkup"/> request.</summary>
    public TextMarkupKind? MarkupKind { get; init; }
}

/// <summary>The transient visual state of the active gesture, drawn on top of the markup.</summary>
/// <param name="PendingItem">The item being created (document space of <paramref name="PageIndex"/>), or <see langword="null"/>.</param>
/// <param name="PageIndex">The page the pending item belongs to.</param>
/// <param name="MarqueeScreenRect">The rubber-band rectangle in screen pixels, or <see langword="null"/>.</param>
public sealed record OverlayToolPreview(OverlayItem? PendingItem, int PageIndex, RectD? MarqueeScreenRect)
{
    /// <summary>Gets the empty preview.</summary>
    public static OverlayToolPreview None { get; } = new(null, 0, null);

    /// <summary>Gets a value indicating whether there is nothing to draw.</summary>
    public bool IsEmpty => PendingItem is null && MarqueeScreenRect is null;
}
