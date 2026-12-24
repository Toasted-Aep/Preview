using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using Windows.Foundation;
using Windows.UI;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Text and source code: wrapped lines with colours, drawn only where they are visible.</summary>
internal sealed partial class CodeView : ScrolledCanvas
{
    private const double Edge = 20;
    private readonly IReadOnlyList<string> _lines;
    private readonly CodeHighlighter _highlighter;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<CodeToken> _tokens = [];
    private int[] _rowLine = [];
    private int[] _rowStart = [];
    private int[]? _states;
    private CanvasTextFormat _format;
    private double _size = 13;
    private double _cell;
    private double _rowHeight;
    private int _columns;
    private (int Line, int Column) _anchor;
    private (int Line, int Column) _caret;

    /// <summary>Initializes a new instance of the <see cref="CodeView"/> class.</summary>
    /// <param name="lines">The lines.</param>
    /// <param name="highlighter">Colours them.</param>
    public CodeView(IReadOnlyList<string> lines, CodeHighlighter highlighter)
        : base("Text")
    {
        _lines = lines;
        _highlighter = highlighter;
        _format = CreateFormat();
        Measure();
        _ = Task.Run(() =>
        {
            // The colours of a line can depend on every line above it, for example inside a long comment.
            var states = new int[lines.Count];
            var state = 0;
            for (var i = 0; i < states.Length && !_stop.IsCancellationRequested; i++)
            {
                states[i] = state;
                state = highlighter.Next(lines[i], state, null);
            }

            _states = states;
            DispatcherQueue.TryEnqueue(Invalidate);
        });
        Unloaded += (_, _) => _stop.Cancel();
    }

    /// <summary>Gets the size the text has by itself, up to a usual page.</summary>
    public SizeD NaturalSize
    {
        get
        {
            var longest = _lines.Take(500).Select(CountCells).DefaultIfEmpty(0).Max();
            var width = Math.Clamp((longest * _cell) + (2 * Edge) + 20, 620, 900);
            return new SizeD(width, Math.Clamp((CountRows((int)((width - (2 * Edge) - 14) / _cell), 200) * _rowHeight) + (2 * Edge), 200, 760));
        }
    }

    /// <summary>Gets the number of lines on the screen that the text needs.</summary>
    public int RowCount => _rowLine.Length;

    /// <inheritdoc />
    public override bool HasSelection => _anchor != _caret;

    /// <summary>Makes the text larger or smaller.</summary>
    /// <param name="factor">The factor; 0 for the usual size.</param>
    public void Zoom(double factor)
    {
        _size = factor == 0 ? 13 : Math.Clamp(_size * factor, 7, 60);
        var first = FirstRow(Viewport);
        var line = first < _rowLine.Length ? _rowLine[first] : 0;
        _format.Dispose();
        _format = CreateFormat();
        Measure();
        _columns = 0;
        OnViewportChanged();
        ScrollTo(null, Edge + (Math.Max(0, Array.BinarySearch(_rowLine, line)) * _rowHeight) - Edge);
        Invalidate();
    }

    /// <inheritdoc />
    public override void SelectAll()
    {
        _anchor = (0, 0);
        _caret = _lines.Count == 0 ? (0, 0) : (_lines.Count - 1, _lines[^1].Length);
    }

    /// <inheritdoc />
    public override string GetSelectedText()
    {
        var (from, to) = Order();
        if (from.Line == to.Line)
        {
            return _lines.Count == 0 ? string.Empty : _lines[from.Line][from.Column..to.Column];
        }

        var text = new StringBuilder(_lines[from.Line][from.Column..]).AppendLine();
        for (var i = from.Line + 1; i < to.Line; i++)
        {
            text.AppendLine(_lines[i]);
        }

        return text.Append(_lines[to.Line].AsSpan(0, to.Column)).ToString();
    }

    /// <inheritdoc />
    protected override void OnViewportChanged()
    {
        var columns = Math.Max(8, (int)((Viewport.Width - (2 * Edge)) / _cell));
        if (columns == _columns || Viewport.Width <= 0)
        {
            return;
        }

        var first = FirstRow(Viewport);
        var line = first < _rowLine.Length ? _rowLine[first] : 0;
        var isMoved = Viewport.Y > 1;
        _columns = columns;
        WrapLines(columns);
        SetExtent(Viewport.Width, (_rowLine.Length * _rowHeight) + (2 * Edge));
        if (isMoved)
        {
            // The same line stays at the top.
            var row = Array.BinarySearch(_rowLine, line);
            while (row > 0 && _rowLine[row - 1] == line)
            {
                row--;
            }

            ScrollTo(null, Math.Max(0, row) * _rowHeight);
        }
    }

    /// <inheritdoc />
    protected override void Draw(CanvasDrawingSession session, Rect viewport)
    {
        if (_rowLine.Length == 0)
        {
            return;
        }

        var isDark = ActualTheme == ElementTheme.Dark;
        var plain = isDark ? Color.FromArgb(255, 0xE6, 0xE6, 0xE6) : Color.FromArgb(255, 0x1F, 0x1F, 0x1F);
        var selection = Color.FromArgb(isDark ? (byte)130 : (byte)90, 0x2F, 0x7C, 0xF6);
        var (from, to) = Order();
        var last = Math.Min(_rowLine.Length - 1, (int)((viewport.Bottom - Edge) / _rowHeight));
        var states = _states;
        var line = -1;
        for (var row = FirstRow(viewport); row <= last; row++)
        {
            var text = _lines[_rowLine[row]];
            var start = _rowStart[row];
            var end = EndOf(row);
            var y = (float)(Edge + (row * _rowHeight) - viewport.Y);
            using var layout = new CanvasTextLayout(session, text[start..end], _format, 0, 0);
            if (HasSelection && _rowLine[row] >= from.Line && _rowLine[row] <= to.Line)
            {
                var first = _rowLine[row] == from.Line ? Math.Clamp(from.Column, start, end) : start;
                var final = _rowLine[row] == to.Line ? Math.Clamp(to.Column, start, end) : end;
                var goesOn = _rowLine[row] < to.Line && end == text.Length;
                if (final > first || goesOn)
                {
                    var x0 = layout.GetCaretPosition(first - start, false).X;
                    var x1 = layout.GetCaretPosition(final - start, false).X + (goesOn ? (float)_cell : 0);
                    session.FillRectangle((float)Edge + x0, y, x1 - x0, (float)_rowHeight, selection);
                }
            }

            if (states is not null)
            {
                if (_rowLine[row] != line)
                {
                    line = _rowLine[row];
                    _tokens.Clear();
                    _highlighter.Next(text, states[line], _tokens);
                }

                foreach (var token in _tokens)
                {
                    var a = Math.Max(token.Start, start);
                    var b = Math.Min(token.Start + token.Length, end);
                    if (b > a)
                    {
                        layout.SetColor(a - start, b - a, ColorOf(token.Kind, isDark));
                    }
                }
            }

            session.DrawTextLayout(layout, (float)Edge, y, plain);
        }
    }

    /// <summary>Returns the colour of a piece of code.</summary>
    /// <param name="kind">What it is.</param>
    /// <param name="isDark">Whether the background is dark.</param>
    /// <returns>The colour.</returns>
    internal static Color ColorOf(CodeTokenKind kind, bool isDark)
    {
        var value = (kind, isDark) switch
        {
            (CodeTokenKind.Keyword, true) => 0xFF7AB2,
            (CodeTokenKind.Keyword, false) => 0x9B2393,
            (CodeTokenKind.Type, true) => 0x6BDFFF,
            (CodeTokenKind.Type, false) => 0x0B4F79,
            (CodeTokenKind.Text, true) => 0xFF8170,
            (CodeTokenKind.Text, false) => 0xC41A16,
            (CodeTokenKind.Number, true) => 0xD9C97C,
            (CodeTokenKind.Number, false) => 0x1C00CF,
            (CodeTokenKind.Comment, true) => 0x8A99A6,
            (CodeTokenKind.Comment, false) => 0x5D6C79,
            (CodeTokenKind.Tag, true) => 0x78C2B3,
            (CodeTokenKind.Tag, false) => 0x2B5E66,
            (CodeTokenKind.Attribute, true) => 0xFFA14F,
            (CodeTokenKind.Attribute, false) => 0x643820,
            (CodeTokenKind.Added, true) => 0x67D391,
            (CodeTokenKind.Added, false) => 0x1A7F37,
            (CodeTokenKind.Removed, true) => 0xFF8278,
            (CodeTokenKind.Removed, false) => 0xCF222E,
            (_, true) => 0xE6E6E6,
            _ => 0x1F1F1F,
        };
        return Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    /// <inheritdoc />
    protected override void BeginSelection(Point point, int clicks, bool extends)
    {
        var place = PlaceAt(point);
        if (clicks == 1)
        {
            _anchor = extends ? _anchor : place;
            _caret = place;
        }
        else if (_lines.Count > 0)
        {
            var text = _lines[place.Line];
            var (start, end) = (0, text.Length);
            if (clicks == 2)
            {
                (start, end) = (place.Column, place.Column);
                while (start > 0 && IsWord(text[start - 1]))
                {
                    start--;
                }

                while (end < text.Length && IsWord(text[end]))
                {
                    end++;
                }

                end = end == start && end < text.Length ? end + 1 : end;
            }

            (_anchor, _caret) = ((place.Line, start), (place.Line, end));
        }

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    /// <inheritdoc />
    protected override void ExtendSelection(Point point) => _caret = PlaceAt(point);

    private static int CountCells(string line)
    {
        var cells = 0;
        foreach (var c in line)
        {
            cells += WidthOf(c, cells);
        }

        return cells;
    }

    private static int WidthOf(char c, int cell) => c == '\t' ? 4 - (cell % 4) : c < 0x1100 ? 1 : char.IsLowSurrogate(c) ? 0 : c is (>= '\u1100' and <= '\u115F') or (>= '\u2E80' and <= '\uA4CF') or (>= '\uAC00' and <= '\uD7A3') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFE30' and <= '\uFE6F') or (>= '\uFF00' and <= '\uFF60') || char.IsHighSurrogate(c) ? 2 : 1;

    private CanvasTextFormat CreateFormat() => new() { FontFamily = Fonts.Code, FontSize = (float)_size, WordWrapping = CanvasWordWrapping.NoWrap };

    private void Measure()
    {
        using var layout = new CanvasTextLayout(CanvasDevice.GetSharedDevice(), new string('0', 100), _format, 0, 0);
        _cell = layout.LayoutBounds.Width / 100;
        _rowHeight = Math.Ceiling(_size * 1.45);
        _format.IncrementalTabStop = (float)(_cell * 4);
        _format.LineSpacing = (float)_rowHeight;
        _format.LineSpacingBaseline = (float)Math.Round(_rowHeight * 0.74);
        _format.LineSpacingMode = CanvasLineSpacingMode.Uniform;
    }

    private int CountRows(int columns, int limit)
    {
        var rows = 0;
        foreach (var line in _lines.Take(limit))
        {
            rows += Math.Max(1, (CountCells(line) + columns - 1) / Math.Max(1, columns));
        }

        return rows;
    }

    /// <summary>Divides the lines into rows, at the last space that fits.</summary>
    private void WrapLines(int columns)
    {
        var lines = new List<int>(_lines.Count + 64);
        var starts = new List<int>(_lines.Count + 64);
        for (var i = 0; i < _lines.Count; i++)
        {
            lines.Add(i);
            starts.Add(0);
            var text = _lines[i];
            if (text.Length * 2 <= columns)
            {
                continue; // fits in any case
            }

            int cells = 0, space = -1, rowStart = 0;
            for (var j = 0; j < text.Length; j++)
            {
                var width = WidthOf(text[j], cells);
                if (cells + width > columns && j > rowStart)
                {
                    var next = space > rowStart ? space + 1 : j;
                    lines.Add(i);
                    starts.Add(next);
                    rowStart = next;
                    cells = 0;
                    space = -1;
                    j = next - 1;
                    continue;
                }

                cells += width;
                if (text[j] is ' ' or '\t')
                {
                    space = j;
                }
            }
        }

        _rowLine = [.. lines];
        _rowStart = [.. starts];
    }

    private int FirstRow(Rect viewport) => Math.Max(0, (int)((viewport.Y - Edge) / _rowHeight));

    private int EndOf(int row) => row + 1 < _rowLine.Length && _rowLine[row + 1] == _rowLine[row] ? _rowStart[row + 1] : _lines[_rowLine[row]].Length;

    private (int Line, int Column) PlaceAt(Point point)
    {
        if (_rowLine.Length == 0)
        {
            return (0, 0);
        }

        var row = Math.Clamp((int)Math.Floor((point.Y - Edge) / _rowHeight), 0, _rowLine.Length - 1);
        var start = _rowStart[row];
        using var layout = new CanvasTextLayout(CanvasDevice.GetSharedDevice(), _lines[_rowLine[row]][start..EndOf(row)], _format, 0, 0);
        layout.HitTest((float)(point.X - Edge), 1, out var region, out var isAfter);
        return (_rowLine[row], start + region.CharacterIndex + (isAfter ? region.CharacterCount : 0));
    }

    private ((int Line, int Column) From, (int Line, int Column) To) Order() => _anchor.CompareTo(_caret) <= 0 ? (_anchor, _caret) : (_caret, _anchor);
}
