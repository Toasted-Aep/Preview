namespace PreviewClone.Core.Coordinates;

/// <summary>Spacing and scale parameters of <see cref="PdfPageLayoutEngine"/> (all lengths in view DIPs).</summary>
public sealed record PdfPageLayoutOptions
{
    /// <summary>Gets the default options.</summary>
    public static PdfPageLayoutOptions Default { get; } = new();

    /// <summary>Gets the vertical gap between consecutive pages in continuous scroll.</summary>
    public double PageSpacing { get; init; } = 12;

    /// <summary>Gets the horizontal gap between the two pages of a spread in <c>TwoPages</c> mode.</summary>
    public double SpreadGap { get; init; } = 8;

    /// <summary>Gets the margin around the content on every side.</summary>
    public double Margin { get; init; } = 16;

    /// <summary>
    /// Gets the layout scale at 100 % zoom in DIPs per PDF point: 1 for "1 point = 1 screen pixel"
    /// (<c>ScaleMode.PixelPerPoint</c>) or 96/72 for physical size (<c>ScaleMode.PhysicalSize</c>).
    /// </summary>
    public double DipsPerPoint { get; init; } = 1.0;

    /// <summary>
    /// Gets a value indicating whether <c>TwoPages</c> shows the first page alone on the right (book mode), so that
    /// even pages are on the left.
    /// </summary>
    public bool TwoPagesCoverAlone { get; init; }
}
