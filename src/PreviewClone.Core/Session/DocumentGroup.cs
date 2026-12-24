using System.Collections.Specialized;
using System.Collections.ObjectModel;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Session;

/// <summary>
/// A tab: one or more documents grouped in the sidebar, with a multi-selection and an active (displayed) item.
/// </summary>
/// <remarks>
/// <para>Invariants (maintained for every mutation, including direct changes to <see cref="Items"/>):</para>
/// <list type="bullet">
/// <item>Every selected id belongs to an item of <see cref="Items"/>.</item>
/// <item>The active item is selected, or the selection is empty.</item>
/// <item>Removing the active item activates a neighbour: the nearest remaining selected item (the following one on a
/// tie), otherwise the item that took its place (or the new last item), which then becomes the only selection.</item>
/// <item>The active item is <see langword="null"/> only when there is no item (or after an explicit
/// <c>ActiveItemId = null</c>).</item>
/// </list>
/// </remarks>
public sealed class DocumentGroup : ObservableModel
{
    private readonly HashSet<Guid> _selected = [];
    private readonly ReadOnlySet<Guid> _selectedView;
    private Guid? _activeItemId;
    private Guid? _anchorId;

    /// <summary>Initializes an empty group.</summary>
    /// <param name="groupId">The group identifier; a new one when omitted.</param>
    public DocumentGroup(Guid? groupId = null)
    {
        GroupId = groupId ?? Guid.NewGuid();
        _selectedView = new ReadOnlySet<Guid>(_selected);
        Items.CollectionChanged += OnItemsChanged;
    }

    /// <summary>Raised after the set of selected items changed.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Gets the group identifier.</summary>
    public Guid GroupId { get; }

    /// <summary>Gets the documents in sidebar order.</summary>
    public ObservableCollection<PreviewDocument> Items { get; } = [];

    /// <summary>Gets the selected document identifiers (read-only view).</summary>
    public IReadOnlySet<Guid> SelectedItemIds => _selectedView;

    /// <summary>Gets the selected documents in sidebar order.</summary>
    public IReadOnlyList<PreviewDocument> SelectedItems => Items.Where(d => _selected.Contains(d.Id)).ToArray();

    /// <summary>Gets a value indicating whether more than one item is selected (batch operations apply).</summary>
    public bool IsMultiSelection => _selected.Count > 1;

    /// <summary>
    /// Gets or sets the active (displayed) document identifier. Setting an unselected item replaces the selection with
    /// it; setting a selected item keeps the selection; setting <see langword="null"/> clears selection and activation.
    /// </summary>
    /// <exception cref="ArgumentException">The identifier does not belong to the group.</exception>
    public Guid? ActiveItemId
    {
        get => _activeItemId;
        set
        {
            if (value is { } id)
            {
                Activate(id);
                return;
            }

            var selectionChanged = _selected.Count > 0;
            _selected.Clear();
            _anchorId = null;
            SetActive(null);
            if (selectionChanged)
            {
                RaiseSelectionChanged();
            }
        }
    }

    /// <summary>Gets the active document, or <see langword="null"/>.</summary>
    public PreviewDocument? ActiveItem => _activeItemId is { } id ? Find(id) : null;

    /// <summary>Returns the document with <paramref name="id"/>, or <see langword="null"/>.</summary>
    /// <param name="id">The document identifier.</param>
    /// <returns>The document.</returns>
    public PreviewDocument? Find(Guid id) => Items.FirstOrDefault(d => d.Id == id);

    /// <summary>Returns the index of the document with <paramref name="id"/>, or -1.</summary>
    /// <param name="id">The document identifier.</param>
    /// <returns>The index.</returns>
    public int IndexOf(Guid id)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Appends a document.</summary>
    /// <param name="document">The document.</param>
    /// <param name="activate">Whether to make it the active, only selected item.</param>
    public void Add(PreviewDocument document, bool activate = true) => Insert(Items.Count, document, activate);

    /// <summary>Inserts a document at <paramref name="index"/>.</summary>
    /// <param name="index">The insertion index.</param>
    /// <param name="document">The document.</param>
    /// <param name="activate">Whether to make it the active, only selected item.</param>
    /// <exception cref="ArgumentException">A document with the same id is already in the group.</exception>
    public void Insert(int index, PreviewDocument document, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (IndexOf(document.Id) >= 0)
        {
            throw new ArgumentException("The document is already part of this group.", nameof(document));
        }

        Items.Insert(index, document);
        if (activate)
        {
            Select(document.Id, SelectionModifier.Replace);
        }
    }

    /// <summary>Removes the document with <paramref name="id"/> (the caller disposes it).</summary>
    /// <param name="id">The document identifier.</param>
    /// <returns><see langword="true"/> when a document was removed.</returns>
    public bool Remove(Guid id)
    {
        var index = IndexOf(id);
        if (index < 0)
        {
            return false;
        }

        Items.RemoveAt(index);
        return true;
    }

    /// <summary>Moves a document within the sidebar order (drag-reorder). Selection and activation are kept.</summary>
    /// <param name="fromIndex">The current index.</param>
    /// <param name="toIndex">The new index.</param>
    public void Move(int fromIndex, int toIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(fromIndex, Items.Count);
        ArgumentOutOfRangeException.ThrowIfNegative(toIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(toIndex, Items.Count);
        if (fromIndex != toIndex)
        {
            Items.Move(fromIndex, toIndex);
        }
    }

    /// <summary>Applies a sidebar click to the selection.</summary>
    /// <param name="id">The clicked document.</param>
    /// <param name="modifier">The click modifier.</param>
    /// <exception cref="ArgumentException">The identifier does not belong to the group.</exception>
    public void Select(Guid id, SelectionModifier modifier = SelectionModifier.Replace)
    {
        var index = IndexOf(id);
        if (index < 0)
        {
            throw new ArgumentException("The document does not belong to this group.", nameof(id));
        }

        var before = _selected.ToHashSet();
        switch (modifier)
        {
            case SelectionModifier.Toggle:
                _anchorId = id;
                if (_selected.Remove(id))
                {
                    if (_activeItemId == id && _selected.Count > 0)
                    {
                        SetActive(NearestSelected(index));
                    }
                }
                else
                {
                    _selected.Add(id);
                    SetActive(id);
                }

                break;

            case SelectionModifier.ExtendRange:
                var anchorIndex = _anchorId is { } anchor ? IndexOf(anchor) : -1;
                if (anchorIndex < 0)
                {
                    anchorIndex = _activeItemId is { } active ? IndexOf(active) : -1;
                }

                if (anchorIndex < 0)
                {
                    anchorIndex = index;
                    _anchorId = id;
                }

                _selected.Clear();
                for (var i = Math.Min(anchorIndex, index); i <= Math.Max(anchorIndex, index); i++)
                {
                    _selected.Add(Items[i].Id);
                }

                SetActive(id);
                break;

            default:
                _anchorId = id;
                _selected.Clear();
                _selected.Add(id);
                SetActive(id);
                break;
        }

        if (!before.SetEquals(_selected))
        {
            RaiseSelectionChanged();
        }
    }

    /// <summary>Makes a document active. A selected item keeps the selection; an unselected item replaces it.</summary>
    /// <param name="id">The document identifier.</param>
    /// <exception cref="ArgumentException">The identifier does not belong to the group.</exception>
    public void Activate(Guid id)
    {
        if (IndexOf(id) < 0)
        {
            throw new ArgumentException("The document does not belong to this group.", nameof(id));
        }

        if (_selected.Contains(id))
        {
            SetActive(id);
        }
        else
        {
            Select(id, SelectionModifier.Replace);
        }
    }

    /// <summary>Selects every document (the active item is kept, or the first item becomes active).</summary>
    public void SelectAll()
    {
        if (Items.Count == 0)
        {
            return;
        }

        var changed = _selected.Count != Items.Count;
        foreach (var item in Items)
        {
            _selected.Add(item.Id);
        }

        if (_activeItemId is null)
        {
            SetActive(Items[0].Id);
        }

        if (changed)
        {
            RaiseSelectionChanged();
        }
    }

    /// <summary>Clears the selection (the active item stays displayed).</summary>
    public void ClearSelection()
    {
        if (_selected.Count == 0)
        {
            return;
        }

        _selected.Clear();
        RaiseSelectionChanged();
    }

    private Guid? NearestSelected(int referenceIndex)
    {
        Guid? best = null;
        var bestScore = int.MaxValue;
        for (var i = 0; i < Items.Count; i++)
        {
            var id = Items[i].Id;
            if (!_selected.Contains(id))
            {
                continue;
            }

            // Following items win ties: distance d after the reference scores 2d, before it scores 2d - 1 + 2.
            var score = i >= referenceIndex ? 2 * (i - referenceIndex) : (2 * (referenceIndex - i)) + 1;
            if (score < bestScore)
            {
                bestScore = score;
                best = id;
            }
        }

        return best;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var selectionChanged = _selected.RemoveWhere(id => IndexOf(id) < 0) > 0;
        if (_anchorId is { } anchor && IndexOf(anchor) < 0)
        {
            _anchorId = null;
        }

        if (Items.Count == 0)
        {
            SetActive(null);
        }
        else if (_activeItemId is null)
        {
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } added && added[0] is PreviewDocument first)
            {
                // First document of an empty group: activate it so a displayed item always exists.
                _selected.Clear();
                _selected.Add(first.Id);
                selectionChanged = true;
                SetActive(first.Id);
            }
        }
        else if (IndexOf(_activeItemId.Value) < 0)
        {
            var removedIndex = e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace
                ? Math.Max(0, e.OldStartingIndex)
                : 0;
            if (_selected.Count > 0)
            {
                SetActive(NearestSelected(removedIndex));
            }
            else
            {
                var neighbour = Items[Math.Min(removedIndex, Items.Count - 1)];
                _selected.Add(neighbour.Id);
                selectionChanged = true;
                SetActive(neighbour.Id);
            }
        }

        if (selectionChanged)
        {
            RaiseSelectionChanged();
        }
    }

    private void SetActive(Guid? id)
    {
        if (SetProperty(ref _activeItemId, id, nameof(ActiveItemId)))
        {
            OnPropertyChanged(nameof(ActiveItem));
        }
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(IsMultiSelection));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
