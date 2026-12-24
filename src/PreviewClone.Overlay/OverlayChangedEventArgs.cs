namespace PreviewClone.Overlay;

/// <summary>What changed in an <see cref="OverlaySceneGraph"/>.</summary>
public enum OverlayChangeKind
{
    /// <summary>Items were added.</summary>
    Added,

    /// <summary>Items were removed.</summary>
    Removed,

    /// <summary>Existing items were replaced by edited versions (move, resize, style, text, parametric edits).</summary>
    Modified,

    /// <summary>The z-order changed.</summary>
    Reordered,

    /// <summary>The whole content was replaced or cleared (<see cref="OverlaySceneGraph.LoadFrom"/>, <see cref="OverlaySceneGraph.Clear"/>).</summary>
    Reset,
}

/// <summary>
/// Describes one change of an <see cref="OverlaySceneGraph"/>. Passed to both the typed
/// <see cref="OverlaySceneGraph.OverlayChanged"/> event and the untyped
/// <see cref="Core.Abstractions.Overlay.IOverlaySceneGraph.Changed"/> event.
/// </summary>
public sealed class OverlayChangedEventArgs : EventArgs
{
    /// <summary>Initializes the event data.</summary>
    /// <param name="kind">The change kind.</param>
    /// <param name="itemIds">The affected item identifiers (empty for <see cref="OverlayChangeKind.Reset"/>).</param>
    /// <param name="revision">The scene graph revision after the change.</param>
    public OverlayChangedEventArgs(OverlayChangeKind kind, IReadOnlyList<Guid> itemIds, long revision)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        Kind = kind;
        ItemIds = itemIds;
        Revision = revision;
    }

    /// <summary>Gets the change kind.</summary>
    public OverlayChangeKind Kind { get; }

    /// <summary>Gets the affected item identifiers.</summary>
    public IReadOnlyList<Guid> ItemIds { get; }

    /// <summary>Gets the scene graph revision after the change (increments on every change).</summary>
    public long Revision { get; }
}
