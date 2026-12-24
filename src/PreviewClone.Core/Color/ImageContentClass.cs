namespace PreviewClone.Core.Color;

/// <summary>The content class of a raster image, as decided by <see cref="ImageContentClassifier"/>.</summary>
public enum ImageContentClass
{
    /// <summary>Not enough visible pixels to decide (treated like line art: it follows the page mapping).</summary>
    Unknown,

    /// <summary>A continuous-tone photograph or rich artwork: kept in its original colours under Dark Appearance.</summary>
    ContinuousTone,

    /// <summary>A low-colour, limited-tone image (gray scan, line art with anti-aliasing): inverted with the page.</summary>
    Monochrome,

    /// <summary>A two-tone image (black-and-white scan, text bitmap): inverted with the page.</summary>
    Bilevel,

    /// <summary>
    /// Not an image: a filled vector-path region whose fill colour is chromatic (M2 Dark Appearance bucket 3, decided by
    /// <see cref="ChromaticFillClassifier"/>). The PDF engine reports it with its exact outline
    /// (<see cref="Abstractions.Pdf.PdfImageRegion.Outline"/>); under Dark Appearance the region — and everything painted
    /// inside it, such as labels and nested boxes — keeps its original colours while
    /// <see cref="DarkAppearanceParameters.PreserveChromaticFills"/> is set. <see cref="ImageContentClassifier"/> never
    /// returns this value.
    /// </summary>
    ChromaticFill,
}
