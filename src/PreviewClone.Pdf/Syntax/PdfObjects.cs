using System.Globalization;
using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// A parsed PDF object (ISO 32000-1 §7.3). This small managed object model backs the sanitized garbage-collecting
/// rewrite and the raw-file inspection used by permanent redaction; it is independent of PDFium.
/// </summary>
internal abstract class PdfObject
{
    /// <summary>Gets a value indicating whether the object is the null object.</summary>
    public virtual bool IsNull => false;
}

/// <summary>The PDF null object.</summary>
internal sealed class PdfNull : PdfObject
{
    /// <summary>Gets the shared instance.</summary>
    public static PdfNull Instance { get; } = new();

    private PdfNull()
    {
    }

    /// <inheritdoc />
    public override bool IsNull => true;
}

/// <summary>A boolean.</summary>
internal sealed class PdfBoolean(bool value) : PdfObject
{
    /// <summary>Gets the true value.</summary>
    public static PdfBoolean True { get; } = new(true);

    /// <summary>Gets the false value.</summary>
    public static PdfBoolean False { get; } = new(false);

    /// <summary>Gets the value.</summary>
    public bool Value { get; } = value;
}

/// <summary>An integer or real number.</summary>
internal sealed class PdfNumber(double value, bool isInteger) : PdfObject
{
    /// <summary>Gets the value.</summary>
    public double Value { get; } = value;

    /// <summary>Gets a value indicating whether the token was written as an integer.</summary>
    public bool IsInteger { get; } = isInteger;

    /// <summary>Gets the value as a (saturated) 64-bit integer.</summary>
    public long AsLong => double.IsFinite(Value) ? (long)Math.Clamp(Math.Round(Value), long.MinValue, long.MaxValue) : 0;

    /// <summary>Formats a number the way the writer emits it (invariant, no exponent).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Format(double value)
    {
        if (!double.IsFinite(value))
        {
            return "0";
        }

        if (value == Math.Floor(value) && Math.Abs(value) < 1e15)
        {
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        }

        var text = value.ToString("0.##########", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }
}

/// <summary>A name (stored decoded, without the leading solidus).</summary>
internal sealed class PdfName(string value) : PdfObject
{
    /// <summary>Gets the decoded name.</summary>
    public string Value { get; } = value;

    /// <inheritdoc />
    public override string ToString() => "/" + Value;
}

/// <summary>A string (raw bytes; literal and hexadecimal forms are equivalent).</summary>
internal sealed class PdfString(byte[] bytes, bool wasHex) : PdfObject
{
    /// <summary>Gets the bytes.</summary>
    public byte[] Bytes { get; } = bytes;

    /// <summary>Gets a value indicating whether the source used the hexadecimal form.</summary>
    public bool WasHex { get; } = wasHex;

    /// <summary>Decodes the string as PDF text (UTF-16 or UTF-8 with a byte order mark, otherwise <c>PDFDocEncoding</c>).</summary>
    /// <returns>The text.</returns>
    public string ToText() => PdfTextEncoding.Decode(Bytes);
}

/// <summary>An array.</summary>
internal sealed class PdfArray : PdfObject
{
    /// <summary>Initializes an empty array.</summary>
    public PdfArray()
    {
        Items = [];
    }

    /// <summary>Initializes an array with items.</summary>
    /// <param name="items">The items.</param>
    public PdfArray(List<PdfObject> items)
    {
        Items = items;
    }

    /// <summary>Gets the items.</summary>
    public List<PdfObject> Items { get; }

    /// <summary>Gets the number of items.</summary>
    public int Count => Items.Count;

    /// <summary>Gets an item.</summary>
    /// <param name="index">The index.</param>
    public PdfObject this[int index] => Items[index];
}

/// <summary>A dictionary (insertion order is preserved for deterministic output).</summary>
internal sealed class PdfDictionary : PdfObject
{
    /// <summary>The size from which on keys are found through an index instead of a search (most dictionaries are small).</summary>
    private const int IndexedCount = 16;

    private readonly List<KeyValuePair<string, PdfObject>> _entries = [];
    private Dictionary<string, int>? _index;

    /// <summary>Gets the entries in insertion order.</summary>
    public IReadOnlyList<KeyValuePair<string, PdfObject>> Entries => _entries;

    /// <summary>Gets the number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>Gets or sets an entry (setting null removes it).</summary>
    /// <param name="key">The key (without solidus).</param>
    public PdfObject? this[string key]
    {
        get => IndexOf(key) is >= 0 and var index ? _entries[index].Value : null;

        set
        {
            var index = IndexOf(key);
            if (value is null)
            {
                if (index >= 0)
                {
                    _entries.RemoveAt(index);
                    _index = null;
                }

                return;
            }

            if (index >= 0)
            {
                _entries[index] = new(key, value);
            }
            else
            {
                _index?.Add(key, _entries.Count);
                _entries.Add(new(key, value));
            }
        }
    }

    /// <summary>Returns whether the key is present.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether it is present.</returns>
    public bool ContainsKey(string key) => IndexOf(key) >= 0;

    /// <summary>Returns the value of a name entry, or <see langword="null"/>.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The name.</returns>
    public string? GetName(string key) => this[key] is PdfName name ? name.Value : null;

    private int IndexOf(string key)
    {
        if (_entries.Count < IndexedCount)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key == key)
                {
                    return i;
                }
            }

            return -1;
        }

        if (_index is null)
        {
            _index = new Dictionary<string, int>(_entries.Count, StringComparer.Ordinal);
            for (var i = 0; i < _entries.Count; i++)
            {
                _index.Add(_entries[i].Key, i);
            }
        }

        return _index.TryGetValue(key, out var index) ? index : -1;
    }
}

/// <summary>An indirect reference <c>n g R</c>.</summary>
internal sealed class PdfReference(int number, int generation) : PdfObject
{
    /// <summary>Gets the object number.</summary>
    public int Number { get; } = number;

    /// <summary>Gets the generation number.</summary>
    public int Generation { get; } = generation;

    /// <inheritdoc />
    public override string ToString() => $"{Number} {Generation} R";
}

/// <summary>A stream: its dictionary plus the raw (still encoded) data.</summary>
internal sealed class PdfStream(PdfDictionary dictionary, byte[] rawData) : PdfObject
{
    /// <summary>Gets the stream dictionary.</summary>
    public PdfDictionary Dictionary { get; } = dictionary;

    /// <summary>Gets the raw, encoded stream data.</summary>
    public byte[] RawData { get; } = rawData;
}
