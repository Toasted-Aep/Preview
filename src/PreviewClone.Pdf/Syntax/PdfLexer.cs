using System.Globalization;
using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>The kind of a lexical token (ISO 32000-1 §7.2).</summary>
internal enum PdfTokenKind
{
    /// <summary>End of input.</summary>
    End,

    /// <summary>An integer or real number.</summary>
    Number,

    /// <summary>A name (<c>/Name</c>).</summary>
    Name,

    /// <summary>A literal or hexadecimal string.</summary>
    String,

    /// <summary><c>[</c>.</summary>
    ArrayStart,

    /// <summary><c>]</c>.</summary>
    ArrayEnd,

    /// <summary><c>&lt;&lt;</c>.</summary>
    DictStart,

    /// <summary><c>&gt;&gt;</c>.</summary>
    DictEnd,

    /// <summary>A bare keyword (<c>obj</c>, <c>R</c>, <c>true</c>, a content operator, ...).</summary>
    Keyword,
}

/// <summary>
/// A tolerant tokenizer and object parser over a byte buffer, shared by the file reader (indirect objects, xref,
/// trailers, object streams) and the content-stream parser.
/// </summary>
internal sealed class PdfLexer
{
    private const int MaxNesting = 512;
    private readonly byte[] _data;
    private readonly int _end;
    private readonly PdfWorkBudget? _budget;

    /// <summary>Initializes a lexer over a buffer.</summary>
    /// <param name="data">The bytes.</param>
    /// <param name="start">The start position.</param>
    /// <param name="end">The end position (exclusive), or −1 for the whole buffer.</param>
    /// <param name="budget">The budget every token is taken from, or <see langword="null"/>.</param>
    public PdfLexer(byte[] data, int start = 0, int end = -1, PdfWorkBudget? budget = null)
    {
        _data = data;
        _budget = budget;
        _end = end < 0 ? data.Length : Math.Min(end, data.Length);
        Position = Math.Clamp(start, 0, _end);
    }

    /// <summary>Gets or sets the current position.</summary>
    public int Position { get; set; }

    /// <summary>Gets the end position (exclusive).</summary>
    public int End => _end;

    /// <summary>Gets the underlying buffer.</summary>
    public byte[] Data => _data;

    /// <summary>Gets the kind of the last token read.</summary>
    public PdfTokenKind Kind { get; private set; }

    /// <summary>Gets the numeric value of the last number token.</summary>
    public double NumberValue { get; private set; }

    /// <summary>Gets a value indicating whether the last number token was an integer.</summary>
    public bool NumberIsInteger { get; private set; }

    /// <summary>Gets the text of the last name or keyword token.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>Gets the bytes of the last string token.</summary>
    public byte[] StringBytes { get; private set; } = [];

    /// <summary>Gets a value indicating whether the last string token was hexadecimal.</summary>
    public bool StringWasHex { get; private set; }

    /// <summary>Gets the start position of the last token.</summary>
    public int TokenStart { get; private set; }

    /// <summary>Returns whether a byte is PDF white space.</summary>
    /// <param name="b">The byte.</param>
    /// <returns>Whether it is white space.</returns>
    public static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    /// <summary>Returns whether a byte is a PDF delimiter.</summary>
    /// <param name="b">The byte.</param>
    /// <returns>Whether it is a delimiter.</returns>
    public static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    /// <summary>Skips white space and comments.</summary>
    public void SkipWhite()
    {
        while (Position < _end)
        {
            var b = _data[Position];
            if (IsWhite(b))
            {
                Position++;
            }
            else if (b == '%')
            {
                while (Position < _end && _data[Position] is not 10 and not 13)
                {
                    Position++;
                }
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>Reads the next token.</summary>
    /// <returns>The token kind.</returns>
    public PdfTokenKind Next()
    {
        var start = Position;
        var kind = ReadToken();
        _budget?.SpendBytes(Position - start);
        return kind;
    }

    private PdfTokenKind ReadToken()
    {
        SkipWhite();
        TokenStart = Position;
        if (Position >= _end)
        {
            return Kind = PdfTokenKind.End;
        }

        var b = _data[Position];
        switch (b)
        {
            case (byte)'[':
                Position++;
                return Kind = PdfTokenKind.ArrayStart;
            case (byte)']':
                Position++;
                return Kind = PdfTokenKind.ArrayEnd;
            case (byte)'{' or (byte)'}':
                // PostScript calculator braces only occur inside type 4 function streams; treat them as keywords.
                Position++;
                Text = ((char)b).ToString();
                return Kind = PdfTokenKind.Keyword;
            case (byte)'/':
                Position++;
                Text = ReadName();
                return Kind = PdfTokenKind.Name;
            case (byte)'(':
                Position++;
                StringBytes = ReadLiteralString();
                StringWasHex = false;
                return Kind = PdfTokenKind.String;
            case (byte)'<':
                if (Position + 1 < _end && _data[Position + 1] == '<')
                {
                    Position += 2;
                    return Kind = PdfTokenKind.DictStart;
                }

                Position++;
                StringBytes = ReadHexString();
                StringWasHex = true;
                return Kind = PdfTokenKind.String;
            case (byte)'>':
                Position += Position + 1 < _end && _data[Position + 1] == '>' ? 2 : 1;
                return Kind = PdfTokenKind.DictEnd;
            case (byte)')':
                Position++;
                Text = ")";
                return Kind = PdfTokenKind.Keyword;
        }

        if (b is (byte)'+' or (byte)'-' or (byte)'.' || (b >= '0' && b <= '9'))
        {
            if (TryReadNumber())
            {
                return Kind = PdfTokenKind.Number;
            }
        }

        var start = Position;
        while (Position < _end && !IsWhite(_data[Position]) && !IsDelimiter(_data[Position]))
        {
            Position++;
        }

        if (Position == start)
        {
            Position++;
        }

        Text = Encoding.Latin1.GetString(_data, start, Position - start);
        return Kind = PdfTokenKind.Keyword;
    }

    /// <summary>Parses one direct object (references <c>n g R</c> are recognised).</summary>
    /// <returns>The object, or <see langword="null"/> at end of input or on a stray closing token.</returns>
    public PdfObject? ReadObject() => ReadObject(0);

    /// <summary>Reads an unsigned integer token at the current position, or returns −1.</summary>
    /// <returns>The value.</returns>
    public long ReadInteger()
    {
        var save = Position;
        if (Next() == PdfTokenKind.Number && NumberIsInteger)
        {
            return (long)NumberValue;
        }

        Position = save;
        return -1;
    }

    /// <summary>Returns whether the next token is the given keyword (consuming it only when it is).</summary>
    /// <param name="keyword">The keyword.</param>
    /// <returns>Whether it matched.</returns>
    public bool TryKeyword(string keyword)
    {
        var save = Position;
        if (Next() == PdfTokenKind.Keyword && Text == keyword)
        {
            return true;
        }

        Position = save;
        return false;
    }

    private PdfObject? ReadObject(int depth)
    {
        if (depth > MaxNesting)
        {
            throw new InvalidDataException("PDF objects are nested too deeply.");
        }

        switch (Next())
        {
            case PdfTokenKind.End:
                return null;
            case PdfTokenKind.Number:
                {
                    var value = NumberValue;
                    var isInteger = NumberIsInteger;
                    if (isInteger && value >= 0)
                    {
                        // Look ahead for "gen R".
                        var save = Position;
                        if (Next() == PdfTokenKind.Number && NumberIsInteger && NumberValue >= 0)
                        {
                            var generation = NumberValue;
                            if (Next() == PdfTokenKind.Keyword && Text == "R")
                            {
                                return new PdfReference((int)Math.Min(value, int.MaxValue), (int)Math.Min(generation, int.MaxValue));
                            }
                        }

                        Position = save;
                    }

                    return new PdfNumber(value, isInteger);
                }

            case PdfTokenKind.Name:
                return new PdfName(Text);
            case PdfTokenKind.String:
                return new PdfString(StringBytes, StringWasHex);
            case PdfTokenKind.ArrayStart:
                {
                    var items = new List<PdfObject>();
                    while (true)
                    {
                        var save = Position;
                        var kind = Next();
                        if (kind is PdfTokenKind.ArrayEnd or PdfTokenKind.End)
                        {
                            break;
                        }

                        if (kind == PdfTokenKind.DictEnd || (kind == PdfTokenKind.Keyword && Text is "endobj" or "stream" or "endstream"))
                        {
                            Position = save;
                            break;
                        }

                        Position = save;
                        if (ReadObject(depth + 1) is { } item)
                        {
                            items.Add(item);
                        }
                    }

                    return new PdfArray(items);
                }

            case PdfTokenKind.DictStart:
                {
                    var dictionary = new PdfDictionary();
                    while (true)
                    {
                        var save = Position;
                        var kind = Next();
                        if (kind is PdfTokenKind.DictEnd or PdfTokenKind.End)
                        {
                            break;
                        }

                        if (kind != PdfTokenKind.Name)
                        {
                            if (kind == PdfTokenKind.Keyword && Text is "endobj" or "stream" or "endstream")
                            {
                                Position = save;
                                break;
                            }

                            continue; // Skip junk between entries.
                        }

                        var key = Text;
                        var valueStart = Position;
                        var valueKind = Next();
                        if (valueKind is PdfTokenKind.DictEnd or PdfTokenKind.End)
                        {
                            dictionary[key] = PdfNull.Instance;
                            break;
                        }

                        Position = valueStart;
                        dictionary[key] = ReadObject(depth + 1) ?? PdfNull.Instance;
                    }

                    return dictionary;
                }

            case PdfTokenKind.Keyword:
                return Text switch
                {
                    "true" => PdfBoolean.True,
                    "false" => PdfBoolean.False,
                    "null" => PdfNull.Instance,
                    _ => new PdfKeyword(Text),
                };
            default:
                return null;
        }
    }

    private bool TryReadNumber()
    {
        var start = Position;
        var p = Position;
        if (p < _end && _data[p] is (byte)'+' or (byte)'-')
        {
            p++;
        }

        var digits = 0;
        var dot = false;
        while (p < _end)
        {
            var c = _data[p];
            if (c >= '0' && c <= '9')
            {
                digits++;
            }
            else if (c == '.' && !dot)
            {
                dot = true;
            }
            else if (c is (byte)'-' or (byte)'+' && p > start && digits == 0 && !dot)
            {
                // Tolerate "--5" style garbage by treating it as part of the sign run.
            }
            else
            {
                break;
            }

            p++;
        }

        if (digits == 0)
        {
            return false;
        }

        var text = Encoding.Latin1.GetString(_data, start, p - start).Replace("--", "-", StringComparison.Ordinal);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            value = 0;
        }

        Position = p;
        NumberValue = value;
        NumberIsInteger = !dot;
        return true;
    }

    private string ReadName()
    {
        var builder = new List<byte>();
        while (Position < _end)
        {
            var c = _data[Position];
            if (IsWhite(c) || IsDelimiter(c))
            {
                break;
            }

            if (c == '#' && Position + 2 < _end && IsHex(_data[Position + 1]) && IsHex(_data[Position + 2]))
            {
                builder.Add((byte)((HexValue(_data[Position + 1]) << 4) | HexValue(_data[Position + 2])));
                Position += 3;
                continue;
            }

            builder.Add(c);
            Position++;
        }

        return Encoding.Latin1.GetString(builder.ToArray());
    }

    private byte[] ReadLiteralString()
    {
        var output = new List<byte>();
        var depth = 1;
        while (Position < _end)
        {
            var c = _data[Position++];
            if (c == '\\')
            {
                if (Position >= _end)
                {
                    break;
                }

                var e = _data[Position++];
                switch (e)
                {
                    case (byte)'n': output.Add(10); break;
                    case (byte)'r': output.Add(13); break;
                    case (byte)'t': output.Add(9); break;
                    case (byte)'b': output.Add(8); break;
                    case (byte)'f': output.Add(12); break;
                    case 13:
                        if (Position < _end && _data[Position] == 10)
                        {
                            Position++;
                        }

                        break;
                    case 10:
                        break;
                    default:
                        if (e >= '0' && e <= '7')
                        {
                            var value = e - '0';
                            for (var i = 0; i < 2 && Position < _end && _data[Position] >= '0' && _data[Position] <= '7'; i++)
                            {
                                value = (value * 8) + (_data[Position++] - '0');
                            }

                            output.Add((byte)value);
                        }
                        else
                        {
                            output.Add(e);
                        }

                        break;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    break;
                }
            }

            output.Add(c);
        }

        return output.ToArray();
    }

    private byte[] ReadHexString()
    {
        var output = new List<byte>();
        var high = -1;
        while (Position < _end)
        {
            var c = _data[Position++];
            if (c == '>')
            {
                break;
            }

            if (!IsHex(c))
            {
                continue;
            }

            if (high < 0)
            {
                high = HexValue(c);
            }
            else
            {
                output.Add((byte)((high << 4) | HexValue(c)));
                high = -1;
            }
        }

        if (high >= 0)
        {
            output.Add((byte)(high << 4));
        }

        return output.ToArray();
    }

    /// <summary>Returns whether a byte is a hexadecimal digit.</summary>
    /// <param name="c">The byte.</param>
    /// <returns>Whether it is a hex digit.</returns>
    public static bool IsHex(byte c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    /// <summary>Returns the value of a hexadecimal digit.</summary>
    /// <param name="c">The digit.</param>
    /// <returns>The value.</returns>
    public static int HexValue(byte c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
}

/// <summary>A bare keyword appearing where an object was expected (content operators, <c>obj</c>, <c>stream</c>, ...).</summary>
internal sealed class PdfKeyword(string text) : PdfObject
{
    /// <summary>Gets the keyword.</summary>
    public string Text { get; } = text;
}
