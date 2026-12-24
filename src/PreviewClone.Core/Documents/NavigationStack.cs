namespace PreviewClone.Core.Documents;

/// <summary>
/// A bounded browser-style history (Back/Forward hyperlink history). <see cref="Push"/> makes a new entry current and
/// discards the forward entries; when the capacity is exceeded the oldest entry is dropped.
/// </summary>
/// <typeparam name="T">The entry type.</typeparam>
public sealed class NavigationStack<T>
{
    /// <summary>The default capacity.</summary>
    public const int DefaultCapacity = 100;

    private readonly List<T> _entries = [];
    private int _index = -1;

    /// <summary>Initializes a new history.</summary>
    /// <param name="capacity">The maximum number of entries (≥ 1).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is less than 1.</exception>
    public NavigationStack(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
    }

    /// <summary>Raised after the history or the current position changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the maximum number of entries.</summary>
    public int Capacity { get; }

    /// <summary>Gets the number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>Gets the index of the current entry, or -1 when empty.</summary>
    public int CurrentIndex => _index;

    /// <summary>Gets a value indicating whether there is a current entry.</summary>
    public bool HasCurrent => _index >= 0;

    /// <summary>Gets the current entry, or <see langword="default"/> when empty.</summary>
    public T? Current => _index >= 0 ? _entries[_index] : default;

    /// <summary>Gets a value indicating whether <see cref="GoBack"/> is possible.</summary>
    public bool CanGoBack => _index > 0;

    /// <summary>Gets a value indicating whether <see cref="GoForward"/> is possible.</summary>
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;

    /// <summary>Gets the number of entries behind the current one.</summary>
    public int BackCount => Math.Max(0, _index);

    /// <summary>Gets the number of entries ahead of the current one.</summary>
    public int ForwardCount => _index < 0 ? 0 : _entries.Count - 1 - _index;

    /// <summary>Gets all entries, oldest first.</summary>
    public IReadOnlyList<T> Entries => _entries;

    /// <summary>Makes <paramref name="item"/> the current entry, discarding forward entries.</summary>
    /// <param name="item">The new entry.</param>
    public void Push(T item)
    {
        if (_index < _entries.Count - 1)
        {
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        }

        _entries.Add(item);
        if (_entries.Count > Capacity)
        {
            _entries.RemoveAt(0);
        }

        _index = _entries.Count - 1;
        OnChanged();
    }

    /// <summary>Replaces the current entry (e.g. to record the latest scroll position) or pushes when empty.</summary>
    /// <param name="item">The replacement.</param>
    public void ReplaceCurrent(T item)
    {
        if (_index < 0)
        {
            Push(item);
            return;
        }

        _entries[_index] = item;
        OnChanged();
    }

    /// <summary>Moves back one entry.</summary>
    /// <returns>The new current entry.</returns>
    /// <exception cref="InvalidOperationException"><see cref="CanGoBack"/> is <see langword="false"/>.</exception>
    public T GoBack()
    {
        if (!TryGoBack(out var item))
        {
            throw new InvalidOperationException("There is no entry to go back to.");
        }

        return item;
    }

    /// <summary>Moves forward one entry.</summary>
    /// <returns>The new current entry.</returns>
    /// <exception cref="InvalidOperationException"><see cref="CanGoForward"/> is <see langword="false"/>.</exception>
    public T GoForward()
    {
        if (!TryGoForward(out var item))
        {
            throw new InvalidOperationException("There is no entry to go forward to.");
        }

        return item;
    }

    /// <summary>Moves back one entry when possible.</summary>
    /// <param name="item">The new current entry.</param>
    /// <returns><see langword="true"/> when the position moved.</returns>
    public bool TryGoBack(out T item)
    {
        if (!CanGoBack)
        {
            item = default!;
            return false;
        }

        _index--;
        item = _entries[_index];
        OnChanged();
        return true;
    }

    /// <summary>Moves forward one entry when possible.</summary>
    /// <param name="item">The new current entry.</param>
    /// <returns><see langword="true"/> when the position moved.</returns>
    public bool TryGoForward(out T item)
    {
        if (!CanGoForward)
        {
            item = default!;
            return false;
        }

        _index++;
        item = _entries[_index];
        OnChanged();
        return true;
    }

    /// <summary>Removes every entry.</summary>
    public void Clear()
    {
        if (_entries.Count == 0)
        {
            return;
        }

        _entries.Clear();
        _index = -1;
        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
