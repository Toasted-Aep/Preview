using PreviewClone.Core.Commands;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Commands;

/// <summary>
/// Replaces items with edited versions (move, resize, parametric edit, style, text, property). Executing is idempotent,
/// so a tool that already applied the edit live during a drag can push the command afterwards.
/// </summary>
/// <remarks>
/// Commands that share a non-null <see cref="GestureId"/>, the same <see cref="EditKind"/> and the same item set merge
/// into one undo step that keeps the oldest "before" state and the newest "after" state. Tools pass one gesture id per
/// drag, slider scrub, typing session or run of keyboard nudges.
/// </remarks>
public sealed class EditOverlayItemsCommand : OverlayCommandBase
{
    private readonly OverlayItem[] _before;
    private readonly HashSet<Guid> _ids;
    private OverlayItem[] _after;

    /// <summary>Initializes the command.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="editKind">The kind of edit.</param>
    /// <param name="before">The items before the edit.</param>
    /// <param name="after">The items after the edit (same identifiers as <paramref name="before"/>).</param>
    /// <param name="gestureId">The gesture this edit belongs to (enables merging), or <see langword="null"/>.</param>
    /// <param name="description">The undo description, or <see langword="null"/> for a generated one.</param>
    /// <exception cref="ArgumentException">The two lists do not contain the same identifiers or are empty.</exception>
    public EditOverlayItemsCommand(
        OverlaySceneGraph graph,
        OverlayEditKind editKind,
        IEnumerable<OverlayItem> before,
        IEnumerable<OverlayItem> after,
        Guid? gestureId = null,
        string? description = null)
        : this(graph, editKind, Materialize(before, nameof(before)), Materialize(after, nameof(after)), gestureId, description)
    {
    }

    private EditOverlayItemsCommand(OverlaySceneGraph graph, OverlayEditKind editKind, OverlayItem[] before, OverlayItem[] after, Guid? gestureId, string? description)
        : base(graph, description ?? CreateDescription(editKind, before))
    {
        if (before.Length == 0)
        {
            throw new ArgumentException("At least one item is required.", nameof(before));
        }

        _ids = before.Select(i => i.Id).ToHashSet();
        if (_ids.Count != before.Length || after.Length != before.Length || after.Any(i => !_ids.Contains(i.Id)))
        {
            throw new ArgumentException("The edited items must have the same identifiers as the originals.", nameof(after));
        }

        EditKind = editKind;
        GestureId = gestureId;
        _before = before;
        _after = after;
    }

    /// <summary>Gets the kind of edit.</summary>
    public OverlayEditKind EditKind { get; }

    /// <summary>Gets the gesture identifier used for merging, or <see langword="null"/>.</summary>
    public Guid? GestureId { get; }

    /// <summary>Gets the items before the edit.</summary>
    public IReadOnlyList<OverlayItem> Before => _before;

    /// <summary>Gets the items after the edit (updated when later edits merge in).</summary>
    public IReadOnlyList<OverlayItem> After => _after;

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Graph.ReplaceRange(_after);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Graph.ReplaceRange(_before);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next)
    {
        if (next is not EditOverlayItemsCommand edit
            || GestureId is null
            || edit.GestureId != GestureId
            || edit.EditKind != EditKind
            || !ReferenceEquals(edit.Graph, Graph)
            || !edit._ids.SetEquals(_ids))
        {
            return false;
        }

        _after = edit._after;
        return true;
    }

    private static OverlayItem[] Materialize(IEnumerable<OverlayItem> items, string name)
    {
        ArgumentNullException.ThrowIfNull(items, name);
        var array = items.ToArray();
        if (array.Any(i => i is null))
        {
            throw new ArgumentException("Items must not be null.", name);
        }

        return array;
    }

    private static string CreateDescription(OverlayEditKind kind, OverlayItem[] items)
    {
        var what = DescribeItems(items.Select(i => i.DisplayName).ToArray());
        return kind switch
        {
            OverlayEditKind.Move => $"Move {what}",
            OverlayEditKind.Resize => $"Resize {what}",
            OverlayEditKind.ParametricEdit => $"Edit {what}",
            OverlayEditKind.StyleChange => $"Change Style of {what}",
            OverlayEditKind.TextEdit => $"Edit Text of {what}",
            _ => $"Change {what}",
        };
    }
}
