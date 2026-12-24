namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// The text of one Search Results row split around the match, so the sidebar can show the match emphasised (bold) between
/// its context: <c>Before</c> + <c>Match</c> + <c>After</c> is the whole one-line snippet.
/// </summary>
/// <param name="Before">The context before the match (may start with an ellipsis).</param>
/// <param name="Match">The matched text (empty when it could not be located in the excerpt).</param>
/// <param name="After">The context after the match (may end with an ellipsis).</param>
public readonly record struct PdfSearchSnippet(string Before, string Match, string After)
{
    /// <summary>Gets the whole snippet.</summary>
    public string Text => Before + Match + After;

    /// <summary>
    /// Builds the snippet of a hit: uses the engine's exact match offsets when the hit carries them, otherwise finds the
    /// query in the excerpt (whitespace runs in the query match any whitespace, case folded unless
    /// <paramref name="matchCase"/>). Control characters (line breaks) are shown as spaces.
    /// </summary>
    /// <param name="hit">The hit.</param>
    /// <param name="query">The query, used when the hit has no match offsets.</param>
    /// <param name="matchCase">Whether the search was case-sensitive.</param>
    /// <returns>The snippet.</returns>
    public static PdfSearchSnippet From(PdfSearchHit hit, string? query, bool matchCase = false)
    {
        ArgumentNullException.ThrowIfNull(hit);
        var excerpt = Flatten(hit.Excerpt ?? string.Empty);
        if (hit.ExcerptMatchStart >= 0 && hit.ExcerptMatchLength > 0 && hit.ExcerptMatchStart + hit.ExcerptMatchLength <= excerpt.Length)
        {
            return Split(excerpt, hit.ExcerptMatchStart, hit.ExcerptMatchLength);
        }

        return TryFind(excerpt, query, matchCase, out var start, out var length)
            ? Split(excerpt, start, length)
            : new PdfSearchSnippet(excerpt, string.Empty, string.Empty);
    }

    /// <summary>
    /// Returns the accessible name of a Search Results row: <c>Page 4: …context match context…</c>, with
    /// <c>(Live Text)</c> appended for hits found in recognised text.
    /// </summary>
    /// <param name="pageCaption">The page label or number shown in the row.</param>
    /// <param name="snippet">The snippet.</param>
    /// <param name="source">Where the hit was found.</param>
    /// <returns>The name.</returns>
    public static string AccessibleName(string pageCaption, PdfSearchSnippet snippet, PdfSearchHitSource source)
        => $"Page {pageCaption}: {snippet.Text}" + (source == PdfSearchHitSource.LiveText ? " (Live Text)" : string.Empty);

    /// <summary>Finds a query in a text, letting each whitespace run of the query match any run of whitespace.</summary>
    /// <param name="text">The text.</param>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether case must match.</param>
    /// <param name="start">The match start.</param>
    /// <param name="length">The match length in <paramref name="text"/>.</param>
    /// <returns>Whether the query was found.</returns>
    public static bool TryFind(string text, string? query, bool matchCase, out int start, out int length)
    {
        ArgumentNullException.ThrowIfNull(text);
        start = -1;
        length = 0;
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return false;
        }

        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (var from = 0; from < text.Length;)
        {
            var first = text.IndexOf(words[0], from, comparison);
            if (first < 0)
            {
                return false;
            }

            var end = first + words[0].Length;
            var matched = true;
            for (var w = 1; w < words.Length && matched; w++)
            {
                var gap = end;
                while (gap < text.Length && char.IsWhiteSpace(text[gap]))
                {
                    gap++;
                }

                matched = gap > end && gap + words[w].Length <= text.Length
                    && string.Compare(text, gap, words[w], 0, words[w].Length, comparison) == 0;
                end = gap + words[w].Length;
            }

            if (matched)
            {
                start = first;
                length = end - first;
                return true;
            }

            from = first + 1;
        }

        return false;
    }

    private static PdfSearchSnippet Split(string excerpt, int start, int length)
        => new(excerpt[..start], excerpt.Substring(start, length), excerpt[(start + length)..]);

    private static string Flatten(string text)
    {
        if (!text.Any(char.IsControl))
        {
            return text;
        }

        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.IsControl(source[i]) ? ' ' : source[i];
            }
        });
    }
}
