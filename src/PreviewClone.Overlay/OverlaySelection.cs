using PreviewClone.Core.Session;

namespace PreviewClone.Overlay;

/// <summary>
/// The multi-selection of markup items in one <see cref="OverlaySceneGraph"/>. Selection is ephemeral view state: it does
/// not participate in undo and never makes a document dirty. Identifiers of removed items are pruned automatically.
/// </summary>
public sealed class OverlaySelection
{
    private readonly OverlaySceneGraph _owner;
    private readonly HashSet<Guid> _ids = [];
    private readonly List<Guid> _order = [];

    internal OverlaySelection(OverlaySceneGraph owner)
    {
        _owner = owner;
    }

    /// <summary>Raised after the selection changed.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Gets the selected item identifiers in selection order.</summary>
    public IReadOnlyList<Guid> SelectedIds => _order;

    /// <summary>Gets the number of selected items.</summary>
    public int Count => _order.Count;

    /// <summary>Gets a value indicating whether nothing is selected.</summary>
    public bool IsEmpty => _order.Count == 0;

    /// <summary>Gets a value indicating whether more than one item is selected.</summary>
    public bool IsMultiSelection => _order.Count > 1;

    /// <summary>Gets the most recently selected item (the inspector's subject), or <see langword="null"/>.</summary>
    public Guid? PrimaryId => _order.Count > 0 ? _order[^1] : null;

    /// <summary>Returns <see langword="true"/> when the item is selected.</summary>
    /// <param name="id">The item identifier.</param>
    /// <returns>Whether it is selected.</returns>
    public bool Contains(Guid id) => _ids.Contains(id);

    /// <summary>
    /// Changes the selection for a click on <paramref name="id"/>: <see cref="SelectionModifier.Replace"/> selects only
    /// it, <see cref="SelectionModifier.Toggle"/> adds or removes it and <see cref="SelectionModifier.ExtendRange"/>
    /// adds it (markup has no range order). Unknown identifiers are ignored.
    /// </summary>
    /// <param name="id">The clicked item.</param>
    /// <param name="modifier">The modifier.</param>
    /// <returns><see langword="true"/> when the selection changed.</returns>
    public bool Select(Guid id, SelectionModifier modifier = SelectionModifier.Replace)
    {
        if (_owner.Find(id) is null)
        {
            return false;
        }

        var changed = false;
        switch (modifier)
        {
            case SelectionModifier.Toggle:
                changed = _ids.Contains(id) ? RemoveCore(id) : AddCore(id);
                break;
            case SelectionModifier.ExtendRange:
                changed = AddCore(id);
                break;
            default:
                if (_order.Count == 1 && _order[0] == id)
                {
                    return false;
                }

                _ids.Clear();
                _order.Clear();
                AddCore(id);
                changed = true;
                break;
        }

        if (changed)
        {
            Raise();
        }

        return changed;
    }

    /// <summary>Replaces the selection with <paramref name="ids"/> (unknown identifiers are ignored).</summary>
    /// <param name="ids">The items to select.</param>
    /// <returns><see langword="true"/> when the selection changed.</returns>
    public bool SetSelection(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var incoming = ids.Where(id => _owner.Find(id) is not null).Distinct().ToList();
        if (incoming.SequenceEqual(_order))
        {
            return false;
        }

        _ids.Clear();
        _order.Clear();
        foreach (var id in incoming)
        {
            AddCore(id);
        }

        Raise();
        return true;
    }

    /// <summary>Adds items to the selection (unknown identifiers are ignored).</summary>
    /// <param name="ids">The items to add.</param>
    /// <returns><see langword="true"/> when the selection changed.</returns>
    public bool AddRange(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var changed = false;
        foreach (var id in ids)
        {
            if (_owner.Find(id) is not null)
            {
                changed |= AddCore(id);
            }
        }

        if (changed)
        {
            Raise();
        }

        return changed;
    }

    /// <summary>Removes one item from the selection.</summary>
    /// <param name="id">The item.</param>
    /// <returns><see langword="true"/> when it was selected.</returns>
    public bool Deselect(Guid id)
    {
        if (!RemoveCore(id))
        {
            return false;
        }

        Raise();
        return true;
    }

    /// <summary>Selects every item, or every item on <paramref name="pageIndex"/> when given.</summary>
    /// <param name="pageIndex">The page to restrict to, or <see langword="null"/> for all pages.</param>
    /// <returns><see langword="true"/> when the selection changed.</returns>
    public bool SelectAll(int? pageIndex = null)
        => SetSelection(_owner.Items.Where(i => pageIndex is null || i.PageIndex == pageIndex).Select(i => i.Id));

    /// <summary>Clears the selection.</summary>
    /// <returns><see langword="true"/> when something was selected.</returns>
    public bool Clear()
    {
        if (_order.Count == 0)
        {
            return false;
        }

        _ids.Clear();
        _order.Clear();
        Raise();
        return true;
    }

    /// <summary>Drops identifiers that are no longer in the scene graph.</summary>
    internal void Prune()
    {
        var removed = _order.RemoveAll(id => _owner.Find(id) is null);
        if (removed == 0)
        {
            return;
        }

        _ids.RemoveWhere(id => _owner.Find(id) is null);
        Raise();
    }

    private bool AddCore(Guid id)
    {
        if (!_ids.Add(id))
        {
            return false;
        }

        _order.Add(id);
        return true;
    }

    private bool RemoveCore(Guid id)
    {
        if (!_ids.Remove(id))
        {
            return false;
        }

        _order.Remove(id);
        return true;
    }

    private void Raise() => SelectionChanged?.Invoke(this, EventArgs.Empty);
}
