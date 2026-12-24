using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;
using PreviewClone.Metadata.Reading;
using PreviewClone.Metadata.Writing;

namespace PreviewClone.Metadata;

/// <summary>
/// Reads image and PDF metadata with MetadataExtractor (plus a raw PDF scan) and writes location, keyword and
/// description changes without touching pixel data: WIC in-place / lossless re-encode for JPEG and TIFF, Magick.NET
/// for PNG (lossless by definition, verified pixel-for-pixel). Every write goes to a temporary file that is verified
/// by re-reading it before it atomically replaces the original.
/// </summary>
public sealed class MetadataService : IMetadataService
{
    private readonly ILogger<MetadataService> _logger;
    private readonly WicMetadataWriter _wicWriter;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="MetadataService"/> class.</summary>
    /// <param name="logger">Optional logger.</param>
    public MetadataService(ILogger<MetadataService>? logger = null)
    {
        _logger = logger ?? NullLogger<MetadataService>.Instance;
        _wicWriter = new WicMetadataWriter(_logger);
    }

    /// <inheritdoc/>
    /// <remarks>Never throws for malformed content: unknown or damaged files yield the general file facts only.</remarks>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public Task<DocumentMetadata> ReadAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadSnapshot(path).Metadata, ct);
    }

    /// <inheritdoc/>
    /// <remarks>Removes the EXIF GPS IFD (all GPS tags, every frame) and every XMP <c>exif:GPS*</c> property.</remarks>
    /// <exception cref="NotSupportedException">The format cannot be rewritten without degrading pixels.</exception>
    public Task RemoveLocationAsync(string path, CancellationToken ct)
        => ApplyAsync(path, new RemoveLocationEdit(), ct);

    /// <inheritdoc/>
    /// <remarks>Writes XMP <c>dc:subject</c> and IPTC Keywords (JPEG/TIFF); clears the legacy EXIF XPKeywords tag.</remarks>
    /// <exception cref="NotSupportedException">The format cannot be rewritten without degrading pixels.</exception>
    public Task WriteKeywordsAsync(string path, IReadOnlyList<string> keywords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        var normalized = NormalizeKeywords(keywords);
        return ApplyAsync(path, new SetKeywordsEdit(normalized), ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Writes XMP <c>Iptc4xmpCore:AltTextAccessibility</c> (x-default); XMP <c>dc:description</c> and EXIF ImageDescription
    /// follow only while they are empty or still hold the previous alt text. Null or blank removes the alt text (and the
    /// descriptions that mirrored it). JPEG and TIFF are written through WIC, PNG through Magick.NET.
    /// </remarks>
    /// <exception cref="NotSupportedException">The format cannot be rewritten without degrading pixels.</exception>
    public Task WriteAltTextAsync(string path, string? altText, CancellationToken ct)
    {
        var value = string.IsNullOrWhiteSpace(altText) ? null : altText.Trim();
        return ApplyAsync(path, current => CreateAltTextEdit(current, value), ct);
    }

    /// <summary>
    /// Builds the alt-text edit for a file: <c>Iptc4xmpCore:AltTextAccessibility</c> always changes, the XMP and EXIF
    /// descriptions follow only while they are empty or still equal the previous alt text (M3 §5).
    /// </summary>
    /// <param name="path">The file (read for its current values).</param>
    /// <param name="altText">The new alt text, or <see langword="null"/> to remove it.</param>
    /// <returns>The edit.</returns>
    internal static SetAltTextEdit CreateAltTextEdit(string path, string? altText)
    {
        MetadataSnapshot current;
        try
        {
            current = ImageMetadataParser.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SetAltTextEdit(altText, UpdateDescription: false, UpdateExifDescription: false);
        }

        return new SetAltTextEdit(
            altText,
            XmpAltText.ShouldMirrorDescription(current.XmpAltText, current.XmpDescription),
            XmpAltText.ShouldMirrorDescription(current.XmpAltText, current.ExifDescription));
    }

    /// <summary>Returns whether metadata of <paramref name="path"/> can be written losslessly by this service.</summary>
    /// <param name="path">The file.</param>
    /// <returns><see langword="true"/> for JPEG, TIFF and PNG files that are not read-only.</returns>
    public static bool CanWrite(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            if (new FileInfo(path).IsReadOnly)
            {
                return false;
            }
        }
        catch (IOException)
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".tif" or ".tiff" or ".png";
    }

    /// <summary>Normalizes a keyword list: trims, drops blanks and case-insensitive duplicates, keeps order.</summary>
    /// <param name="keywords">The keywords.</param>
    /// <returns>The normalized keywords.</returns>
    public static IReadOnlyList<string> NormalizeKeywords(IEnumerable<string> keywords)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        return keywords
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static MetadataSnapshot ReadSnapshot(string path)
        => PdfMetadataScanner.IsPdf(path) ? PdfMetadataScanner.Read(path) : ImageMetadataParser.Read(path);

    private Task ApplyAsync(string path, MetadataEdit edit, CancellationToken ct) => ApplyAsync(path, _ => edit, ct);

    /// <summary>Runs one write under the write lock; <paramref name="createEdit"/> sees the file as it is inside the lock.</summary>
    private async Task ApplyAsync(string path, Func<string, MetadataEdit> createEdit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The file does not exist.", path);
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Apply(path, createEdit(path), ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void Apply(string path, MetadataEdit edit, CancellationToken ct)
    {
        if (PdfMetadataScanner.IsPdf(path))
        {
            throw new NotSupportedException($"Cannot {edit.Description} in PDF documents here; PDF metadata is saved by the PDF engine together with the document.");
        }

        if (new FileInfo(path).IsReadOnly)
        {
            throw new UnauthorizedAccessException($"Cannot {edit.Description}: the file is read-only.");
        }

        string? Verify(string candidate) => VerifyEdit(candidate, edit);

        var container = WicMetadataWriter.TryGetContainerFormat(path);
        if (container is { } format && WicMetadataWriter.GetLayout(format) is not null)
        {
            _logger.LogDebug("Writing metadata of {Path} through WIC ({Edit}).", path, edit.Description);
            _wicWriter.Apply(path, edit, Verify, ct);
            return;
        }

        var magickFormat = MagickMetadataWriter.DetectFormat(path);
        if (MagickMetadataWriter.Supports(magickFormat))
        {
            _logger.LogDebug("Writing metadata of {Path} through Magick.NET ({Edit}).", path, edit.Description);
            MagickMetadataWriter.Apply(path, edit, Verify, ct);
            return;
        }

        throw new NotSupportedException(
            $"Cannot {edit.Description} in this file: metadata can only be written losslessly into JPEG, TIFF and PNG images (HEIC and other formats would have to be re-encoded). Export a copy in one of those formats first.");
    }

    /// <summary>Re-reads a candidate file and checks that the edit took effect. Returns an error, or null.</summary>
    internal static string? VerifyEdit(string candidate, MetadataEdit edit)
    {
        MetadataSnapshot snapshot;
        try
        {
            snapshot = ImageMetadataParser.Read(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the rewritten file could not be read back (" + ex.Message + ")";
        }

        switch (edit)
        {
            case RemoveLocationEdit:
                if (snapshot.HasExifGps)
                {
                    return "EXIF GPS tags are still present";
                }

                return snapshot.HasXmpGps ? "XMP GPS properties are still present" : null;

            case SetKeywordsEdit keywords:
                if (!snapshot.XmpKeywords.SequenceEqual(keywords.Keywords, StringComparer.Ordinal))
                {
                    return "the XMP keywords do not match";
                }

                if (snapshot.IptcKeywords.Count > 0 && !snapshot.IptcKeywords.SequenceEqual(keywords.Keywords, StringComparer.Ordinal))
                {
                    return "the IPTC keywords do not match";
                }

                return snapshot.WindowsKeywords.Count > 0 ? "stale Windows XPKeywords remain" : null;

            case SetAltTextEdit alt:
                if (!string.Equals(snapshot.XmpAltText, alt.AltText, StringComparison.Ordinal))
                {
                    return "the XMP alt text does not match";
                }

                if (alt.UpdateDescription && !string.Equals(snapshot.XmpDescription, alt.AltText, StringComparison.Ordinal))
                {
                    return "the XMP description does not match";
                }

                return alt.UpdateExifDescription && snapshot.ExifDescription is not null && !string.Equals(snapshot.ExifDescription, alt.AltText, StringComparison.Ordinal)
                    ? "the EXIF image description does not match"
                    : null;

            default:
                return "unknown edit";
        }
    }
}
