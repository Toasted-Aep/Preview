using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Commands;

/// <summary>Deletes items; undo re-inserts them at their original z-indices and restores the selection.</summary>
public sealed class DeleteOverlayItemsCommand : OverlayCommandBase
{
    private readonly Guid[] _ids;
    private IReadOnlyList<(OverlayItem Item, int Index)> _removed = [];
    private IReadOnlyList<Guid> _selectionBefore = [];

    /// <summary>Initializes the command.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The identifiers of the items to delete.</param>
    /// <param name="description">The undo description, or <see langword="null"/> for "Delete &lt;item&gt;".</param>
    public DeleteOverlayItemsCommand(OverlaySceneGraph graph, IEnumerable<Guid> ids, string? description = null)
        : base(graph, description ?? $"Delete {Describe(graph, ids)}")
    {
        _ids = ids.Distinct().ToArray();
        if (_ids.Length == 0)
        {
            throw new ArgumentException("At least one item is required.", nameof(ids));
        }
    }

    /// <summary>Gets the identifiers of the deleted items.</summary>
    public IReadOnlyList<Guid> ItemIds => _ids;

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _selectionBefore = Graph.Selection.SelectedIds.ToArray();
        _removed = Graph.RemoveRange(_ids);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Graph.InsertRange(_removed.Select(r => (r.Item, (int?)r.Index)));
        Graph.Selection.SetSelection(_selectionBefore);
        return ValueTask.CompletedTask;
    }

    private static string Describe(OverlaySceneGraph graph, IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(ids);
        return DescribeItems(ids.Distinct().Select(id => graph.Find(id)?.DisplayName ?? "Item").ToArray());
    }
}
