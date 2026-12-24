using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace PreviewClone.QuickLook.Content;

/// <summary>How the content of a cell is placed.</summary>
public enum SheetAlignment
{
    /// <summary>Numbers at the right, everything else at the left.</summary>
    General,

    /// <summary>At the left.</summary>
    Left,

    /// <summary>In the middle.</summary>
    Center,

    /// <summary>At the right.</summary>
    Right,
}

/// <summary>The look of a cell.</summary>
/// <param name="IsBold">Bold.</param>
/// <param name="IsItalic">Italic.</param>
/// <param name="IsUnderlined">Underlined.</param>
/// <param name="IsStruck">Struck out.</param>
/// <param name="Size">The size of the text in DIP.</param>
/// <param name="Color">The colour of the text as 0xRRGGBB, or <see langword="null"/>.</param>
/// <param name="Fill">The colour behind it, or <see langword="null"/>.</param>
/// <param name="Alignment">The place.</param>
/// <param name="Wraps">Whether the text goes on in a further line.</param>
/// <param name="HasBorder">Whether the cell has lines around it.</param>
public sealed record SheetStyle(bool IsBold, bool IsItalic, bool IsUnderlined, bool IsStruck, double Size, int? Color, int? Fill, SheetAlignment Alignment, bool Wraps, bool HasBorder)
{
    /// <summary>Gets the look of a cell without one.</summary>
    public static SheetStyle Default { get; } = new(false, false, false, false, 14.5, null, null, SheetAlignment.General, false, false);
}

/// <summary>A cell.</summary>
/// <param name="Text">What it shows.</param>
/// <param name="IsNumber">Whether it is a number or a date.</param>
/// <param name="Style">Its look.</param>
/// <param name="Color">A colour that depends on the value, or <see langword="null"/>.</param>
/// <param name="Plain">The value of a number without a format, which can be shown with fewer digits; otherwise NaN.</param>
public readonly record struct SheetCell(string Text, bool IsNumber, SheetStyle Style, int? Color = null, double Plain = double.NaN);

/// <summary>Cells that are shown as one.</summary>
/// <param name="Row">The first row, from 0.</param>
/// <param name="Column">The first column, from 0.</param>
/// <param name="LastRow">The last row.</param>
/// <param name="LastColumn">The last column.</param>
public readonly record struct SheetRange(int Row, int Column, int LastRow, int LastColumn);

/// <summary>A sheet of a workbook.</summary>
public sealed class Sheet
{
    private readonly Dictionary<int, SheetCell?[]> _rows;
    private readonly Dictionary<int, double> _heights;
    private readonly Dictionary<int, double> _widths;

    internal Sheet(Dictionary<int, SheetCell?[]> rows, Dictionary<int, double> widths, Dictionary<int, double> heights, IReadOnlyList<SheetRange> merged, bool isCut)
    {
        _rows = rows;
        _widths = widths;
        _heights = heights;
        Merged = merged;
        IsCut = isCut;
        RowCount = rows.Count == 0 ? 0 : rows.Keys.Max() + 1;
        ColumnCount = rows.Count == 0 ? 0 : rows.Values.Max(r => r.Length);
        var (mostRows, mostColumns) = (RowCount + 1000, ColumnCount + 100);
        foreach (var range in merged)
        {
            RowCount = Math.Max(RowCount, Math.Min(range.LastRow + 1, mostRows));
            ColumnCount = Math.Max(ColumnCount, Math.Min(range.LastColumn + 1, mostColumns));
        }
    }

    /// <summary>The most rows of a sheet.</summary>
    internal const int MostRows = 1_048_576;

    /// <summary>The most columns of a sheet.</summary>
    internal const int MostColumns = 16_384;

    /// <summary>Gets the number of rows with content.</summary>
    public int RowCount { get; }

    /// <summary>Gets the number of columns with content.</summary>
    public int ColumnCount { get; }

    /// <summary>Gets the merged cells.</summary>
    public IReadOnlyList<SheetRange> Merged { get; }

    /// <summary>Gets a value indicating whether the sheet has more cells than were read.</summary>
    public bool IsCut { get; }

    /// <summary>Gets the usual width of a column in DIP.</summary>
    public double DefaultWidth { get; internal init; } = 68;

    /// <summary>Gets the usual height of a row in DIP.</summary>
    public double DefaultHeight { get; internal init; } = 22;

    /// <summary>Gets a value indicating whether the sheet shows the lines between its cells.</summary>
    public bool HasGridLines { get; internal init; } = true;

    /// <summary>Gets how many rows stay visible at the top.</summary>
    public int FrozenRows { get; internal init; }

    /// <summary>Gets how many columns stay visible at the left.</summary>
    public int FrozenColumns { get; internal init; }

    /// <summary>Returns a cell.</summary>
    /// <param name="row">The row, from 0.</param>
    /// <param name="column">The column, from 0.</param>
    /// <returns>The cell, or <see langword="null"/> for an empty one.</returns>
    public SheetCell? this[int row, int column] => _rows.TryGetValue(row, out var cells) && column >= 0 && column < cells.Length ? cells[column] : null;

    /// <summary>Returns the width of a column in DIP; 0 when it is hidden.</summary>
    /// <param name="column">The column.</param>
    /// <returns>The width.</returns>
    public double GetWidth(int column) => _widths.TryGetValue(column, out var width) ? width : DefaultWidth;

    /// <summary>Returns the height of a row in DIP; 0 when it is hidden.</summary>
    /// <param name="row">The row.</param>
    /// <returns>The height.</returns>
    public double GetHeight(int row) => _heights.TryGetValue(row, out var height) ? height : DefaultHeight;

    /// <summary>Returns the merged cells that a cell belongs to.</summary>
    /// <param name="row">The row.</param>
    /// <param name="column">The column.</param>
    /// <returns>The range, or <see langword="null"/> for a cell of its own.</returns>
    public SheetRange? FindMerged(int row, int column)
    {
        foreach (var range in Merged)
        {
            if (row >= range.Row && row <= range.LastRow && column >= range.Column && column <= range.LastColumn)
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>Returns the text of cells: tabs between the columns and a line for each row, which ends at its last cell with content.</summary>
    /// <param name="range">The cells.</param>
    /// <param name="longest">About where the text is cut.</param>
    /// <returns>The text.</returns>
    public string GetText(SheetRange range, int longest = 20_000_000)
    {
        var text = new StringBuilder();
        for (var r = Math.Max(0, range.Row); r <= Math.Min(range.LastRow, RowCount - 1) && text.Length < longest; r++)
        {
            if (r > range.Row)
            {
                text.AppendLine();
            }

            if (!_rows.TryGetValue(r, out var cells))
            {
                continue;
            }

            var last = Math.Min(range.LastColumn, cells.Length - 1);
            while (last >= range.Column && cells[last] is null or { Text.Length: 0 })
            {
                last--;
            }

            for (var c = range.Column; c <= last; c++)
            {
                var value = cells[c]?.Text ?? string.Empty;
                text.Append(c > range.Column ? "\t" : string.Empty).Append(value.AsSpan().IndexOfAny('\n', '\t') >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value);
            }
        }

        return text.ToString();
    }

    /// <summary>Returns the letters of a column: A, B, … Z, AA.</summary>
    /// <param name="column">The column, from 0.</param>
    /// <returns>The letters.</returns>
    public static string GetColumnName(int column)
    {
        var name = string.Empty;
        for (var i = column + 1; i > 0; i = (i - 1) / 26)
        {
            name = (char)('A' + ((i - 1) % 26)) + name;
        }

        return name;
    }
}

/// <summary>The merged cells of the part of a sheet that is visible. It is filled again for every picture, so that it keeps its memory.</summary>
public sealed class MergedArea
{
    private const int MostRanges = 10_000;
    private readonly List<SheetRange> _ranges = [];
    private int[] _index = [];
    private SheetRange _area = new(0, 0, -1, -1);

    /// <summary>Finds the merged cells of an area.</summary>
    /// <param name="sheet">The sheet.</param>
    /// <param name="area">The area.</param>
    public void Update(Sheet sheet, SheetRange area)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        _ranges.Clear();
        _area = area;
        var width = area.LastColumn - area.Column + 1;
        foreach (var range in sheet.Merged)
        {
            if (range.LastRow < area.Row || range.Row > area.LastRow || range.LastColumn < area.Column || range.Column > area.LastColumn || _ranges.Count >= MostRanges)
            {
                continue;
            }

            if (_ranges.Count == 0)
            {
                var size = width * (area.LastRow - area.Row + 1);
                _index = _index.Length < size ? new int[size] : _index;
                Array.Clear(_index);
            }

            _ranges.Add(range);
            for (var r = Math.Max(range.Row, area.Row); r <= Math.Min(range.LastRow, area.LastRow); r++)
            {
                var first = Math.Max(range.Column, area.Column) - area.Column;
                _index.AsSpan(((r - area.Row) * width) + first, Math.Min(range.LastColumn, area.LastColumn) - area.Column - first + 1).Fill(_ranges.Count);
            }
        }
    }

    /// <summary>Returns the merged cells that a cell of the area belongs to.</summary>
    /// <param name="row">The row.</param>
    /// <param name="column">The column.</param>
    /// <returns>The range, or <see langword="null"/>.</returns>
    public SheetRange? this[int row, int column]
        => _ranges.Count > 0 && row >= _area.Row && row <= _area.LastRow && column >= _area.Column && column <= _area.LastColumn
            && _index[((row - _area.Row) * (_area.LastColumn - _area.Column + 1)) + column - _area.Column] is > 0 and var index ? _ranges[index - 1] : null;
}

/// <summary>A workbook whose sheets are read when they are needed.</summary>
public sealed class Workbook : IDisposable
{
    private const int MostCells = 3_000_000;
    private const int MostSheets = 1000;
    private const int LongestFormat = 255; // as in Excel itself
    private readonly SpreadsheetDocument? _document;
    private readonly List<(string Name, string Id, int? Color)> _sheets = [];
    private readonly Dictionary<int, Sheet> _read = [];
    private readonly List<string> _strings = [];
    private readonly List<(SheetStyle Style, string Format)> _styles = [];
    private readonly CultureInfo _culture;
    private readonly bool _is1904;
    private readonly Lock _lock = new();

    private Workbook(SpreadsheetDocument document, CultureInfo culture, CancellationToken ct)
    {
        _document = document;
        _culture = culture;
        var part = document.WorkbookPart ?? throw new InvalidDataException("The file has no workbook.");
        var workbook = OfficeXml.Load(part, ct) ?? throw new InvalidDataException("The file has no workbook.");
        _is1904 = workbook.El("workbookPr").At("date1904") is "1" or "true";
        foreach (var sheet in workbook.El("sheets").Els("sheet").Take(MostSheets))
        {
            // Hidden sheets are hidden in Excel, too. Chart sheets have no cells.
            if (sheet.At("state") is null or "visible" && sheet.RelId() is { } id && part.TryGetPartById(id, out var target) && target is WorksheetPart worksheet)
            {
                _sheets.Add((sheet.At("name") ?? $"Sheet{_sheets.Count + 1}", id, ReadTabColor(worksheet)));
            }
        }

        ReadStyles(part, ct);
        ReadStrings(part.SharedStringTablePart, ct);
    }

    private Workbook(string name, Sheet sheet)
    {
        _culture = CultureInfo.CurrentCulture;
        _sheets.Add((name, string.Empty, null));
        _read.Add(0, sheet);
    }

    /// <summary>Gets the names of the sheets.</summary>
    public IReadOnlyList<string> SheetNames => [.. _sheets.Select(s => s.Name)];

    /// <summary>Opens a workbook or a table with separators.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The workbook.</returns>
    public static async Task<Workbook> OpenAsync(string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        var extension = Path.GetExtension(path).ToUpperInvariant();
        if (extension is ".CSV" or ".TSV")
        {
            var text = await TextFileReader.ReadAsync(path, ct).ConfigureAwait(false) ?? throw new InvalidDataException("This is not a text file.");
            return await Task.Run(() => new Workbook(Path.GetFileNameWithoutExtension(path), SeparatedText.Read(text, extension == ".TSV" ? '\t' : null, ct)), ct).ConfigureAwait(false);
        }

        return await Task.Run(() =>
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            SpreadsheetDocument? document = null;
            try
            {
                document = SpreadsheetDocument.Open(stream, false, OfficeXml.Settings);
                return new Workbook(document, CultureInfo.CurrentCulture, ct) { _stream = stream };
            }
            catch
            {
                document?.Dispose();
                stream.Dispose();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private Stream? _stream;

    /// <summary>Reads a sheet.</summary>
    /// <param name="index">Which one, from 0.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The sheet.</returns>
    public Task<Sheet> ReadSheetAsync(int index, CancellationToken ct) => Task.Run(
        () =>
        {
            lock (_lock) // parts of one file cannot be read at the same time
            {
                if (!_read.TryGetValue(index, out var sheet))
                {
                    _read.Add(index, sheet = ReadSheet((WorksheetPart)_document!.WorkbookPart!.GetPartById(_sheets[index].Id), ct));
                }

                return sheet;
            }
        },
        ct);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _document?.Dispose();
            _stream?.Dispose();
        }
    }

    private static int? ReadTabColor(WorksheetPart part)
    {
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var reader = OfficeXml.CreateReader(stream);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "tabColor")
                {
                    return OfficeXml.Hex(reader.GetAttribute("rgb"));
                }

                if (reader.LocalName is "sheetData" or "cols" or "dimension")
                {
                    break; // it stands in front of these
                }
            }
        }

        return null;
    }

    private void ReadStrings(SharedStringTablePart? part, CancellationToken ct)
    {
        if (part is null)
        {
            return;
        }

        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var reader = OfficeXml.CreateReader(stream);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
            {
                if ((_strings.Count & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                _strings.Add(ReadText(reader));
            }
        }
    }

    /// <summary>Reads the text of an element and its formatted pieces, without the reading aids of Japanese text.</summary>
    private static string ReadText(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        var depth = reader.Depth;
        var skip = 0;
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.LocalName == "rPh")
            {
                skip += reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement ? 1 : reader.NodeType == XmlNodeType.EndElement ? -1 : 0;
            }
            else if (skip == 0 && reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                text.Append(reader.Value);
            }
        }

        return text.ToString();
    }

    private void ReadStyles(WorkbookPart workbook, CancellationToken ct)
    {
        var theme = new OfficeTheme(OfficeXml.Load(workbook.ThemePart, ct));
        var styles = OfficeXml.Load(workbook.WorkbookStylesPart, ct);
        var formats = styles.El("numFmts").Els("numFmt").Where(f => f.Int("numFmtId") is not null).GroupBy(f => f.Int("numFmtId")!.Value).ToDictionary(g => g.Key, g => g.First().At("formatCode") is { Length: <= LongestFormat } code ? code : "General");
        var fonts = styles.El("fonts").Els("font").ToArray();
        var fills = styles.El("fills").Els("fill").ToArray();
        var borders = styles.El("borders").Els("border").ToArray();
        foreach (var xf in styles.El("cellXfs").Els("xf"))
        {
            var font = fonts.ElementAtOrDefault(xf.Int("fontId") ?? 0);
            var fill = fills.ElementAtOrDefault(xf.Int("fillId") ?? 0).El("patternFill");
            var border = borders.ElementAtOrDefault(xf.Int("borderId") ?? 0);
            var alignment = xf.El("alignment");
            var format = xf.Int("numFmtId") ?? 0;
            _styles.Add((new SheetStyle(
                font.El("b").OnOff() == true,
                font.El("i").OnOff() == true,
                font.El("u").OnOff() == true,
                font.El("strike").OnOff() == true,
                (font.El("sz").Num() ?? 11) * 96 / 72,
                ReadColor(font.El("color")),
                fill.At("patternType") is null or "none" ? null : ReadColor(fill.El("fgColor")) ?? (fill.At("patternType") == "solid" ? null : 0xD9D9D9),
                alignment.At("horizontal") switch { "left" or "fill" or "justify" => SheetAlignment.Left, "center" or "centerContinuous" => SheetAlignment.Center, "right" => SheetAlignment.Right, _ => SheetAlignment.General },
                alignment.At("wrapText") is "1" or "true",
                border?.Elements().Any(e => e.At("style") is not (null or "none")) == true), formats.GetValueOrDefault(format) ?? NumberFormat.GetBuiltIn(format, _culture)));
        }

        if (_styles.Count == 0)
        {
            _styles.Add((SheetStyle.Default, "General"));
        }

        int? ReadColor(XElement? color)
        {
            if (color is null || color.At("auto") is "1" or "true")
            {
                return null;
            }

            var tint = color.Num("tint") ?? 0;
            return color.Int("theme") is { } index ? theme.ByIndex(index, tint)
                : OfficeXml.Hex(color.At("rgb")) is { } rgb ? OfficeTheme.Tint(rgb, tint)
                : color.Int("indexed") is { } old ? Indexed(old)
                : null;
        }
    }

    private static int? Indexed(int index)
    {
        ReadOnlySpan<int> colors =
        [
            0x000000, 0xFFFFFF, 0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0xFF00FF, 0x00FFFF, 0x800000, 0x008000, 0x000080, 0x808000, 0x800080, 0x008080, 0xC0C0C0, 0x808080,
            0x9999FF, 0x993366, 0xFFFFCC, 0xCCFFFF, 0x660066, 0xFF8080, 0x0066CC, 0xCCCCFF, 0x000080, 0xFF00FF, 0xFFFF00, 0x00FFFF, 0x800080, 0x800000, 0x008080, 0x0000FF,
            0x00CCFF, 0xCCFFFF, 0xCCFFCC, 0xFFFF99, 0x99CCFF, 0xFF99CC, 0xCC99FF, 0xFFCC99, 0x3366FF, 0x33CCCC, 0x99CC00, 0xFFCC00, 0xFF9900, 0xFF6600, 0x666699, 0x969696,
            0x003366, 0x339966, 0x003300, 0x333300, 0x993300, 0x993366, 0x333399, 0x333333,
        ];
        return index is >= 0 and < 8 ? colors[index] : index is >= 8 and < 64 ? colors[index - 8] : null;
    }

    private Sheet ReadSheet(WorksheetPart part, CancellationToken ct)
    {
        var rows = new Dictionary<int, SheetCell?[]>();
        var widths = new Dictionary<int, double>();
        var heights = new Dictionary<int, double>();
        var merged = new List<SheetRange>();
        double defaultWidth = 68, defaultHeight = 22;
        int frozenRows = 0, frozenColumns = 0, count = 0, lastRow = -1;
        bool hasGridLines = true, isCut = false;
        var cells = new List<SheetCell?>();
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var reader = OfficeXml.CreateReader(stream);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            switch (reader.LocalName)
            {
                case "sheetView":
                    hasGridLines = reader.GetAttribute("showGridLines") is not ("0" or "false");
                    break;
                case "pane" when reader.GetAttribute("state") is "frozen" or "frozenSplit":
                    frozenRows = Math.Clamp((int)(Number(reader.GetAttribute("ySplit")) ?? 0), 0, 50);
                    frozenColumns = Math.Clamp((int)(Number(reader.GetAttribute("xSplit")) ?? 0), 0, 20);
                    break;
                case "sheetFormatPr":
                    defaultWidth = Number(reader.GetAttribute("defaultColWidth")) is { } w ? ToWidth(w) : defaultWidth;
                    defaultHeight = Number(reader.GetAttribute("defaultRowHeight")) is { } h ? Math.Max(18, h * 96 / 72) : defaultHeight;
                    break;
                case "col":
                    var first = (int)(Number(reader.GetAttribute("min")) ?? 1) - 1;
                    var last = Math.Min(Sheet.MostColumns - 1, (int)(Number(reader.GetAttribute("max")) ?? 1) - 1);
                    var width = reader.GetAttribute("hidden") is "1" or "true" ? 0 : Number(reader.GetAttribute("width")) is { } value ? ToWidth(value) : defaultWidth;
                    for (var i = Math.Max(0, first); i <= last; i++)
                    {
                        widths[i] = width;
                    }

                    break;
                case "row":
                    ct.ThrowIfCancellationRequested();
                    var row = Number(reader.GetAttribute("r")) is { } number ? (int)number - 1 : lastRow + 1;
                    if (row is < 0 or >= Sheet.MostRows)
                    {
                        break; // no program can show it
                    }

                    lastRow = row;
                    if (reader.GetAttribute("hidden") is "1" or "true")
                    {
                        heights[row] = 0;
                    }
                    else if (Number(reader.GetAttribute("ht")) is { } height)
                    {
                        heights[row] = Math.Clamp(height * 96 / 72, 4, 600);
                    }

                    if (reader.IsEmptyElement)
                    {
                        break;
                    }

                    ReadRow(reader, cells);
                    count += cells.Count;
                    if (cells.Count > 0)
                    {
                        rows[row] = [.. cells];
                    }

                    if (count > MostCells)
                    {
                        isCut = true;
                        return Finish();
                    }

                    break;
                case "mergeCell" when merged.Count < 100_000 && ParseRange(reader.GetAttribute("ref")) is { } range:
                    merged.Add(range);
                    break;
            }
        }

        return Finish();

        Sheet Finish() => new(rows, widths, heights, merged, isCut) { DefaultWidth = defaultWidth, DefaultHeight = defaultHeight, HasGridLines = hasGridLines, FrozenRows = frozenRows, FrozenColumns = frozenColumns };
    }

    private void ReadRow(XmlReader reader, List<SheetCell?> cells)
    {
        cells.Clear();
        var depth = reader.Depth;
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c")
            {
                continue;
            }

            var column = ParseColumn(reader.GetAttribute("r")) ?? cells.Count;
            var type = reader.GetAttribute("t");
            var (style, format) = _styles[int.TryParse(reader.GetAttribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s < _styles.Count ? s : 0];
            string? value = null, inline = null;
            if (!reader.IsEmptyElement)
            {
                var cell = reader.Depth;
                while (reader.Read() && reader.Depth > cell)
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "v")
                    {
                        value = ReadText(reader);
                    }
                    else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "is")
                    {
                        inline = ReadText(reader);
                    }
                }
            }

            if (column >= Sheet.MostColumns)
            {
                continue;
            }

            while (cells.Count < column)
            {
                cells.Add(null);
            }

            var result = Create(type, inline ?? value, style, format);
            if (column < cells.Count)
            {
                cells[column] = result;
            }
            else
            {
                cells.Add(result);
            }
        }
    }

    private SheetCell? Create(string? type, string? value, SheetStyle style, string format)
    {
        if (string.IsNullOrEmpty(value))
        {
            return style.Fill is null && !style.HasBorder ? null : new SheetCell(string.Empty, false, style);
        }

        switch (type)
        {
            case "s":
                return new SheetCell(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < _strings.Count ? _strings[index] : string.Empty, false, style);
            case "inlineStr" or "str" or "e":
                return new SheetCell(value, false, style);
            case "b":
                return new SheetCell(value is "1" or "true" ? "TRUE" : "FALSE", false, style with { Alignment = style.Alignment == SheetAlignment.General ? SheetAlignment.Center : style.Alignment });
            case "d":
                return new SheetCell(DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.ToString("d", _culture) : value, true, style);
            default:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    return new SheetCell(value, false, style);
                }

                try
                {
                    var text = NumberFormat.Format(number, format, _culture, _is1904, out var color);
                    return new SheetCell(text, true, style, color, format.Equals("General", StringComparison.OrdinalIgnoreCase) ? number : double.NaN);
                }
                catch (ArgumentException)
                {
                    return new SheetCell(value, true, style); // one strange format does not take the whole sheet with it
                }
        }
    }

    private static double? Number(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    // A width counts digits of the usual font, which are 7 pixels wide, plus 5 for the edges.
    private static double ToWidth(double characters) => Math.Clamp(Math.Truncate((characters * 7) + 0.5), 0, 1800);

    private static int? ParseColumn(string? reference)
    {
        var column = 0;
        foreach (var c in reference ?? string.Empty)
        {
            if (!char.IsAsciiLetter(c) || column > Sheet.MostColumns)
            {
                break;
            }

            column = (column * 26) + (char.ToUpperInvariant(c) - 'A' + 1);
        }

        return column == 0 ? null : column - 1;
    }

    private static SheetRange? ParseRange(string? reference)
    {
        if (reference?.Split(':') is not [var from, var to])
        {
            return null;
        }

        return ParseColumn(from) is { } column && ParseColumn(to) is { } lastColumn && Row(from) is { } row && Row(to) is { } lastRow && row >= 0 && column < Sheet.MostColumns && lastRow >= row && lastColumn >= column
            ? new SheetRange(row, column, Math.Min(lastRow, Sheet.MostRows - 1), Math.Min(lastColumn, Sheet.MostColumns - 1)) : null;

        static int? Row(string text) => int.TryParse(text.AsSpan().TrimStart("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz$"), NumberStyles.None, CultureInfo.InvariantCulture, out var row) ? row - 1 : null;
    }
}

/// <summary>Reads tables whose values are separated by commas, semicolons or tabs.</summary>
internal static class SeparatedText
{
    private const int MostCells = 3_000_000;

    /// <summary>Reads a table.</summary>
    /// <param name="text">The lines.</param>
    /// <param name="separator">The separator, or <see langword="null"/> to find it out.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The sheet.</returns>
    public static Sheet Read(TextFile text, char? separator, CancellationToken ct)
    {
        var lines = text.Lines;
        var start = 0;
        if (separator is null && lines.Count > 0 && lines[0].StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && lines[0].Length == 5)
        {
            separator = lines[0][4]; // how Excel itself notes it
            start = 1;
        }

        var by = separator ?? Detect(lines);
        var rows = new Dictionary<int, SheetCell?[]>();
        var cells = new List<SheetCell?>();
        var widths = new Dictionary<int, double>();
        var value = new StringBuilder();
        var count = 0;
        var isCut = text.IsCut;
        for (var i = start; i < lines.Count; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            cells.Clear();
            var line = lines[i];
            var position = 0;
            while (true)
            {
                value.Clear();
                if (position < line.Length && line[position] == '"')
                {
                    position++;
                    while (true)
                    {
                        if (position >= line.Length)
                        {
                            if (i + 1 >= lines.Count || value.Length > 100_000)
                            {
                                break; // the quote is never closed
                            }

                            value.Append('\n');
                            line = lines[++i];
                            position = 0;
                        }
                        else if (line[position] == '"')
                        {
                            if (position + 1 < line.Length && line[position + 1] == '"')
                            {
                                value.Append('"');
                                position += 2;
                            }
                            else
                            {
                                position++;
                                break;
                            }
                        }
                        else
                        {
                            value.Append(line[position++]);
                        }
                    }
                }

                var end = line.IndexOf(by, Math.Min(position, line.Length));
                value.Append(line.AsSpan(Math.Min(position, line.Length), (end < 0 ? line.Length : end) - Math.Min(position, line.Length)));
                var content = value.ToString();
                var column = cells.Count;
                if (column >= Sheet.MostColumns)
                {
                    isCut = true;
                    break;
                }

                // A column is as wide as the texts at its top. A number has to fit wherever it is: a part of it would be another number.
                var isNumber = content.Length > 0 && IsNumber(content);
                cells.Add(content.Length == 0 ? null : new SheetCell(content, isNumber, SheetStyle.Default));
                if (rows.Count < 200 || isNumber)
                {
                    var longest = content.Split('\n').Max(l => l.Length);
                    widths[column] = Math.Max(widths.GetValueOrDefault(column, 48), Math.Min(320, (longest * 7.6) + 16));
                }

                if (end < 0)
                {
                    break;
                }

                position = end + 1;
            }

            if (text.IsCut && i >= lines.Count - 1 && rows.Count > 0)
            {
                break; // the preview ends inside this row, and maybe inside a number
            }

            rows.Add(rows.Count, [.. cells]);
            count += cells.Count;
            if (count > MostCells)
            {
                return new Sheet(rows, widths, [], [], isCut: true);
            }
        }

        return new Sheet(rows, widths, [], [], isCut);
    }

    private static char Detect(IReadOnlyList<string> lines)
    {
        // The separator is the one that most lines have equally often. Reports often begin with a title, which has none.
        var best = ',';
        var bestScore = 0.0;
        foreach (var candidate in ",;\t|")
        {
            var counts = lines.Take(30).Where(l => l.Length > 0).Select(l => CountOutsideQuotes(l, candidate)).ToArray();
            if (counts.Where(c => c > 0).GroupBy(c => c).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).FirstOrDefault() is not { } usual)
            {
                continue;
            }

            var score = usual.Count() / (double)counts.Length * (1 + (Math.Min(usual.Key, 20) / 100.0));
            if (score > bestScore)
            {
                (best, bestScore) = (candidate, score);
            }
        }

        return best;
    }

    private static int CountOutsideQuotes(string line, char character)
    {
        var count = 0;
        var inQuotes = false;
        foreach (var c in line)
        {
            inQuotes ^= c == '"';
            count += !inQuotes && c == character ? 1 : 0;
        }

        return count;
    }

    private static bool IsNumber(string text)
    {
        var trimmed = text.AsSpan().Trim().TrimEnd('%');
        return trimmed.Length > 0 && (char.IsAsciiDigit(trimmed[^1]) || trimmed[^1] == ')')
            && (double.TryParse(trimmed, NumberStyles.Number | NumberStyles.AllowExponent | NumberStyles.AllowCurrencySymbol | NumberStyles.AllowParentheses, CultureInfo.InvariantCulture, out _)
                || double.TryParse(trimmed, NumberStyles.Number | NumberStyles.AllowCurrencySymbol | NumberStyles.AllowParentheses, CultureInfo.CurrentCulture, out _));
    }
}
