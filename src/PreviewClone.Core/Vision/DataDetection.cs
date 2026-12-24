namespace PreviewClone.Core.Vision;

/// <summary>The kind of a detected data item (Live Text data detectors).</summary>
public enum DataDetectionKind
{
    /// <summary>A web address (http/https/ftp, www., or a bare domain with a common TLD).</summary>
    Url,

    /// <summary>An e-mail address.</summary>
    Email,

    /// <summary>A phone number (7–15 digits).</summary>
    PhoneNumber,

    /// <summary>A calendar date (ISO, numeric or with a month name in en/de/fr/es/it/nl/pt/tr).</summary>
    Date,

    /// <summary>An IBAN (ISO 13616 structure with a valid mod-97 check).</summary>
    Iban,
}

/// <summary>A data item found in a text.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Start">The index of the first character in the source text.</param>
/// <param name="Length">The number of characters.</param>
/// <param name="Text">The matched text as it appears in the source.</param>
/// <param name="Value">
/// The normalised value: URL with a scheme (<c>https://</c> added to www./bare domains), e-mail as matched, phone digits with
/// an optional leading <c>+</c> (<c>00</c> becomes <c>+</c>), date as ISO <c>yyyy-MM-dd</c>, IBAN upper-case without spaces.
/// </param>
public sealed record DataDetection(DataDetectionKind Kind, int Start, int Length, string Text, string Value)
{
    /// <summary>Gets the index just past the last character.</summary>
    public int End => Start + Length;

    /// <summary>Gets the date for <see cref="DataDetectionKind.Date"/>, otherwise <see langword="null"/>.</summary>
    public DateOnly? Date { get; init; }
}
