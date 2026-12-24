using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Vision;

/// <summary>Options for <see cref="IVisionService.RecognizeTextAsync"/>.</summary>
/// <param name="LanguageTag">The BCP-47 language to recognise, or <see langword="null"/> for the preferred / user-profile language.</param>
/// <param name="MinConfidence">Words below this confidence in [0, 1] are dropped (0 keeps everything).</param>
public sealed record OcrOptions(string? LanguageTag = null, double MinConfidence = 0)
{
    /// <summary>Gets the default options.</summary>
    public static OcrOptions Default { get; } = new();

    /// <summary>Gets the language tag (blank becomes <see langword="null"/>).</summary>
    public string? LanguageTag { get; init; } = string.IsNullOrWhiteSpace(LanguageTag) ? null : LanguageTag.Trim();

    /// <summary>Gets the minimum confidence (validated to [0, 1]).</summary>
    public double MinConfidence { get; init; } = MinConfidence is >= 0 and <= 1
        ? MinConfidence
        : throw new ArgumentOutOfRangeException(nameof(MinConfidence), MinConfidence, "The minimum confidence must be in [0, 1].");
}

/// <summary>A recognised word. The quad is in the coordinate space of the container (source pixels in an <see cref="OcrResult"/>, document space in a <see cref="TextLayer"/>).</summary>
/// <param name="Text">The word text (never empty).</param>
/// <param name="Quad">The word box.</param>
/// <param name="Confidence">The recognition confidence in [0, 1] (1 for native PDF text or when the engine reports none).</param>
public sealed record OcrWord(string Text, QuadD Quad, double Confidence = 1)
{
    /// <summary>Gets the text (validated non-empty).</summary>
    public string Text { get; init; } = !string.IsNullOrEmpty(Text) ? Text : throw new ArgumentException("A word needs text.", nameof(Text));

    /// <summary>Gets the quad (validated finite).</summary>
    public QuadD Quad { get; init; } = Quad.IsFinite ? Quad : throw new ArgumentException("The word quad must be finite.", nameof(Quad));

    /// <summary>Gets the confidence (validated to [0, 1]).</summary>
    public double Confidence { get; init; } = Confidence is >= 0 and <= 1
        ? Confidence
        : throw new ArgumentOutOfRangeException(nameof(Confidence), Confidence, "The confidence must be in [0, 1].");
}

/// <summary>A recognised line of words in reading order.</summary>
/// <param name="Text">The line text (normally the words joined by single spaces; CJK engines may omit spaces).</param>
/// <param name="Words">The words, at least one.</param>
/// <param name="Quad">The line box.</param>
/// <param name="Angle">The text angle in degrees (0 = horizontal; positive = clockwise in a y-down space).</param>
public sealed record OcrLine(string Text, IReadOnlyList<OcrWord> Words, QuadD Quad, double Angle = 0)
{
    /// <summary>Gets the text (validated non-null).</summary>
    public string Text { get; init; } = Text ?? throw new ArgumentNullException(nameof(Text));

    /// <summary>Gets the words (validated non-empty, no null entries).</summary>
    public IReadOnlyList<OcrWord> Words { get; init; } = Words is { Count: > 0 } && Words.All(w => w is not null)
        ? Words
        : throw new ArgumentException("A line needs at least one word.", nameof(Words));

    /// <summary>Gets the angle (validated finite).</summary>
    public double Angle { get; init; } = double.IsFinite(Angle) ? Angle : throw new ArgumentOutOfRangeException(nameof(Angle), Angle, "The angle must be finite.");

    /// <summary>Creates a line whose quad encloses its words and whose text joins them with spaces.</summary>
    /// <param name="words">The words in reading order.</param>
    /// <param name="angle">The text angle in degrees.</param>
    /// <returns>The line.</returns>
    public static OcrLine FromWords(IReadOnlyList<OcrWord> words, double angle = 0)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (words.Count == 0)
        {
            throw new ArgumentException("A line needs at least one word.", nameof(words));
        }

        var first = words[0].Quad;
        var last = words[^1].Quad;
        return new OcrLine(string.Join(' ', words.Select(w => w.Text)), words, new QuadD(first.TopLeft, last.TopRight, last.BottomRight, first.BottomLeft), angle);
    }
}

/// <summary>The result of <see cref="IVisionService.RecognizeTextAsync"/>; quads in source-pixel coordinates.</summary>
/// <param name="Lines">The lines (in the engine's order; see <c>OcrGeometry.SortReadingOrder</c>).</param>
/// <param name="LanguageTag">The BCP-47 language recognised, or <see langword="null"/>.</param>
/// <param name="Tier">The tier that produced the result.</param>
public sealed record OcrResult(IReadOnlyList<OcrLine> Lines, string? LanguageTag, VisionTier Tier)
{
    /// <summary>Gets the lines (validated non-null, no null entries).</summary>
    public IReadOnlyList<OcrLine> Lines { get; init; } = Lines is not null && Lines.All(l => l is not null)
        ? Lines
        : throw new ArgumentException("The lines must not be null.", nameof(Lines));

    /// <summary>Gets a value indicating whether nothing was recognised.</summary>
    public bool IsEmpty => Lines.Count == 0;

    /// <summary>Gets the full text: line texts joined by <c>\n</c>.</summary>
    public string Text => string.Join('\n', Lines.Select(l => l.Text));

    /// <summary>Gets the number of words.</summary>
    public int WordCount => Lines.Sum(l => l.Words.Count);

    /// <summary>Returns an empty result.</summary>
    /// <param name="tier">The tier.</param>
    /// <param name="languageTag">The language, if known.</param>
    /// <returns>The result.</returns>
    public static OcrResult Empty(VisionTier tier, string? languageTag = null) => new([], languageTag, tier);

    /// <summary>Returns a copy without words below <paramref name="minConfidence"/> (lines left without words are dropped).</summary>
    /// <param name="minConfidence">The threshold in [0, 1].</param>
    /// <returns>The filtered result.</returns>
    public OcrResult FilterByConfidence(double minConfidence)
    {
        if (minConfidence <= 0)
        {
            return this;
        }

        var lines = new List<OcrLine>(Lines.Count);
        foreach (var line in Lines)
        {
            var words = line.Words.Where(w => w.Confidence >= minConfidence).ToArray();
            if (words.Length == line.Words.Count)
            {
                lines.Add(line);
            }
            else if (words.Length > 0)
            {
                lines.Add(OcrLine.FromWords(words, line.Angle));
            }
        }

        return this with { Lines = lines };
    }
}
