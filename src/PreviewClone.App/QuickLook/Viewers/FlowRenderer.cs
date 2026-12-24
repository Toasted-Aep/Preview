using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.QuickLook.Content;
using Windows.UI;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Turns the text of documents into XAML.</summary>
/// <param name="isPaper">Whether it is printed on white paper with the colours of the document; otherwise it follows the theme.</param>
/// <param name="isDark">Whether the theme is dark.</param>
/// <param name="scale">Makes everything larger or smaller.</param>
internal sealed class FlowRenderer(bool isPaper, bool isDark, double scale = 1)
{
    private const int MostCodeLines = 3000;
    private const double ListIndent = 26;
    private const int MostRows = 1000;
    private const int MostCells = 6000;
    private const int MostColumns = 200;
    private const int DarkText = 0x1D1D1F;
    private static readonly Dictionary<string, FontFamily> s_fonts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, SolidColorBrush> s_brushes = [];
    private static WeakReference? s_selected;
    private MenuFlyout? _menu;
    private static readonly double[] s_headings = [26, 21, 17.5, 15.5, 14.5, 13.5];

    /// <summary>Gets the usual size of the text.</summary>
    public double TextSize => (isPaper ? 14.67 : 14.5) * scale;

    /// <summary>Gets the colour of the text.</summary>
    public Brush Text { get; } = Solid(isPaper || !isDark ? 0x1D1D1F : 0xF2F2F5);

    private string UsualFont => isPaper ? "Calibri, Segoe UI" : "Segoe UI Variable Text, Segoe UI";

    private Brush Muted { get; } = Solid(isPaper || !isDark ? 0x6E6E73 : 0xA1A1A8);

    private Brush Line { get; } = Solid(isPaper ? 0xA6A6A6 : isDark ? 0x48484A : 0xD2D2D7);

    private Brush Shade { get; } = Solid(isPaper || !isDark ? 0xF2F2F5 : 0x2A2A2D);

    private Brush LinkBrush { get; } = Solid(isPaper || !isDark ? 0x0A66D0 : 0x4DA3FF);

    /// <summary>Makes a brush.</summary>
    /// <param name="color">0xRRGGBB.</param>
    /// <returns>The brush.</returns>
    public static SolidColorBrush Solid(int color)
    {
        // Documents use few colours, but for thousands of words and cells.
        if (s_brushes.Count > 500)
        {
            s_brushes.Clear();
        }

        return s_brushes.TryGetValue(color, out var brush) ? brush : s_brushes[color] = new SolidColorBrush(Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
    }

    private static FontFamily FontOf(string name)
    {
        if (s_fonts.Count > 200)
        {
            s_fonts.Clear();
        }

        return s_fonts.TryGetValue(name, out var font) ? font : s_fonts[name] = new FontFamily(name);
    }

    /// <summary>
    /// Divides a document into elements that a list shows one below the other. Text without anything else between it stays together, so
    /// that it can be selected in one go.
    /// </summary>
    /// <param name="blocks">The blocks.</param>
    /// <param name="longest">The most paragraphs in one element.</param>
    /// <returns>Functions that make the elements when they come into view.</returns>
    public List<Func<FrameworkElement>> CreateSections(IReadOnlyList<FlowBlock> blocks, int longest = 40)
    {
        var sections = new List<Func<FrameworkElement>>();
        var paragraphs = new List<(FlowParagraph Paragraph, double Indent, string? Marker, bool? Check)>();
        var ends = new HashSet<FlowParagraph>(ReferenceEqualityComparer.Instance);
        Add(blocks, 0);
        Flush();
        return sections;

        void Flush()
        {
            if (paragraphs.Count > 0)
            {
                var content = paragraphs.ToArray();
                paragraphs.Clear();
                sections.Add(() => CreateText(content, ends));
            }
        }

        void Add(IReadOnlyList<FlowBlock> items, double indent)
        {
            foreach (var block in items)
            {
                switch (block)
                {
                    case FlowParagraph paragraph:
                        paragraphs.Add((paragraph, indent, null, null));
                        if (paragraphs.Count >= longest || paragraph.Heading is 1 or 2)
                        {
                            Flush(); // a line follows large headings
                        }

                        if (paragraph.Heading is 1 or 2)
                        {
                            sections.Add(() => new Border { Height = 1, Background = Line, Margin = new Thickness(indent, 0, 0, 12 * scale) });
                        }

                        break;
                    case FlowList list:
                        foreach (var item in list.Items)
                        {
                            var isFirst = true;
                            foreach (var child in item.Blocks)
                            {
                                if (child is FlowParagraph text)
                                {
                                    paragraphs.Add((text, indent + (ListIndent * scale), isFirst ? item.Marker : null, isFirst ? item.IsChecked : null));
                                    if (paragraphs.Count >= longest)
                                    {
                                        Flush();
                                    }
                                }
                                else
                                {
                                    Add([child], indent + (ListIndent * scale));
                                }

                                isFirst = false;
                            }
                        }

                        if (indent == 0 && paragraphs.Count > 0)
                        {
                            ends.Add(paragraphs[^1].Paragraph); // the usual space follows the list
                        }

                        break;
                    case FlowQuote quote:
                        Flush();
                        sections.Add(() => CreateQuote(quote, indent));
                        break;
                    case FlowCode code:
                        Flush();
                        sections.Add(() => CreateCode(code, indent));
                        break;
                    case FlowTable table:
                        Flush();
                        sections.Add(() => new Grid { Margin = new Thickness(indent, 2, 0, 14 * scale), HorizontalAlignment = HorizontalAlignment.Left, Children = { CreateTable(table, null) } });
                        break;
                    case FlowRule:
                        Flush();
                        sections.Add(() => new Border { Height = 1, Background = Line, Margin = new Thickness(indent, 10 * scale, 0, 18 * scale) });
                        break;
                }
            }
        }
    }

    /// <summary>Makes a text that can be selected.</summary>
    /// <returns>The empty element.</returns>
    public RichTextBlock CreateTextBlock()
    {
        var text = new RichTextBlock
        {
            FontSize = TextSize,
            Foreground = Text,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            SelectionHighlightColor = Solid(0x2F7CF6),
            FontFamily = FontOf(UsualFont),
        };
        text.SelectionChanged += (_, _) => OnSelected(text);
        text.ContextFlyout = _menu ??= CreateMenu();
        return text;
    }

    /// <summary>The usual menu of a text would also copy the invisible characters of empty paragraphs.</summary>
    private static MenuFlyout CreateMenu()
    {
        var clicked = new WeakReference<RichTextBlock?>(null);
        var copy = new MenuFlyoutItem { Text = "Copy", KeyboardAcceleratorTextOverride = "Ctrl+C" };
        copy.Click += (_, _) => UiThread.Guard(() => SectionList.CopySelection(clicked.TryGetTarget(out var text) ? [text] : []));
        var all = new MenuFlyoutItem { Text = "Select All", KeyboardAcceleratorTextOverride = "Ctrl+A" };
        all.Click += (_, _) => UiThread.Guard(() => (clicked.TryGetTarget(out var text) ? text : null)?.SelectAll());
        var menu = new MenuFlyout { Items = { copy, all } };
        menu.Opening += (sender, _) =>
        {
            var text = ((MenuFlyout)sender!).Target as RichTextBlock;
            clicked.SetTarget(text);
            copy.IsEnabled = text is not null && TextMarks.Clean(text.SelectedText).Length > 0;
        };
        return menu;
    }

    /// <summary>Makes a text of a document with a layout of its own.</summary>
    /// <param name="paragraphs">Its paragraphs.</param>
    /// <param name="width">The room for it.</param>
    /// <returns>The element.</returns>
    public RichTextBlock CreateText(IReadOnlyList<FlowParagraph> paragraphs, double width)
    {
        var text = CreateTextBlock();
        var marks = new TextMarks();
        foreach (var paragraph in paragraphs)
        {
            text.Blocks.Add(CreateParagraph(paragraph, paragraph.Indent, paragraph.Marker, null, paragraph.FirstLine, width, marks));
        }

        marks.Apply(text);
        return text;
    }

    /// <summary>Makes a table.</summary>
    /// <param name="table">The table.</param>
    /// <param name="width">The room for it, or <see langword="null"/> when its content decides.</param>
    /// <returns>The element.</returns>
    public FrameworkElement CreateTable(FlowTable table, double? width)
    {
        if (width is not null)
        {
            var rows = new StackPanel();
            foreach (var row in CreateRows(table, width.Value).Take(ShownRows(table)))
            {
                rows.Children.Add(row);
            }

            return rows;
        }

        var shown = ShownRows(table);
        var columns = ColumnsOf(table);
        var grid = new Grid { BorderBrush = Line, BorderThickness = new Thickness(1, 1, 0, 0), CornerRadius = new CornerRadius(4) };
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 420 * scale });
        }

        for (var r = 0; r < shown; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var column = 0;
            foreach (var cell in table.Rows[r].Cells)
            {
                if (column >= columns)
                {
                    break;
                }

                var border = new Border
                {
                    BorderBrush = Line,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(12 * scale, 6 * scale, 12 * scale, 6 * scale),
                    Background = table.Rows[r].IsHeader ? Shade : r % 2 == 0 && r > 0 && !isPaper ? new SolidColorBrush(isDark ? Color.FromArgb(10, 255, 255, 255) : Color.FromArgb(8, 0, 0, 0)) : null,
                    Child = CreateCell(cell, table.Rows[r].IsHeader),
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, column);
                Grid.SetColumnSpan(border, cell.Span);
                grid.Children.Add(border);
                column += cell.Span;
            }
        }

        // A wide table scrolls by itself; the text around it stays where it is.
        var content = shown == table.Rows.Count && columns < MostColumns ? (FrameworkElement)grid
            : new StackPanel { Children = { grid, new TextBlock { Text = "The table is longer than this preview.", FontSize = TextSize, Foreground = Muted, Margin = new Thickness(0, 8 * scale, 0, 0) } } };
        return new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    /// <summary>Makes a paragraph.</summary>
    /// <param name="source">The paragraph.</param>
    /// <param name="indent">The space at the left.</param>
    /// <param name="marker">The bullet or number.</param>
    /// <param name="check">The state of its check box, or <see langword="null"/>.</param>
    /// <param name="firstLine">The further space of the first line.</param>
    /// <param name="width">The room for pictures.</param>
    /// <param name="marks">Receives the coloured backgrounds; the paragraph follows the ones it was given before.</param>
    /// <param name="isStrong">Whether the text is bold, as in the header of a table.</param>
    /// <returns>The XAML paragraph.</returns>
    public Paragraph CreateParagraph(FlowParagraph source, double indent, string? marker, bool? check, double firstLine, double width, TextMarks marks, bool isStrong = false)
    {
        var isHeading = source.Heading > 0 && !isPaper;
        var size = isHeading ? s_headings[source.Heading - 1] * scale : source.Runs.Where(r => r.Size > 0).Select(r => r.Size * scale).DefaultIfEmpty(TextSize).Max();
        var paragraph = new Paragraph
        {
            FontSize = size,
            Margin = isPaper ? new Thickness(indent * scale, source.SpaceBefore * scale, 0, source.SpaceAfter * scale)
                : isHeading ? new Thickness(indent, (source.Heading == 1 ? 4 : 14) * scale, 0, (source.Heading <= 2 ? 8 : 6) * scale)
                : new Thickness(indent, 0, 0, (marker is null ? 14 : 6) * scale),
            TextAlignment = AlignmentOf(source),
        };
        if (isHeading)
        {
            paragraph.FontWeight = FontWeights.SemiBold;
        }

        if (source.Runs.All(r => r.Image is null))
        {
            paragraph.LineHeight = size * (isPaper ? 1.22 * source.LineHeight : isHeading ? 1.25 : 1.5);
            paragraph.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }

        if (marker is not null || check is not null)
        {
            // The marker stands in front of the text, in a box as wide as the indent of the first line.
            var room = isPaper ? Math.Clamp(-firstLine, 12, Math.Max(12, indent)) * scale : ListIndent * scale;
            paragraph.TextIndent = -room;
            paragraph.Inlines.Add(CreateMarker(marker ?? string.Empty, check, room, size, source));
        }
        else if (firstLine != 0)
        {
            paragraph.TextIndent = Math.Max(firstLine, -indent) * scale;
        }

        foreach (var run in source.Runs)
        {
            foreach (var inline in CreateInlines(run, size, isHeading, width - (indent * scale), isStrong))
            {
                paragraph.Inlines.Add(inline);
            }

            marks.Add(run.Image is null ? run.Text.Length : 0, run.Highlight ?? (run.IsCode ? isPaper || !isDark ? 0xF2F2F5 : 0x333338 : null), ColorOf(run));
        }

        marks.End(paragraph);
        return paragraph;
    }

    /// <summary>Returns the colour of text on a coloured background, which is light also in dark mode.</summary>
    private int ColorOf(FlowRun run)
        => run.IsCode ? isPaper || !isDark ? 0xA2206A : 0xFF9AC4
            : isPaper ? run.Color ?? (run.Link is null ? DarkText : 0x0A66D0)
            : DarkText;

    private static int ShownRows(FlowTable table)
    {
        var cells = 0;
        var rows = 0;
        while (rows < Math.Min(MostRows, table.Rows.Count) && cells < MostCells)
        {
            cells += table.Rows[rows++].Cells.Count;
        }

        return rows;
    }

    private static int ColumnsOf(FlowTable table) => table.Rows.Count == 0 ? 0 : Math.Min(MostColumns, table.Rows.Max(r => r.Cells.Sum(c => c.Span)));

    /// <summary>A document consists of many texts, but only one of them has a selection.</summary>
    private static void OnSelected(FrameworkElement text)
    {
        var (start, end) = text is RichTextBlock rich ? (rich.SelectionStart, rich.SelectionEnd) : (((TextBlock)text).SelectionStart, ((TextBlock)text).SelectionEnd);
        if (start is null || end is null || start.Offset == end.Offset || ReferenceEquals(s_selected?.Target, text))
        {
            return;
        }

        switch (s_selected?.Target)
        {
            case RichTextBlock { ContentStart: { } before } last:
                last.Select(before, before);
                break;
            case TextBlock { ContentStart: { } before } last:
                last.Select(before, before);
                break;
        }

        s_selected = new WeakReference(text);
    }

    private static InlineUIContainer CreateMarker(string marker, bool? check, double room, double size, FlowParagraph source)
    {
        FrameworkElement content;
        double descent;
        if (check is { } isChecked)
        {
            content = new FontIcon { Glyph = isChecked ? "\uE73A" : "\uE739", FontSize = size * 1.05, HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(content, isChecked ? "Done" : "Not done");
            descent = size * 0.16;
        }
        else
        {
            var text = new TextBlock { Text = marker, FontSize = size, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 0, 4, 0) };
            if (source.Runs.FirstOrDefault() is { Color: { } color })
            {
                text.Foreground = Solid(color);
            }

            text.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            descent = text.DesiredSize.Height - text.BaselineOffset;
            content = text;
        }

        // An element stands on the line with its lower edge; its own text has to stand there instead.
        return new InlineUIContainer { Child = new Grid { MinWidth = room, Children = { content }, Margin = new Thickness(0, 0, 0, -descent), IsHitTestVisible = false } };
    }

    private IEnumerable<Inline> CreateInlines(FlowRun run, double size, bool isHeading, double width, bool isStrong)
    {
        if (run.Image is { } image)
        {
            yield return new InlineUIContainer { Child = DocumentImage.Create(image, Math.Max(40, width)) };
            yield break;
        }

        // A Run ignores line ends.
        var parts = run.Text.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                yield return new LineBreak();
            }

            if (parts[i].Length == 0)
            {
                continue;
            }

            var text = new Run { Text = parts[i], FontSize = Math.Max(1, (run.Size > 0 && !isHeading ? run.Size * scale : size) * (run.Level != 0 ? 0.7 : run.IsCode ? 0.92 : 1)) };
            text.FontWeight = run.IsBold ? FontWeights.Bold : isHeading || isStrong ? FontWeights.SemiBold : FontWeights.Normal;
            text.FontStyle = run.IsItalic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            text.TextDecorations = (run.IsUnderlined ? Windows.UI.Text.TextDecorations.Underline : 0) | (run.IsStruck ? Windows.UI.Text.TextDecorations.Strikethrough : 0);
            if (run.IsCode)
            {
                text.FontFamily = FontOf("Cascadia Mono, Consolas");
                text.Foreground = Solid(isPaper || !isDark ? 0xA2206A : 0xFF9AC4);
            }
            else if (run.Font is { } font)
            {
                text.FontFamily = FontOf(font);
            }

            if (run.Level != 0)
            {
                Typography.SetVariants(text, run.Level > 0 ? FontVariants.Superscript : FontVariants.Subscript);
                text.FontSize = size;
            }

            if (run.Color is { } color && isPaper)
            {
                text.Foreground = Solid(color);
            }

            if (run.Link is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
            {
                var hyperlink = new Hyperlink { UnderlineStyle = isPaper ? UnderlineStyle.Single : UnderlineStyle.None, NavigateUri = uri, Foreground = LinkBrush, Inlines = { text } };
                ToolTipService.SetToolTip(hyperlink, uri.ToString());
                yield return hyperlink;
            }
            else
            {
                yield return text;
            }
        }
    }

    private RichTextBlock CreateText(IReadOnlyList<(FlowParagraph Paragraph, double Indent, string? Marker, bool? Check)> paragraphs, HashSet<FlowParagraph> ends)
    {
        var text = CreateTextBlock();
        var marks = new TextMarks();
        foreach (var (paragraph, indent, marker, check) in paragraphs)
        {
            var block = CreateParagraph(paragraph, indent, marker, check, 0, 860, marks);
            if (ends.Contains(paragraph))
            {
                block.Margin = new Thickness(indent, 0, 0, 14 * scale);
            }

            text.Blocks.Add(block);
        }

        marks.Apply(text);
        return text;
    }

    private Grid CreateQuote(FlowQuote quote, double indent)
    {
        var content = new StackPanel();
        foreach (var section in CreateSections(quote.Blocks))
        {
            content.Children.Add(section());
        }

        foreach (var text in content.Children.OfType<RichTextBlock>())
        {
            text.Foreground = Muted;
        }

        return new Grid
        {
            Margin = new Thickness(indent, 0, 0, 14 * scale),
            Children = { new Border { Width = 3.5, HorizontalAlignment = HorizontalAlignment.Left, Background = Line, CornerRadius = new CornerRadius(2) }, new Grid { Margin = new Thickness(18 * scale, 4, 0, -8), Children = { content } } },
        };
    }

    private FrameworkElement CreateCode(FlowCode code, double indent)
    {
        var highlighter = CodeHighlighter.For(code.Language.Split([' ', ',', '{'], 2)[0]);
        var text = CreateTextBlock();
        text.FontFamily = FontOf("Cascadia Mono, Consolas");
        text.FontSize = 12.5 * scale;
        text.TextWrapping = TextWrapping.NoWrap;
        var paragraph = new Paragraph { LineHeight = 19 * scale, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        var state = 0;
        var tokens = new List<CodeToken>();
        foreach (var line in code.Lines.Take(MostCodeLines))
        {
            if (paragraph.Inlines.Count > 0)
            {
                paragraph.Inlines.Add(new LineBreak());
            }

            tokens.Clear();
            state = highlighter.Next(line, state, tokens);
            var position = 0;
            foreach (var token in tokens)
            {
                Add(line[position..token.Start], CodeTokenKind.Plain);
                Add(line.Substring(token.Start, token.Length), token.Kind);
                position = token.Start + token.Length;
            }

            Add(line[position..], CodeTokenKind.Plain);
            if (line.Length == 0)
            {
                paragraph.Inlines.Add(new Run { Text = " " });
            }
        }

        text.Blocks.Add(paragraph);
        var isCut = code.Lines.Count > MostCodeLines;
        var box = new Border
        {
            Margin = new Thickness(indent, 0, 0, (isCut ? 8 : 16) * scale),
            Background = Shade,
            CornerRadius = new CornerRadius(8),
            Child = new ScrollViewer { Content = text, Padding = new Thickness(14 * scale, 12 * scale, 14 * scale, 12 * scale), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        return !isCut ? box
            : new StackPanel { Children = { box, new TextBlock { Text = "The code is longer than this preview.", FontSize = TextSize, Foreground = Muted, Margin = new Thickness(indent, 0, 0, 16 * scale) } } };

        void Add(string part, CodeTokenKind kind)
        {
            if (part.Length > 0)
            {
                paragraph.Inlines.Add(new Run { Text = part, Foreground = new SolidColorBrush(CodeView.ColorOf(kind, isDark && !isPaper)) });
            }
        }
    }

    /// <summary>Makes the rows of a table one by one, so that a page can end between two of them.</summary>
    /// <param name="table">The table.</param>
    /// <param name="width">The room for it.</param>
    /// <returns>The rows, each made when it is asked for.</returns>
    public IEnumerable<Grid> CreateRows(FlowTable table, double width)
    {
        var columns = Math.Max(Math.Min(MostColumns, table.Widths.Count), ColumnsOf(table));
        var widths = Enumerable.Range(0, columns).Select(i => i < table.Widths.Count && table.Widths[i] > 0 ? table.Widths[i] * scale : 0).ToArray();
        var known = widths.Sum();
        var unknown = widths.Count(w => w == 0);
        for (var i = 0; i < columns; i++)
        {
            widths[i] = widths[i] == 0 ? Math.Max(30, (width - known) / unknown) : widths[i];
        }

        var factor = Math.Min(1, width / Math.Max(1, widths.Sum()));
        var place = table.Alignment switch { FlowAlignment.Center => HorizontalAlignment.Center, FlowAlignment.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Left };
        foreach (var row in table.Rows)
        {
            var grid = new Grid { Width = widths.Sum() * factor, HorizontalAlignment = place };
            foreach (var w in widths)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w * factor) });
            }

            var column = 0;
            foreach (var cell in row.Cells)
            {
                if (column >= columns)
                {
                    break;
                }

                var border = new Border
                {
                    BorderBrush = Line,
                    BorderThickness = table.HasBorders ? new Thickness(column == 0 ? 1 : 0, ReferenceEquals(row, table.Rows[0]) ? 1 : 0, 1, 1) : default,
                    Background = cell.Fill is { } fill ? Solid(fill) : null,
                    Padding = new Thickness(7 * scale, 3 * scale, 7 * scale, 3 * scale),
                    Child = cell.IsCovered ? null : CreateCell(cell, row.IsHeader),
                };
                Grid.SetColumn(border, Math.Min(column, Math.Max(0, columns - 1)));
                Grid.SetColumnSpan(border, cell.Span);
                grid.Children.Add(border);
                column += cell.Span;
            }

            yield return grid;
        }
    }

    /// <summary>
    /// Makes the content of a cell that is only text, as most are. A table has thousands of them, and this element needs a fraction of
    /// the time and memory of one for whole documents.
    /// </summary>
    private TextBlock CreatePlainCell(FlowParagraph paragraph, bool isStrong)
    {
        var run = paragraph.Runs.Count > 0 ? paragraph.Runs[0] : new FlowRun(string.Empty);
        var size = run.Size > 0 ? run.Size * scale : TextSize;
        var text = new TextBlock
        {
            Text = run.Text,
            FontSize = size,
            FontFamily = FontOf(run.Font ?? UsualFont),
            FontWeight = run.IsBold ? FontWeights.Bold : isStrong ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = run.IsItalic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            Foreground = isPaper && run.Color is { } color ? Solid(color) : Text,
            IsTextSelectionEnabled = true,
            SelectionHighlightColor = Solid(0x2F7CF6),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = AlignmentOf(paragraph),
            LineHeight = size * (isPaper ? 1.22 * paragraph.LineHeight : 1.5),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = isPaper ? new Thickness(paragraph.Indent * scale, paragraph.SpaceBefore * scale, 0, 0) : default,
        };
        text.SelectionChanged += (_, _) => OnSelected(text);
        return text;
    }

    private static bool IsPlain(FlowTableCell cell)
        => cell.Blocks is [FlowParagraph { Marker: null, FirstLine: 0, Heading: 0, Runs.Count: <= 1 } paragraph]
            && (paragraph.Runs.Count == 0 || paragraph.Runs[0] is { Image: null, Link: null, Highlight: null, IsCode: false, IsUnderlined: false, IsStruck: false, Level: 0 });

    private static TextAlignment AlignmentOf(FlowParagraph paragraph)
        => paragraph.Alignment switch { FlowAlignment.Center => TextAlignment.Center, FlowAlignment.Right => TextAlignment.Right, FlowAlignment.Justify => TextAlignment.Justify, _ => TextAlignment.Left };

    private FrameworkElement CreateCell(FlowTableCell cell, bool isHeader)
    {
        if (IsPlain(cell))
        {
            return CreatePlainCell((FlowParagraph)cell.Blocks[0], isHeader && !isPaper);
        }

        var text = CreateTextBlock();
        var marks = new TextMarks();
        var content = new StackPanel();
        foreach (var block in cell.Blocks)
        {
            if (block is FlowTable inner)
            {
                content.Children.Add(CreateTable(inner, null));
                continue;
            }

            if (block is FlowParagraph paragraph)
            {
                var xaml = CreateParagraph(paragraph, isPaper ? paragraph.Indent : 0, paragraph.Marker, null, paragraph.FirstLine, 400, marks, isStrong: isHeader && !isPaper);
                xaml.Margin = isPaper ? new Thickness(paragraph.Indent * scale, paragraph.SpaceBefore * scale, 0, 0) : default;
                text.Blocks.Add(xaml);
            }
        }

        marks.Apply(text);
        if (content.Children.Count == 0)
        {
            return text;
        }

        content.Children.Insert(0, text);
        return content;
    }
}
