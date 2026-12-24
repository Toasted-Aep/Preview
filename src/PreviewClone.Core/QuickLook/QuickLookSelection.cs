namespace PreviewClone.Core.QuickLook;

/// <summary>The files Quick Look goes through, and the one it shows. Immutable.</summary>
public sealed record QuickLookSelection
{
    private QuickLookSelection(IReadOnlyList<string> items, int index)
    {
        Items = items;
        Index = index;
    }

    /// <summary>Gets the files, the one selected last first.</summary>
    public IReadOnlyList<string> Items { get; }

    /// <summary>Gets the position of the file shown.</summary>
    public int Index { get; private init; }

    /// <summary>Gets the file shown.</summary>
    public string Current => Items[Index];

    /// <summary>Gets a value indicating whether there are several files (arrows, index sheet and slide show).</summary>
    public bool HasSeveral => Items.Count > 1;

    /// <summary>Gets a value indicating whether there is a file before the one shown.</summary>
    public bool CanGoBack => Index > 0;

    /// <summary>Gets a value indicating whether there is a file after the one shown.</summary>
    public bool CanGoForward => Index < Items.Count - 1;

    /// <summary>
    /// Creates a selection. It starts with the file selected last and goes on from there in the order of the folder, so that every
    /// file comes once and neighbours stay neighbours.
    /// </summary>
    /// <param name="files">The selected files in the order of the folder.</param>
    /// <param name="last">The file selected last (the one with the focus), or <see langword="null"/>.</param>
    /// <returns>The selection, or <see langword="null"/> without files.</returns>
    public static QuickLookSelection? Create(IEnumerable<string> files, string? last = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var items = files.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (items.Count == 0)
        {
            return null;
        }

        var start = last is null ? 0 : Math.Max(0, items.FindIndex(f => string.Equals(f, last, StringComparison.OrdinalIgnoreCase)));
        return new QuickLookSelection([.. items.Skip(start), .. items.Take(start)], 0);
    }

    /// <summary>Shows another file, but not beyond the first and the last one.</summary>
    /// <param name="steps">How many files forward; negative for back.</param>
    /// <returns>The new selection, or this one when nothing changes.</returns>
    public QuickLookSelection Move(int steps) => GoTo(Math.Clamp((long)Index + steps, 0, Items.Count - 1));

    /// <summary>Shows the next file of a slide show; after the last one it starts again.</summary>
    /// <returns>The new selection.</returns>
    public QuickLookSelection Advance() => GoTo((Index + 1) % Items.Count);

    /// <summary>Shows the file at a position (index sheet).</summary>
    /// <param name="index">The position.</param>
    /// <returns>The new selection.</returns>
    public QuickLookSelection GoTo(long index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Items.Count);
        return index == Index ? this : this with { Index = (int)index };
    }
}
