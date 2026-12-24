namespace PreviewClone.Core.Vision;

/// <summary>A word position in a text layer: line index and word index within the line (ordered by reading order).</summary>
/// <param name="Line">The line index.</param>
/// <param name="Word">The word index within the line.</param>
public readonly record struct TextPosition(int Line, int Word) : IComparable<TextPosition>
{
    /// <inheritdoc />
    public int CompareTo(TextPosition other)
    {
        var c = Line.CompareTo(other.Line);
        return c != 0 ? c : Word.CompareTo(other.Word);
    }

    /// <summary>Compares positions.</summary>
    /// <param name="left">The left position.</param>
    /// <param name="right">The right position.</param>
    /// <returns>The result.</returns>
    public static bool operator <(TextPosition left, TextPosition right) => left.CompareTo(right) < 0;

    /// <summary>Compares positions.</summary>
    /// <param name="left">The left position.</param>
    /// <param name="right">The right position.</param>
    /// <returns>The result.</returns>
    public static bool operator >(TextPosition left, TextPosition right) => left.CompareTo(right) > 0;

    /// <summary>Compares positions.</summary>
    /// <param name="left">The left position.</param>
    /// <param name="right">The right position.</param>
    /// <returns>The result.</returns>
    public static bool operator <=(TextPosition left, TextPosition right) => left.CompareTo(right) <= 0;

    /// <summary>Compares positions.</summary>
    /// <param name="left">The left position.</param>
    /// <param name="right">The right position.</param>
    /// <returns>The result.</returns>
    public static bool operator >=(TextPosition left, TextPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>An inclusive range of words in reading order (<see cref="Start"/> ≤ <see cref="End"/>).</summary>
public readonly record struct TextRange
{
    /// <summary>Initializes a range; the endpoints are ordered automatically.</summary>
    /// <param name="a">One endpoint.</param>
    /// <param name="b">The other endpoint.</param>
    public TextRange(TextPosition a, TextPosition b)
    {
        Start = a <= b ? a : b;
        End = a <= b ? b : a;
    }

    /// <summary>Gets the first selected word.</summary>
    public TextPosition Start { get; }

    /// <summary>Gets the last selected word.</summary>
    public TextPosition End { get; }

    /// <summary>Returns whether a word is inside the range.</summary>
    /// <param name="position">The word.</param>
    /// <returns><see langword="true"/> when selected.</returns>
    public bool Contains(TextPosition position) => position >= Start && position <= End;
}
