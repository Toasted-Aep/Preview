using System.Globalization;
using System.Text;

namespace PreviewClone.QuickLook.Content;

/// <summary>Reads RTF documents: text, formatting, lists, tables and pictures. Objects of other programs are never opened.</summary>
public static class RtfReader
{
    private const int MostBlocks = 100_000; // paragraphs, and cells and rows of tables
    private const long LargestFile = 512 * 1024 * 1024;
    private const int DeepestGroup = 200;
    private const int SmallestPaper = 1000; // twips

    // Groups whose text is no content of the page.
    private static readonly HashSet<string> s_skipped = new(StringComparer.Ordinal)
    {
        "stylesheet", "info", "generator", "listtable", "listoverridetable", "rsidtbl", "xmlnstbl", "themedata", "colorschememapping", "latentstyles", "datastore",
        "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf", "footnote", "annotation", "object", "objdata", "fldinst", "pn", "revtbl",
        "filetbl", "mmathPr", "wgrffmtfilter", "bkmkstart", "bkmkend", "nonshppict", "xe", "tc", "pgdsctbl", "defchp", "defpap", "sp", "expandedcolortbl", "listpicture",
    };

    /// <summary>Reads a document.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The document.</returns>
    public static async Task<FlowDocument> ReadAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > LargestFile)
        {
            throw new InvalidDataException("The file is too large for a preview.");
        }

        var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return await Task.Run(() => Read(data, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Reads a document.</summary>
    /// <param name="data">The file.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The document.</returns>
    /// <exception cref="InvalidDataException">It is no RTF.</exception>
    public static FlowDocument Read(byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.AsSpan().StartsWith("{\\rtf"u8) ? new Parser(data, ct).Run() : throw new InvalidDataException("This is not an RTF file.");
    }

    private struct State
    {
        public string Destination;
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public bool Strike;
        public bool Hidden;
        public int Level;
        public double Size;
        public int Font;
        public int Color;
        public int Highlight;
        public FlowAlignment Alignment;
        public double Left;
        public double First;
        public double Before;
        public double After;
        public double Line;
        public bool InTable;
        public bool PageBefore;
        public int Outline;
        public int UnicodeSkip;
    }

    private sealed class Parser
    {
        private readonly byte[] _data;
        private readonly CancellationToken _ct;
        private readonly Stack<State> _stack = [];
        private readonly Dictionary<int, (string Name, int CodePage)> _fonts = [];
        private readonly List<int?> _colors = [];
        private readonly List<FlowBlock> _blocks = [];
        private readonly List<FlowRun> _runs = [];
        private readonly StringBuilder _text = new();
        private readonly List<byte> _bytes = [];
        private readonly StringBuilder _destination = new();
        private readonly List<FlowBlock> _cell = [];
        private readonly List<FlowTableCell> _row = [];
        private readonly List<FlowTableRow> _table = [];
        private readonly List<double> _edges = [];
        private readonly StringBuilder _picture = new();
        private State _state = new() { Destination = "text", Size = 16, Line = 1, UnicodeSkip = 1, Highlight = 0 };
        private double _pictureWidth;
        private double _pictureHeight;
        private double _scaleX = 1;
        private double _scaleY = 1;
        private bool _isKnownPicture;
        private int _skip;
        private int _font;
        private int _fontPage;
        private int _codePage = 1252;
        private int _red;
        private int _green;
        private int _blue;
        private bool _hasColor;
        private string? _marker;
        private string? _link;
        private int _linkDepth;
        private bool _pageBreak;
        private bool _isSectionStart; // nothing of the section was read yet
        private bool _isContinuous; // the section goes on on the same page
        private bool _tableStartsPage;
        private FlowAlignment _tableAlignment;
        private int _count;
        private double _width = 794;
        private double _height = 1123;
        private double _left = 120;
        private double _right = 120;
        private double _top = 96;
        private double _bottom = 96;

        public Parser(byte[] data, CancellationToken ct)
        {
            _data = data;
            _ct = ct;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public FlowDocument Run()
        {
            var i = 0;
            for (var step = 0; i < _data.Length && _count < MostBlocks; step++)
            {
                if ((step & 0xFFF) == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                }

                switch (_data[i])
                {
                    case (byte)'{':
                        FlushBytes();
                        FlushRun(); // what stands in front of a link is not part of it
                        i++;
                        if (_stack.Count >= DeepestGroup)
                        {
                            throw new InvalidDataException("The groups of the file are nested too deeply.");
                        }

                        _stack.Push(_state);
                        break;
                    case (byte)'}':
                        FlushBytes();
                        i++;
                        CloseGroup();
                        if (_stack.Count == 0)
                        {
                            i = _data.Length;
                        }

                        break;
                    case (byte)'\\':
                        i = ReadControl(i + 1);
                        break;
                    case (byte)'\r' or (byte)'\n':
                        i++;
                        break;
                    default:
                        AddByte(_data[i++]);
                        break;
                }
            }

            FlushBytes();
            if (_runs.Count > 0 || _text.Length > 0)
            {
                EndParagraph();
            }

            EndTable();
            return new FlowDocument(_blocks) { Page = new FlowPage(_width, _height, _left, _top, _right, _bottom), IsCut = _count >= MostBlocks };
        }

        private int ReadControl(int i)
        {
            if (i >= _data.Length)
            {
                return i;
            }

            var c = (char)_data[i];
            if (!char.IsAsciiLetter(c))
            {
                i++;
                switch (c)
                {
                    case '\'' when i + 1 < _data.Length:
                        var value = (Hex(_data[i]) << 4) | Hex(_data[i + 1]);
                        AddByte((byte)value);
                        return i + 2;
                    case '~':
                        FlushBytes();
                        AddText("\u00A0");
                        break;
                    case '_':
                        FlushBytes();
                        AddText("\u2011");
                        break;
                    case '-':
                        FlushBytes();
                        AddText("\u00AD");
                        break;
                    case '*':
                        FlushBytes();
                        // A group that a reader may ignore: only the ones that are known here have a meaning.
                        _state.Destination = "maybe";
                        break;
                    case '\r' or '\n':
                        FlushBytes();
                        EndParagraph();
                        break;
                    default:
                        AddByte((byte)c);
                        break;
                }

                return i;
            }

            var start = i;
            while (i < _data.Length && char.IsAsciiLetter((char)_data[i]) && i - start < 32)
            {
                i++;
            }

            var word = Encoding.ASCII.GetString(_data, start, i - start);
            int? number = null;
            var isNegative = i < _data.Length && _data[i] == '-';
            var digits = isNegative ? i + 1 : i;
            long n = 0;
            var end = digits;
            while (end < _data.Length && char.IsAsciiDigit((char)_data[end]) && end - digits < 10)
            {
                n = (n * 10) + (_data[end++] - '0');
            }

            if (end > digits)
            {
                number = (int)Math.Clamp(isNegative ? -n : n, int.MinValue, int.MaxValue);
                i = end;
            }

            if (i < _data.Length && _data[i] == ' ')
            {
                i++;
            }

            if (word == "bin" && number is > 0)
            {
                return (int)Math.Min(_data.Length, (long)i + number.Value); // raw bytes; pictures with them are rare and left out
            }

            if (word != "u")
            {
                FlushBytes();
            }

            Handle(word, number);
            return i;
        }

        private void Handle(string word, int? number)
        {
            var isOn = number is not 0;
            if (_state.Destination == "skip")
            {
                return;
            }

            if (_state.Destination == "maybe")
            {
                _state.Destination = word switch { "shppict" => "text", "fldinst" => "field", "pict" => "pict", _ => "skip" };
                if (_state.Destination == "skip")
                {
                    return;
                }
            }

            switch (word)
            {
                case "fonttbl" or "colortbl":
                    _state.Destination = word;
                    return;
                case "fldinst":
                    _state.Destination = "field";
                    _destination.Clear();
                    return;
                case "pntext" or "listtext":
                    FlushRun();
                    _state.Destination = "marker";
                    _destination.Clear();
                    return;
                case "pict":
                    FlushRun();
                    _state.Destination = "pict";
                    _picture.Clear();
                    (_pictureWidth, _pictureHeight, _scaleX, _scaleY, _isKnownPicture) = (0, 0, 1, 1, false);
                    return;
                case "ansicpg":
                    _codePage = number ?? 1252;
                    return;
                case "uc":
                    _state.UnicodeSkip = Math.Clamp(number ?? 1, 0, 10);
                    return;
                case "u" when number is { } code:
                    FlushBytes(keepSkip: true);
                    AddText(((char)(ushort)code).ToString());
                    _skip = _state.UnicodeSkip;
                    return;
            }

            if (s_skipped.Contains(word))
            {
                _state.Destination = "skip";
                return;
            }

            switch (_state.Destination)
            {
                case "fonttbl":
                    if (word == "f")
                    {
                        _font = number ?? 0;
                        _fontPage = 0;
                        _destination.Clear();
                    }
                    else if (word == "fcharset")
                    {
                        _fontPage = CodePageOf(number ?? 0);
                    }

                    return;
                case "colortbl":
                    _hasColor |= word is "red" or "green" or "blue";
                    _ = word switch { "red" => _red = number ?? 0, "green" => _green = number ?? 0, "blue" => _blue = number ?? 0, _ => 0 };
                    return;
                case "pict":
                    switch (word)
                    {
                        case "pngblip" or "jpegblip":
                            _isKnownPicture = true;
                            break;
                        case "picwgoal":
                            _pictureWidth = OfficeXml.Twips(number);
                            break;
                        case "pichgoal":
                            _pictureHeight = OfficeXml.Twips(number);
                            break;
                        case "picscalex":
                            _scaleX = (number ?? 100) / 100.0;
                            break;
                        case "picscaley":
                            _scaleY = (number ?? 100) / 100.0;
                            break;
                    }

                    return;
            }

            switch (word)
            {
                case "par":
                    EndParagraph();
                    break;
                case "line":
                    AddText("\n");
                    break;
                case "tab":
                    AddText("\t");
                    break;
                case "page":
                    if (_runs.Count > 0 || _text.Length > 0)
                    {
                        EndParagraph();
                    }

                    if (!_state.InTable)
                    {
                        EndTable(); // another table can follow
                    }

                    _pageBreak = true;
                    _isSectionStart = false; // this break stays, whatever the section says
                    break;
                case "sect" when _blocks.Count > 0 || _table.Count > 0 || _runs.Count > 0 || _text.Length > 0:
                    EndParagraph();
                    _isSectionStart = true;
                    _pageBreak = !_isContinuous; // the next section is like this one, unless it says something else
                    break;
                case "sectd" or "sbknone" or "sbkcol" or "sbkpage" or "sbkeven" or "sbkodd":
                    _isContinuous = word == "sbknone";
                    _pageBreak = _isSectionStart ? !_isContinuous : _pageBreak;
                    break;
                case "emdash":
                    AddText("—");
                    break;
                case "endash":
                    AddText("–");
                    break;
                case "bullet":
                    AddText("•");
                    break;
                case "lquote":
                    AddText("‘");
                    break;
                case "rquote":
                    AddText("’");
                    break;
                case "ldblquote":
                    AddText("“");
                    break;
                case "rdblquote":
                    AddText("”");
                    break;
                case "plain":
                    FlushRun();
                    (_state.Bold, _state.Italic, _state.Underline, _state.Strike, _state.Hidden, _state.Level, _state.Size, _state.Color, _state.Highlight) = (false, false, false, false, false, 0, 16, 0, 0);
                    break;
                case "b":
                    FlushRun();
                    _state.Bold = isOn;
                    break;
                case "i":
                    FlushRun();
                    _state.Italic = isOn;
                    break;
                case "ul" or "uld" or "uldb" or "ulw":
                    FlushRun();
                    _state.Underline = isOn;
                    break;
                case "ulnone":
                    FlushRun();
                    _state.Underline = false;
                    break;
                case "strike" or "striked":
                    FlushRun();
                    _state.Strike = isOn;
                    break;
                case "v":
                    FlushRun();
                    _state.Hidden = isOn;
                    break;
                case "super" or "sub" or "nosupersub":
                    FlushRun();
                    _state.Level = word == "super" ? 1 : word == "sub" ? -1 : 0;
                    break;
                case "fs":
                    FlushRun();
                    _state.Size = Math.Clamp((number ?? 24) / 2.0 * 96 / 72, 4, 400);
                    break;
                case "f":
                    FlushRun();
                    _state.Font = number ?? 0;
                    break;
                case "deff":
                    _state.Font = number ?? 0;
                    break;
                case "cf":
                    FlushRun();
                    _state.Color = number ?? 0;
                    break;
                case "highlight" or "cb" or "chcbpat":
                    FlushRun();
                    _state.Highlight = number ?? 0;
                    break;
                case "pard":
                    (_state.Alignment, _state.Left, _state.First, _state.Before, _state.After, _state.Line, _state.InTable, _state.PageBefore, _state.Outline) = (FlowAlignment.Left, 0, 0, 0, 0, 1, false, false, 0);
                    break;
                case "ql":
                    _state.Alignment = FlowAlignment.Left;
                    break;
                case "qc":
                    _state.Alignment = FlowAlignment.Center;
                    break;
                case "qr":
                    _state.Alignment = FlowAlignment.Right;
                    break;
                case "qj":
                    _state.Alignment = FlowAlignment.Justify;
                    break;
                case "li":
                    _state.Left = OfficeXml.Twips(number);
                    break;
                case "fi":
                    _state.First = OfficeXml.Twips(number);
                    break;
                case "sb":
                    _state.Before = OfficeXml.Twips(number);
                    break;
                case "sa":
                    _state.After = OfficeXml.Twips(number);
                    break;
                case "sl":
                    _state.Line = number is > 0 ? Math.Clamp(number.Value / 240.0, 0.5, 5) : 1;
                    break;
                case "pagebb":
                    _state.PageBefore = isOn;
                    break;
                case "outlinelevel":
                    _state.Outline = number is >= 0 and < 6 ? number.Value + 1 : 0;
                    break;
                case "intbl":
                    _state.InTable = true;
                    break;
                case "trowd":
                    _edges.Clear();
                    _tableAlignment = FlowAlignment.Left;
                    break;
                case "trqc":
                    _tableAlignment = FlowAlignment.Center;
                    break;
                case "trqr":
                    _tableAlignment = FlowAlignment.Right;
                    break;
                case "cellx":
                    _edges.Add(OfficeXml.Twips(number));
                    break;
                case "cell":
                    _state.InTable = true;
                    EndParagraph();
                    _row.Add(new FlowTableCell([.. _cell]));
                    _cell.Clear();
                    break;
                case "row":
                    if (_row.Count > 0)
                    {
                        _count++;
                        _table.Add(new FlowTableRow([.. _row]));
                        _row.Clear();
                    }

                    break;
                case "paperw" when number > SmallestPaper:
                    _width = OfficeXml.Twips(number);
                    break;
                case "paperh" when number > SmallestPaper:
                    _height = OfficeXml.Twips(number);
                    break;
                case "margl":
                    _left = Margin(number);
                    break;
                case "margr":
                    _right = Margin(number);
                    break;
                case "margt":
                    _top = Margin(number);
                    break;
                case "margb":
                    _bottom = Margin(number);
                    break;
            }
        }

        private void CloseGroup()
        {
            if (_stack.Count == 0)
            {
                return;
            }

            var before = _stack.Pop();
            if (_state.Destination != before.Destination)
            {
                switch (_state.Destination)
                {
                    case "marker":
                        _marker = _destination.ToString().Trim() is { Length: > 0 } marker ? marker : null;
                        break;
                    case "field":
                        var instruction = _destination.ToString();
                        var quote = instruction.IndexOf('"', StringComparison.Ordinal);
                        if (instruction.Contains("HYPERLINK", StringComparison.OrdinalIgnoreCase) && quote >= 0 && instruction.IndexOf('"', quote + 1) is > 0 and var close)
                        {
                            _link = instruction[(quote + 1)..close];
                            _linkDepth = _stack.Count;
                        }

                        break;
                    case "pict" when before.Destination != "pict":
                        AddPicture();
                        break;
                }
            }

            if (_link is not null && _stack.Count < _linkDepth)
            {
                FlushRun();
                _link = null;
            }

            if (_state.Destination == "text")
            {
                FlushRun();
            }

            _state = before;
        }

        private void AddPicture()
        {
            if (!_isKnownPicture || _picture.Length < 16 || _state.Hidden)
            {
                return;
            }

            try
            {
                var data = Convert.FromHexString(_picture.Length % 2 == 0 ? _picture.ToString() : _picture.ToString(0, _picture.Length - 1));
                _runs.Add(new FlowRun(string.Empty) { Image = new FlowImage(data, null, string.Empty, _pictureWidth * _scaleX, _pictureHeight * _scaleY), Link = _link });
            }
            catch (FormatException)
            {
                // A damaged picture; the text goes on.
            }
        }

        private void AddByte(byte value)
        {
            if (_skip > 0)
            {
                _skip--;
                return;
            }

            switch (_state.Destination)
            {
                case "skip" or "maybe":
                    return;
                case "pict":
                    if (char.IsAsciiHexDigit((char)value))
                    {
                        _picture.Append((char)value);
                    }

                    return;
                case "colortbl":
                    if (value == ';')
                    {
                        _colors.Add(_hasColor ? (Math.Clamp(_red, 0, 255) << 16) | (Math.Clamp(_green, 0, 255) << 8) | Math.Clamp(_blue, 0, 255) : null);
                        (_red, _green, _blue, _hasColor) = (0, 0, 0, false);
                    }

                    return;
                case "fonttbl":
                    if (value == ';')
                    {
                        FlushBytes();
                        _fonts[_font] = (_destination.ToString().Trim(), _fontPage);
                        _destination.Clear();
                        return;
                    }

                    break;
            }

            _bytes.Add(value);
        }

        private void FlushBytes(bool keepSkip = false)
        {
            if (!keepSkip)
            {
                _skip = 0;
            }

            if (_bytes.Count == 0)
            {
                return;
            }

            var page = _fonts.TryGetValue(_state.Font, out var font) && font.CodePage != 0 ? font.CodePage : _codePage;
            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(page);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                encoding = Encoding.Latin1;
            }

            var text = encoding.GetString([.. _bytes]);
            _bytes.Clear();
            AddText(text);
        }

        private void AddText(string text)
        {
            switch (_state.Destination)
            {
                case "text":
                    _text.Append(text);
                    break;
                case "marker" or "field" or "fonttbl":
                    _destination.Append(text);
                    break;
            }
        }

        private void FlushRun()
        {
            if (_text.Length > 0 && _state.Destination is "text")
            {
                if (!_state.Hidden)
                {
                    Add(new FlowRun(_text.ToString())
                    {
                        IsBold = _state.Bold,
                        IsItalic = _state.Italic,
                        IsUnderlined = _state.Underline,
                        IsStruck = _state.Strike,
                        Level = _state.Level,
                        Size = _state.Size,
                        Font = _fonts.TryGetValue(_state.Font, out var font) && font.Name.Length > 0 ? font.Name : null,
                        Color = _colors.ElementAtOrDefault(_state.Color),
                        Highlight = _state.Highlight > 0 ? _colors.ElementAtOrDefault(_state.Highlight) : null,
                        Link = _link,
                    });
                }

                _text.Clear();
            }
        }

        // Programs put every few words into a group of their own, even when all of them look the same.
        private void Add(FlowRun run)
        {
            if (_runs.Count > 0 && _runs[^1] is { Image: null } last && last.Text.Length < 4096 && last with { Text = run.Text } == run)
            {
                _runs[^1] = run with { Text = last.Text + run.Text };
            }
            else
            {
                _runs.Add(run);
            }
        }

        private void EndParagraph()
        {
            _count++;
            FlushRun();
            var paragraph = new FlowParagraph(_runs.Count > 0 ? [.. _runs] : [new FlowRun(string.Empty) { Size = _state.Size }])
            {
                Alignment = _state.Alignment,
                Indent = Math.Clamp(_state.Left, 0, 500),
                FirstLine = _state.First,
                SpaceBefore = _state.Before,
                SpaceAfter = _state.After,
                LineHeight = _state.Line,
                StartsPage = _pageBreak || _state.PageBefore,
                Heading = _state.Outline,
                Marker = _marker,
            };
            _runs.Clear();
            _marker = null;
            if (_state.InTable)
            {
                // A break inside the first row does not move the table; one in front of it does.
                _tableStartsPage |= _table.Count == 0 && _cell.Count == 0 && (_state.PageBefore || (_pageBreak && _row.Count == 0));
                _cell.Add(paragraph);
                _pageBreak = _isSectionStart = false;
                return;
            }

            _pageBreak = _isSectionStart = false;
            EndTable();
            _blocks.Add(paragraph);
        }

        private void EndTable()
        {
            if (_table.Count > 0)
            {
                var widths = _edges.Select((edge, i) => Math.Max(8, edge - (i == 0 ? 0 : _edges[i - 1]))).ToArray();
                _blocks.Add(new FlowTable([.. _table]) { Widths = widths, Alignment = _tableAlignment, StartsPage = _tableStartsPage });
                _table.Clear();
                _tableStartsPage = false;
            }
        }

        /// <summary>An exact margin is stored as a negative number.</summary>
        private static double Margin(int? twips) => Math.Clamp(Math.Abs(OfficeXml.Twips(twips)), 0, 300);

        private static int Hex(byte value) => char.IsAsciiHexDigit((char)value) ? Convert.ToInt32(((char)value).ToString(), 16) : 0;

        private static int CodePageOf(int charset) => charset switch
        {
            0 => 1252,
            128 => 932,
            129 => 949,
            134 => 936,
            136 => 950,
            161 => 1253,
            162 => 1254,
            163 => 1258,
            177 => 1255,
            178 => 1256,
            186 => 1257,
            204 => 1251,
            222 => 874,
            238 => 1250,
            _ => 0,
        };
    }
}
