using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Full-text search options.</summary>
/// <param name="MatchCase">Whether the search is case-sensitive.</param>
/// <param name="WholeWord">Whether only whole words match.</param>
/// <param name="MaxHits">The maximum number of hits to return.</param>
/// <param name="PageIndices">The pages to search, or <see langword="null"/> for all pages.</param>
public sealed record PdfSearchOptions(bool MatchCase = false, bool WholeWord = false, int MaxHits = 1000, IReadOnlyList<int>? PageIndices = null)
{
    /// <summary>Gets the default options (case-insensitive, all pages, 1000 hits).</summary>
    public static PdfSearchOptions Default { get; } = new();
}

/// <summary>One search hit.</summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="CharIndex">The index of the first matched character in the page text.</param>
/// <param name="CharCount">The number of matched characters.</param>
/// <param name="Quads">The highlight rectangles in PDF user space points.</param>
/// <param name="Excerpt">A short text excerpt around the hit (for the sidebar).</param>
public sealed record PdfSearchHit(int PageIndex, int CharIndex, int CharCount, IReadOnlyList<RectD> Quads, string Excerpt)
{
    /// <summary>
    /// Gets where the matched text starts inside <see cref="Excerpt"/>, or -1 when unknown (the sidebar then locates the query
    /// itself; see <see cref="PdfSearchSnippet.From"/>).
    /// </summary>
    public int ExcerptMatchStart { get; init; } = -1;

    /// <summary>Gets the length of the matched text inside <see cref="Excerpt"/> (0 when <see cref="ExcerptMatchStart"/> is unknown).</summary>
    public int ExcerptMatchLength { get; init; }

    /// <summary>Gets where the hit was found: the PDF's own text or recognised (Live Text OCR) text.</summary>
    public PdfSearchHitSource Source { get; init; }
}

/// <summary>One node of the document outline (table of contents).</summary>
/// <param name="Title">The title.</param>
/// <param name="PageIndex">The target page, or -1 when the node has no destination.</param>
/// <param name="Children">The child nodes.</param>
/// <param name="Location">The target point in PDF user space, if specified.</param>
public sealed record PdfOutlineNode(string Title, int PageIndex, IReadOnlyList<PdfOutlineNode> Children, PointD? Location = null)
{
    /// <summary>Gets a value indicating whether the node navigates somewhere.</summary>
    public bool HasDestination => PageIndex >= 0;
}

/// <summary>A link annotation on a page.</summary>
/// <param name="Bounds">The active area in PDF user space points.</param>
/// <param name="DestinationPageIndex">The internal destination page, or <see langword="null"/>.</param>
/// <param name="DestinationLocation">The internal destination point in PDF user space, if specified.</param>
/// <param name="Uri">The external URI, or <see langword="null"/>.</param>
public sealed record PdfLinkInfo(RectD Bounds, int? DestinationPageIndex, PointD? DestinationLocation, string? Uri)
{
    /// <summary>Gets a value indicating whether the link targets a page of the same document.</summary>
    public bool IsInternal => DestinationPageIndex is not null;
}

/// <summary>The type of an AcroForm field.</summary>
public enum PdfFormFieldKind
{
    /// <summary>Unknown type.</summary>
    Unknown,

    /// <summary>Push button.</summary>
    PushButton,

    /// <summary>Check box.</summary>
    CheckBox,

    /// <summary>Radio button.</summary>
    RadioButton,

    /// <summary>Combo box.</summary>
    ComboBox,

    /// <summary>List box.</summary>
    ListBox,

    /// <summary>Text field.</summary>
    TextField,

    /// <summary>Signature field.</summary>
    Signature,
}

/// <summary>An AcroForm field widget on a page.</summary>
/// <param name="Name">The fully qualified field name.</param>
/// <param name="Kind">The field type.</param>
/// <param name="PageIndex">The zero-based page index of the widget.</param>
/// <param name="Bounds">The widget rectangle in PDF user space points.</param>
/// <param name="Value">The current value.</param>
/// <param name="IsReadOnly">Whether the field is read-only.</param>
/// <param name="IsRequired">Whether the field is required.</param>
/// <param name="Options">The choices of combo/list boxes, or <see langword="null"/>.</param>
/// <param name="IsChecked">The state of check boxes/radio buttons, or <see langword="null"/>.</param>
public sealed record PdfFormFieldInfo(
    string Name,
    PdfFormFieldKind Kind,
    int PageIndex,
    RectD Bounds,
    string? Value,
    bool IsReadOnly,
    bool IsRequired,
    IReadOnlyList<string>? Options,
    bool? IsChecked)
{
    /// <summary>Gets the maximum text length (<c>/MaxLen</c>), or <see langword="null"/> (M3 form editors).</summary>
    public int? MaxLength { get; init; }

    /// <summary>Gets the field flags relevant to editing (M3).</summary>
    public PdfFormFieldFlags Flags { get; init; }

    /// <summary>Gets the alternate (tooltip) name <c>/TU</c>, used as the AutoFill label, or <see langword="null"/>.</summary>
    public string? AlternateName { get; init; }

    /// <summary>Gets the export ("on") value of a check box or radio button widget, or <see langword="null"/>.</summary>
    public string? ExportValue { get; init; }

    /// <summary>Gets the widget's annotation index on its page (addresses the widget for writes), or -1 when unknown.</summary>
    public int WidgetIndex { get; init; } = -1;

    /// <summary>Gets the default appearance font size in points (0 = auto), or <see langword="null"/>.</summary>
    public double? FontSize { get; init; }

    /// <summary>Gets a value indicating whether the field accepts input in the editors (not read-only, not a button/signature).</summary>
    public bool IsEditable => !IsReadOnly && Kind is not (PdfFormFieldKind.PushButton or PdfFormFieldKind.Signature or PdfFormFieldKind.Unknown);

    /// <summary>
    /// Gets a value indicating whether the widget is not shown to the user: its annotation flags say Invisible, Hidden or
    /// NoView. Such widgets are skipped by Tab navigation and never receive AutoFill values.
    /// </summary>
    public bool IsHidden { get; init; }

    /// <summary>
    /// Gets a value indicating whether one-click AutoFill may write personal information into the field: an editable,
    /// visible, non-password text-like field with a usable area (at least 2 × 2 pt). A crafted form cannot collect the
    /// profile through hidden, zero-size or masked fields (the caller also rejects widgets mostly outside the page).
    /// </summary>
    public bool AcceptsAutoFill
        => IsEditable && !IsHidden && (Flags & PdfFormFieldFlags.Password) == 0
            && Kind is PdfFormFieldKind.TextField or PdfFormFieldKind.ComboBox
            && Math.Abs(Bounds.Width) >= 2 && Math.Abs(Bounds.Height) >= 2;
}

/// <summary>AcroForm field flags relevant to the M3 form editors (from <c>/Ff</c>).</summary>
[Flags]
public enum PdfFormFieldFlags
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Multi-line text.</summary>
    Multiline = 1 << 0,

    /// <summary>Password text (masked).</summary>
    Password = 1 << 1,

    /// <summary>Comb text (requires <see cref="PdfFormFieldInfo.MaxLength"/>).</summary>
    Comb = 1 << 2,

    /// <summary>Do not scroll / limit to the visible area.</summary>
    DoNotScroll = 1 << 3,

    /// <summary>Editable combo box.</summary>
    Editable = 1 << 4,

    /// <summary>Multi-select list box.</summary>
    MultiSelect = 1 << 5,

    /// <summary>Radio buttons in unison / no toggle to off.</summary>
    NoToggleToOff = 1 << 6,
}
