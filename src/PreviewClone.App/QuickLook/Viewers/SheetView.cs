using System.Globalization;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Text;
using PreviewClone.QuickLook.Content;
using Windows.Foundation;
using Windows.UI;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// A sheet of a workbook. Documents have their own colours, so that the paper is white in dark mode, too. Only the visible cells are
/// drawn.
/// </summary>
internal sealed partial class SheetView : ScrolledCanvas
{
    private const double HeaderHeight = 22;
    private const float Pad = 5;

    // A column is often exactly as wide as its longest number is in Excel, which counts whole pixels for every digit. Numbers may come
    // closer to the edge than texts, and are drawn a little narrower before they are replaced by signs.
    private const float NumberPad = 2;
    private const double Narrowest = 0.85;
    private static readonly Color s_line = Color.FromArgb(255, 0xE1, 0xE1, 0xE1);
    private static readonly Color s_border = Color.FromArgb(255, 0x9A, 0x9A, 0x9A);
    private static readonly Color s_header = Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
    private static readonly Color s_headerText = Color.FromArgb(255, 0x60, 0x60, 0x60);
    private static readonly Color s_accent = Color.FromArgb(255, 0x1A, 0x7F, 0x43);
    private readonly Sheet _sheet;
    private readonly double[] _left;
    private readonly double[] _top;
    private readonly MergedArea _merged = new();
    private readonly double _headerWidth;
    private double _zoom = 1;
    private (int Row, int Column)? _anchor;
    private (int Row, int Column) _caret;

    /// <summary>Initializes a new instance of the <see cref="SheetView"/> class.</summary>
    /// <param name="sheet">The sheet.</param>
    public SheetView(Sheet sheet)
        : base("Sheet")
    {
        _sheet = sheet;

        // Some empty cells around the content, as every spreadsheet has them.
        var columns = Math.Max(sheet.ColumnCount + 2, 16);
        var rows = Math.Max(sheet.RowCount + 5, 40);
        _left = new double[columns + 1];
        for (var i = 0; i < columns; i++)
        {
            _left[i + 1] = _left[i] + sheet.GetWidth(i);
        }

        _top = new double[rows + 1];
        for (var i = 0; i < rows; i++)
        {
            _top[i + 1] = _top[i] + sheet.GetHeight(i);
        }

        _headerWidth = 18 + (Math.Max(2, rows.ToString(CultureInfo.InvariantCulture).Length) * 8);
        UpdateExtent();
    }

    /// <summary>Gets the width of the content in DIP.</summary>
    public double ContentWidth => _left[Math.Min(_left.Length - 1, Math.Max(1, _sheet.ColumnCount))] + _headerWidth;

    /// <summary>Gets the height of the content in DIP.</summary>
    public double ContentHeight => _top[Math.Min(_top.Length - 1, Math.Max(1, _sheet.RowCount))] + HeaderHeight;

    /// <inheritdoc />
    public override bool HasSelection => _anchor is not null;

    /// <summary>Makes the cells larger or smaller.</summary>
    /// <param name="factor">The factor; 0 for the usual size.</param>
    public void Zoom(double factor)
    {
        var view = Viewport;
        var before = _zoom;
        _zoom = factor == 0 ? 1 : Math.Clamp(_zoom * factor, 0.4, 4);
        UpdateExtent();
        UpdateLayout();
        ScrollTo(view.X * _zoom / before, view.Y * _zoom / before);
        Invalidate();
    }

    /// <inheritdoc />
    public override void SelectAll()
    {
        _anchor = (0, 0);
        _caret = (Math.Max(0, _sheet.RowCount - 1), Math.Max(0, _sheet.ColumnCount - 1));
    }

    /// <inheritdoc />
    public override string GetSelectedText()
    {
        if (_anchor is not { } anchor)
        {
            return string.Empty;
        }

        var (first, last) = (Math.Min(anchor.Row, _caret.Row), Math.Max(anchor.Row, _caret.Row));
        var (left, right) = (Math.Min(anchor.Column, _caret.Column), Math.Max(anchor.Column, _caret.Column));
        return _sheet.GetText(new SheetRange(first, left, last, right));
    }

    /// <inheritdoc />
    protected override void Draw(CanvasDrawingSession session, Rect viewport)
    {
        session.Transform = System.Numerics.Matrix3x2.CreateScale((float)_zoom);
        session.Clear(Microsoft.UI.Colors.White);
        var view = new Rect(viewport.X / _zoom, viewport.Y / _zoom, viewport.Width / _zoom, viewport.Height / _zoom);
        var frozenRows = Math.Min(_sheet.FrozenRows, _top.Length - 1);
        var frozenColumns = Math.Min(_sheet.FrozenColumns, _left.Length - 1);
        var frozenX = _left[frozenColumns];
        var frozenY = _top[frozenRows];
        if (frozenX > view.Width * 0.7 || frozenY > view.Height * 0.7)
        {
            (frozenRows, frozenColumns, frozenX, frozenY) = (0, 0, 0, 0); // there would be no room for anything else
        }

        // The cells that scroll first, then the ones that stay.
        var bodyX = _headerWidth + frozenX;
        var bodyY = HeaderHeight + frozenY;
        DrawCells(session, new Rect(bodyX, bodyY, Math.Max(0, view.Width - bodyX), Math.Max(0, view.Height - bodyY)), view.X + frozenX, view.Y + frozenY);
        if (frozenRows > 0)
        {
            DrawCells(session, new Rect(bodyX, HeaderHeight, Math.Max(0, view.Width - bodyX), frozenY), view.X + frozenX, 0);
        }

        if (frozenColumns > 0)
        {
            DrawCells(session, new Rect(_headerWidth, bodyY, frozenX, Math.Max(0, view.Height - bodyY)), 0, view.Y + frozenY);
        }

        if (frozenRows > 0 && frozenColumns > 0)
        {
            DrawCells(session, new Rect(_headerWidth, HeaderHeight, frozenX, frozenY), 0, 0);
        }

        DrawHeaders(session, view, frozenColumns, frozenRows, frozenX, frozenY);
        if (frozenRows > 0)
        {
            session.DrawLine(0, (float)bodyY, (float)view.Width, (float)bodyY, s_border);
        }

        if (frozenColumns > 0)
        {
            session.DrawLine((float)bodyX, 0, (float)bodyX, (float)view.Height, s_border);
        }
    }

    /// <inheritdoc />
    protected override void BeginSelection(Point point, int clicks, bool extends)
    {
        var cell = CellAt(point);
        _anchor = extends && _anchor is not null ? _anchor : cell;
        _caret = cell;
    }

    /// <inheritdoc />
    protected override void ExtendSelection(Point point) => _caret = CellAt(point);

    private static Color ToColor(int value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static int IndexAt(double[] edges, double position)
    {
        var index = Array.BinarySearch(edges, position);
        index = index < 0 ? ~index - 1 : index;
        while (index + 1 < edges.Length - 1 && edges[index + 1] <= position)
        {
            index++; // hidden rows and columns have no size
        }

        return Math.Clamp(index, 0, edges.Length - 2);
    }

    private void UpdateExtent() => SetExtent((_left[^1] + _headerWidth) * _zoom, (_top[^1] + HeaderHeight) * _zoom);

    /// <summary>Draws the cells of an area.</summary>
    /// <param name="session">The target.</param>
    /// <param name="area">Where in the view.</param>
    /// <param name="x">The part of the sheet at its left edge.</param>
    /// <param name="y">The part of the sheet at its top edge.</param>
    private void DrawCells(CanvasDrawingSession session, Rect area, double x, double y)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        using var clip = session.CreateLayer(1, area);
        var firstRow = IndexAt(_top, y);
        var lastRow = IndexAt(_top, y + area.Height);
        var firstColumn = IndexAt(_left, x);
        var lastColumn = IndexAt(_left, x + area.Width);
        if (_sheet.HasGridLines)
        {
            for (var c = firstColumn; c <= lastColumn; c++)
            {
                var at = (float)(area.X + _left[c + 1] - x);
                session.DrawLine(at, (float)area.Top, at, (float)area.Bottom, s_line);
            }

            for (var r = firstRow; r <= lastRow; r++)
            {
                var at = (float)(area.Y + _top[r + 1] - y);
                session.DrawLine((float)area.Left, at, (float)area.Right, at, s_line);
            }
        }

        // Texts from the left of the visible part can reach into it.
        var reach = Math.Max(0, firstColumn - 8);
        _merged.Update(_sheet, new SheetRange(firstRow, reach, lastRow, lastColumn));

        // First what is behind the text: a long text goes on over the empty cells beside it.
        var drawn = new HashSet<SheetRange>();
        var texts = new List<(Rect Bounds, SheetCell Cell, int Row, int Column, bool IsMerged)>();
        for (var r = firstRow; r <= lastRow; r++)
        {
            for (var c = reach; c <= lastColumn; c++)
            {
                var merged = _merged[r, c];
                var (isMerged, range) = (merged is not null, merged.GetValueOrDefault());
                if (isMerged && !drawn.Add(range))
                {
                    continue;
                }

                var (row, column) = isMerged ? (range.Row, range.Column) : (r, c);
                var right = isMerged ? Math.Min(range.LastColumn, _left.Length - 2) : column;
                var bottom = isMerged ? Math.Min(range.LastRow, _top.Length - 2) : row;
                var bounds = new Rect(area.X + _left[column] - x, area.Y + _top[row] - y, _left[right + 1] - _left[column], _top[bottom + 1] - _top[row]);
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    continue;
                }

                var cell = _sheet[row, column];
                if (cell is { Style.Fill: { } fill })
                {
                    session.FillRectangle(bounds, ToColor(fill));
                }
                else if (isMerged)
                {
                    session.FillRectangle(new Rect(bounds.X + 0.5, bounds.Y + 0.5, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1)), Microsoft.UI.Colors.White);
                }

                if (cell is { Style.HasBorder: true })
                {
                    session.DrawRectangle(bounds, s_border);
                }

                if (cell is { Text.Length: > 0 } value)
                {
                    texts.Add((bounds, value, row, column, isMerged));
                }
            }
        }

        foreach (var (bounds, cell, row, column, isMerged) in texts)
        {
            if (cell.IsNumber)
            {
                DrawNumber(session, bounds, cell);
            }
            else
            {
                DrawText(session, bounds, cell, row, isMerged ? -1 : column, lastColumn);
            }
        }

        DrawSelection(session, area, x, y);
    }

    private static SheetAlignment AlignmentOf(SheetCell cell) => cell.Style.Alignment == SheetAlignment.General ? cell.IsNumber ? SheetAlignment.Right : SheetAlignment.Left : cell.Style.Alignment;

    private static CanvasTextFormat CreateFormat(SheetCell cell)
    {
        var style = cell.Style;
        return new CanvasTextFormat
        {
            FontFamily = Fonts.Sheet,
            FontSize = (float)style.Size,
            FontWeight = style.IsBold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = style.IsItalic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            WordWrapping = style.Wraps ? CanvasWordWrapping.Wrap : CanvasWordWrapping.NoWrap,
            VerticalAlignment = style.Wraps ? CanvasVerticalAlignment.Top : CanvasVerticalAlignment.Bottom,
            HorizontalAlignment = AlignmentOf(cell) switch { SheetAlignment.Center => CanvasHorizontalAlignment.Center, SheetAlignment.Right => CanvasHorizontalAlignment.Right, _ => CanvasHorizontalAlignment.Left },
        };
    }

    private static CanvasTextLayout CreateLayout(CanvasDrawingSession session, string text, CanvasTextFormat format, SheetStyle style, Rect bounds)
    {
        var layout = new CanvasTextLayout(session, text, format, (float)Math.Max(1, bounds.Width - (2 * Pad)), (float)Math.Max(1, bounds.Height));
        if (style.IsUnderlined)
        {
            layout.SetUnderline(0, text.Length, true);
        }

        if (style.IsStruck)
        {
            layout.SetStrikethrough(0, text.Length, true);
        }

        return layout;
    }

    /// <summary>Draws a number: whole, or with fewer digits, but never a part of it, which would be another number.</summary>
    private static void DrawNumber(CanvasDrawingSession session, Rect bounds, SheetCell cell)
    {
        var style = cell.Style;
        using var format = CreateFormat(cell);
        format.WordWrapping = CanvasWordWrapping.NoWrap;
        format.VerticalAlignment = CanvasVerticalAlignment.Bottom;
        var room = bounds.Width - (2 * NumberPad);
        foreach (var text in double.IsNaN(cell.Plain) ? [cell.Text] : NumberFormat.Shorten(cell.Plain, CultureInfo.CurrentCulture).Prepend(cell.Text))
        {
            using var layout = CreateLayout(session, text, format, style, bounds);
            var needed = layout.LayoutBounds.Width;
            if (needed <= bounds.Width - (2 * Pad))
            {
                Draw(layout, 0, 1);
                return;
            }

            if (needed * Narrowest <= room)
            {
                var scale = Math.Min(1, room / needed);
                var left = AlignmentOf(cell) switch { SheetAlignment.Right => bounds.Width - NumberPad - (needed * scale), SheetAlignment.Center => (bounds.Width - (needed * scale)) / 2, _ => NumberPad };
                Draw(layout, left - Pad - (layout.LayoutBounds.X * scale), scale);
                return;
            }
        }

        using var signs = new CanvasTextLayout(session, new string('#', Math.Clamp((int)(room / (style.Size * 0.5)), 1, 500)), format, (float)Math.Max(1, bounds.Width - (2 * Pad)), (float)Math.Max(1, bounds.Height));
        using var clip = session.CreateLayer(1, bounds);
        Draw(signs, 0, 1);

        void Draw(CanvasTextLayout layout, double shift, double scale)
        {
            var before = session.Transform;
            session.Transform = System.Numerics.Matrix3x2.CreateScale((float)scale, 1) * System.Numerics.Matrix3x2.CreateTranslation((float)(bounds.X + Pad + shift), (float)bounds.Y) * before;
            session.DrawTextLayout(layout, 0, 0, ToColor(cell.Color ?? style.Color ?? 0));
            session.Transform = before;
        }
    }

    private void DrawText(CanvasDrawingSession session, Rect bounds, SheetCell cell, int row, int column, int lastColumn)
    {
        var style = cell.Style;
        using var format = CreateFormat(cell);
        var text = style.Wraps ? cell.Text : cell.Text.ReplaceLineEndings(" ");
        text = text.Length > 2000 ? text[..2000] : text;
        using var layout = CreateLayout(session, text, format, style, bounds);

        var visible = bounds;
        var needed = layout.LayoutBounds.Width + (2 * Pad);
        if (needed > bounds.Width && !style.Wraps && column >= 0 && AlignmentOf(cell) == SheetAlignment.Left)
        {
            for (var c = column + 1; c <= lastColumn && visible.Width < needed && _sheet[row, c] is null or { Text.Length: 0 } && _merged[row, c] is null; c++)
            {
                visible.Width += _left[c + 1] - _left[c];
            }
        }

        using var clip = session.CreateLayer(1, visible);
        session.DrawTextLayout(layout, (float)bounds.X + Pad, (float)bounds.Y, ToColor(cell.Color ?? style.Color ?? 0));
    }

    private void DrawSelection(CanvasDrawingSession session, Rect area, double x, double y)
    {
        if (_anchor is not { } anchor)
        {
            return;
        }

        var range = anchor == _caret && _sheet.FindMerged(anchor.Row, anchor.Column) is { } merged ? merged : new SheetRange(Math.Min(anchor.Row, _caret.Row), Math.Min(anchor.Column, _caret.Column), Math.Max(anchor.Row, _caret.Row), Math.Max(anchor.Column, _caret.Column));
        var right = Math.Min(range.LastColumn, _left.Length - 2);
        var bottom = Math.Min(range.LastRow, _top.Length - 2);
        var bounds = new Rect(area.X + _left[range.Column] - x, area.Y + _top[range.Row] - y, _left[right + 1] - _left[range.Column], _top[bottom + 1] - _top[range.Row]);
        session.FillRectangle(bounds, Color.FromArgb(28, s_accent.R, s_accent.G, s_accent.B));
        session.DrawRectangle(bounds, s_accent, 2);
    }

    private void DrawHeaders(CanvasDrawingSession session, Rect view, int frozenColumns, int frozenRows, double frozenX, double frozenY)
    {
        using var format = new CanvasTextFormat { FontFamily = Fonts.Text, FontSize = 11, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center, WordWrapping = CanvasWordWrapping.NoWrap };
        session.FillRectangle(0, 0, (float)view.Width, (float)HeaderHeight, s_header);
        session.FillRectangle(0, 0, (float)_headerWidth, (float)view.Height, s_header);
        using (session.CreateLayer(1, new Rect(_headerWidth, 0, Math.Max(0, view.Width - _headerWidth), HeaderHeight)))
        {
            Columns(frozenColumns, _headerWidth + frozenX - (view.X + frozenX), IndexAt(_left, view.X + frozenX), IndexAt(_left, view.X + view.Width));
            session.FillRectangle((float)_headerWidth, 0, (float)frozenX, (float)HeaderHeight, s_header);
            Columns(0, _headerWidth, 0, frozenColumns - 1);
        }

        using (session.CreateLayer(1, new Rect(0, HeaderHeight, _headerWidth, Math.Max(0, view.Height - HeaderHeight))))
        {
            Rows(HeaderHeight + frozenY - (view.Y + frozenY), IndexAt(_top, view.Y + frozenY), IndexAt(_top, view.Y + view.Height));
            session.FillRectangle(0, (float)HeaderHeight, (float)_headerWidth, (float)frozenY, s_header);
            Rows(HeaderHeight, 0, frozenRows - 1);
        }

        session.DrawLine(0, (float)HeaderHeight, (float)view.Width, (float)HeaderHeight, s_border);
        session.DrawLine((float)_headerWidth, 0, (float)_headerWidth, (float)view.Height, s_border);

        void Columns(int from, double origin, int first, int last)
        {
            for (var c = Math.Max(from, first); c <= last; c++)
            {
                var width = _left[c + 1] - _left[c];
                if (width > 0)
                {
                    session.DrawText(Sheet.GetColumnName(c), new Rect(origin + _left[c], 0, width, HeaderHeight), s_headerText, format);
                    session.DrawLine((float)(origin + _left[c + 1]), 0, (float)(origin + _left[c + 1]), (float)HeaderHeight, s_line);
                }
            }
        }

        void Rows(double origin, int first, int last)
        {
            for (var r = first; r <= last; r++)
            {
                var height = _top[r + 1] - _top[r];
                if (height > 0)
                {
                    session.DrawText((r + 1).ToString(CultureInfo.CurrentCulture), new Rect(0, origin + _top[r], _headerWidth, height), s_headerText, format);
                }
            }
        }
    }

    private (int Row, int Column) CellAt(Point point)
    {
        // Cells that stay do not move with the content.
        var view = Viewport;
        var x = (point.X - view.X) / _zoom;
        var y = (point.Y - view.Y) / _zoom;
        var frozenX = _left[Math.Min(_sheet.FrozenColumns, _left.Length - 1)];
        var frozenY = _top[Math.Min(_sheet.FrozenRows, _top.Length - 1)];
        var column = IndexAt(_left, x - _headerWidth < frozenX ? Math.Max(0, x - _headerWidth) : x - _headerWidth + (view.X / _zoom));
        var row = IndexAt(_top, y - HeaderHeight < frozenY ? Math.Max(0, y - HeaderHeight) : y - HeaderHeight + (view.Y / _zoom));
        return _sheet.FindMerged(row, column) is { } range ? (range.Row, range.Column) : (row, column);
    }
}
