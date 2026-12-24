namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>The rule that decides which points a filled PDF path covers (ISO 32000-1 §8.5.3.3).</summary>
public enum PdfFillRule
{
    /// <summary>The non-zero winding number rule (<c>f</c>, <c>B</c> operators): inside where the winding number is not 0.</summary>
    NonZero,

    /// <summary>The even-odd rule (<c>f*</c>, <c>B*</c> operators): inside where a ray crosses the outline an odd number of times.</summary>
    EvenOdd,
}
