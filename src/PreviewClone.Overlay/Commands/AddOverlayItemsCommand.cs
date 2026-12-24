using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Commands;

/// <summary>Adds items at the front of the z-order and selects them; undo removes them and restores the selection.</summary>
public sealed class AddOverlayItemsCommand : OverlayCommandBase
{
    private readonly OverlayItem[] _items;
    private readonly bool _select;
    private IReadOnlyList<Guid> _selectionBefore = [];
    private int[]? _indices;

    /// <summary>Initializes the command.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="items">The items to add (identifiers must not exist yet).</param>
    /// <param name="select">Whether the added items become the selection.</param>
    /// <param name="description">The undo description, or <see langword="null"/> for "Add &lt;item&gt;".</param>
    public AddOverlayItemsCommand(OverlaySceneGraph graph, IEnumerable<OverlayItem> items, bool select = true, string? description = null)
        : this(graph, (items ?? throw new ArgumentNullException(nameof(items))).ToArray(), select, description)
    {
    }

    private AddOverlayItemsCommand(OverlaySceneGraph graph, OverlayItem[] items, bool select, string? description)
        : base(graph, description ?? $"Add {DescribeItems(items.Select(i => i.DisplayName).ToArray())}")
    {
        if (items.Length == 0)
        {
            throw new ArgumentException("At least one item is required.", nameof(items));
        }

        _items = items;
        _select = select;
    }

    /// <summary>Gets the added items.</summary>
    public IReadOnlyList<OverlayItem> Items => _items;

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _selectionBefore = Graph.Selection.SelectedIds.ToArray();

        // Redo puts the items back at the z-index they had; the first execution appends them.
        Graph.InsertRange(_items.Select((item, i) => (item, _indices is null ? (int?)null : _indices[i])));
        _indices = _items.Select(i => Graph.IndexOf(i.Id)).ToArray();
        if (_select)
        {
            Graph.Selection.SetSelection(_items.Select(i => i.Id));
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Graph.RemoveRange(_items.Select(i => i.Id));
        Graph.Selection.SetSelection(_selectionBefore);
        return ValueTask.CompletedTask;
    }
}
