namespace PreviewClone.QuickLook.Content;

/// <summary>Text with paragraphs, tables and pictures: what Markdown, Word and RTF files become before they are shown.</summary>
/// <param name="Blocks">The content.</param>
public sealed record FlowDocument(IReadOnlyList<FlowBlock> Blocks)
{
    /// <summary>Gets the size of a page in DIP, or <see langword="null"/> for a document without pages.</summary>
    public FlowPage? Page { get; init; }

    /// <summary>Gets a value indicating whether the file goes on after the last block, but is too long for a preview.</summary>
    public bool IsCut { get; init; }
}

/// <summary>The paper of a document, in DIP.</summary>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
/// <param name="Left">The left margin.</param>
/// <param name="Top">The top margin.</param>
/// <param name="Right">The right margin.</param>
/// <param name="Bottom">The bottom margin.</param>
public sealed record FlowPage(double Width, double Height, double Left, double Top, double Right, double Bottom);

/// <summary>A part of a document.</summary>
public abstract record FlowBlock;

/// <summary>How a paragraph is aligned.</summary>
public enum FlowAlignment
{
    /// <summary>At the left.</summary>
    Left,

    /// <summary>In the middle.</summary>
    Center,

    /// <summary>At the right.</summary>
    Right,

    /// <summary>At both sides.</summary>
    Justify,
}

/// <summary>A paragraph.</summary>
/// <param name="Runs">The text.</param>
public sealed record FlowParagraph(IReadOnlyList<FlowRun> Runs) : FlowBlock
{
    /// <summary>Gets the level of a heading, 1 to 6, or 0.</summary>
    public int Heading { get; init; }

    /// <summary>Gets the alignment.</summary>
    public FlowAlignment Alignment { get; init; }

    /// <summary>Gets the bullet or number in front of it.</summary>
    public string? Marker { get; init; }

    /// <summary>Gets the space at the left, in DIP.</summary>
    public double Indent { get; init; }

    /// <summary>Gets the further space in front of the first line; negative when that starts further left.</summary>
    public double FirstLine { get; init; }

    /// <summary>Gets the space above, in DIP.</summary>
    public double SpaceBefore { get; init; }

    /// <summary>Gets the space below, in DIP.</summary>
    public double SpaceAfter { get; init; }

    /// <summary>Gets the height of a line as a multiple of the usual one.</summary>
    public double LineHeight { get; init; } = 1;

    /// <summary>Gets a value indicating whether it begins a new page.</summary>
    public bool StartsPage { get; init; }

    /// <summary>Gets the text without its formatting.</summary>
    public string Text => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>Text with one formatting, or a picture.</summary>
/// <param name="Text">The text.</param>
public sealed record FlowRun(string Text)
{
    /// <summary>Gets a value indicating whether it is bold.</summary>
    public bool IsBold { get; init; }

    /// <summary>Gets a value indicating whether it is italic.</summary>
    public bool IsItalic { get; init; }

    /// <summary>Gets a value indicating whether it is underlined.</summary>
    public bool IsUnderlined { get; init; }

    /// <summary>Gets a value indicating whether it is struck out.</summary>
    public bool IsStruck { get; init; }

    /// <summary>Gets a value indicating whether it is code inside a sentence.</summary>
    public bool IsCode { get; init; }

    /// <summary>Gets 1 for superscript and -1 for subscript.</summary>
    public int Level { get; init; }

    /// <summary>Gets the size in DIP, or 0 for the usual one.</summary>
    public double Size { get; init; }

    /// <summary>
    /// Gets the font, or <see langword="null"/> for the usual one. A name can also be the address of a font file for the parts of
    /// Windows that draw text; a look at a document must not open one, so that only plain names are kept.
    /// </summary>
    public string? Font { get; init => field = value is { Length: > 0 and <= 64 } && value.AsSpan().IndexOfAny(@"\/:#") < 0 ? value : null; }

    /// <summary>Gets the colour as 0xRRGGBB, or <see langword="null"/> for the usual one.</summary>
    public int? Color { get; init; }

    /// <summary>Gets the colour behind the text as 0xRRGGBB.</summary>
    public int? Highlight { get; init; }

    /// <summary>Gets the address it leads to.</summary>
    public string? Link { get; init; }

    /// <summary>Gets a picture instead of text.</summary>
    public FlowImage? Image { get; init; }
}

/// <summary>A picture inside a document.</summary>
/// <param name="Data">The file, or <see langword="null"/> when it is at <paramref name="Path"/>.</param>
/// <param name="Path">A file on this PC.</param>
/// <param name="Description">The text for people who cannot see it.</param>
/// <param name="Width">The width in DIP, or 0 for its own.</param>
/// <param name="Height">The height in DIP, or 0 for its own.</param>
public sealed record FlowImage(byte[]? Data, string? Path, string Description, double Width = 0, double Height = 0);

/// <summary>A list.</summary>
/// <param name="Items">The items.</param>
public sealed record FlowList(IReadOnlyList<FlowListItem> Items) : FlowBlock;

/// <summary>An item of a list.</summary>
/// <param name="Marker">The bullet or number.</param>
/// <param name="IsChecked">The state of its check box, or <see langword="null"/> without one.</param>
/// <param name="Blocks">The content.</param>
public sealed record FlowListItem(string Marker, bool? IsChecked, IReadOnlyList<FlowBlock> Blocks);

/// <summary>A quotation.</summary>
/// <param name="Blocks">The content.</param>
public sealed record FlowQuote(IReadOnlyList<FlowBlock> Blocks) : FlowBlock;

/// <summary>Source code.</summary>
/// <param name="Language">The language as the document calls it, or an empty string.</param>
/// <param name="Lines">The lines.</param>
public sealed record FlowCode(string Language, IReadOnlyList<string> Lines) : FlowBlock;

/// <summary>A line across the page.</summary>
public sealed record FlowRule : FlowBlock;

/// <summary>A table.</summary>
/// <param name="Rows">The rows.</param>
public sealed record FlowTable(IReadOnlyList<FlowTableRow> Rows) : FlowBlock
{
    /// <summary>Gets the widths of the columns in DIP; empty when they follow the content.</summary>
    public IReadOnlyList<double> Widths { get; init; } = [];

    /// <summary>Gets where a table stands that is narrower than the page.</summary>
    public FlowAlignment Alignment { get; init; }

    /// <summary>Gets a value indicating whether the cells have lines around them.</summary>
    public bool HasBorders { get; init; } = true;

    /// <summary>Gets a value indicating whether it begins a new page.</summary>
    public bool StartsPage { get; init; }
}

/// <summary>A row of a table.</summary>
/// <param name="Cells">The cells.</param>
/// <param name="IsHeader">Whether it is the heading of the table.</param>
public sealed record FlowTableRow(IReadOnlyList<FlowTableCell> Cells, bool IsHeader = false);

/// <summary>A cell of a table.</summary>
/// <param name="Blocks">The content.</param>
/// <param name="Span">How many columns it covers.</param>
/// <param name="Fill">The colour behind it as 0xRRGGBB, or <see langword="null"/>.</param>
/// <param name="IsCovered">Whether the cell above reaches down here.</param>
public sealed record FlowTableCell(IReadOnlyList<FlowBlock> Blocks, int Span = 1, int? Fill = null, bool IsCovered = false);
