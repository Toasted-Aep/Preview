using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Permanent redaction on the PDFium engine (M2-DESIGN §4). Per page, everything under a redaction is removed:
/// <list type="bullet">
/// <item>annotations whose rectangle intersects (with their pop-ups) are emptied (appearance streams, values, contents),
/// stamped for deletion and removed; the sanitized save then deletes them even where AcroForm fields, the structure tree,
/// <c>/IRT</c> or <c>/Popup</c> still reference them, together with fields left without kids;</item>
/// <item>form XObjects that intersect are expanded: their children move to the page with the form matrix applied;</item>
/// <item>inline images are re-created as image XObjects first (PDFium's content generator would drop them);</item>
/// <item>glyphs whose boxes intersect are removed; partially covered text objects are rebuilt with the same font, size,
/// colours, render mode and matrix from their exact character codes (<c>FPDFText_SetCharcodes</c>), anchored at the
/// original glyph origins;</item>
/// <item>paths fully inside are removed, partially covered ones are cut geometrically (fills keep their fill rule, stroke
/// centre lines are cut back by the stroke's reach);</item>
/// <item>covered image pixels are zeroed through the inverse image matrix (<c>FPDFImageObj_GetBitmap</c> /
/// <c>FPDFImageObj_SetBitmap</c>); stencil masks become fill-coloured images with a soft mask so they keep painting only
/// where they did; images fully inside are removed;</item>
/// <item>anything that cannot be handled safely (shadings, undecodable images, pattern-filled paths) is reported as a
/// warning and leaves <see cref="RedactionReport.Verified"/> false;</item>
/// <item>an opaque black box is painted over every redaction, and the page content is regenerated
/// (<c>FPDFPage_GenerateContent</c>) and re-parsed until every surviving glyph is back at its original position.</item>
/// </list>
/// <see cref="RedactToFileAsync"/> does all of this on a private copy and writes the sanitized result (thumbnails dropped,
/// text strings, XMP packets, form data and named destinations that repeat the removed text scrubbed), then searches the
/// written bytes for the removed text and reports the places that still hold it or cannot be searched; the open document
/// is never modified. An encrypted document is decrypted in memory only: the plain copy is redacted, scrubbed and checked
/// like any other, and the file is written with the original key, <c>/Encrypt</c> dictionary and <c>/ID</c>, so both
/// passwords and all permissions stay as they were. <see cref="ApplyAsync"/> scrubs the open document itself; its caller must save with
/// <see cref="PdfSaveOptions.Sanitize"/> and reload the document from disk (redaction cannot be undone).
/// </summary>
public sealed class PdfiumRedactionService : IPdfRedactionService
{
    /// <summary>The shortest removed run (non-white-space characters) checked against the written file.</summary>
    private const int MinResidueLength = 4;

    /// <summary>How many pages are read at a time: in between, the PDFium thread serves the other documents.</summary>
    private const int PagesPerTurn = 16;

    private readonly ILogger _logger;

    /// <param name="logger">An optional logger.</param>
    public PdfiumRedactionService(ILogger<PdfiumRedactionService>? logger = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The handle is not a PDFium handle, <see cref="RedactionOptions.PageOrder"/> is
    /// missing, or a redaction refers to an unknown page.</exception>
    /// <remarks>A cancelled pass may leave the open document partially redacted; reload it from disk in that case.</remarks>
    public async Task<RedactionReport> ApplyAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, CancellationToken ct = default)
    {
        var (document, byPage) = Resolve(handle, redactions, options);
        if (byPage.Count == 0)
        {
            return RedactionReport.Empty;
        }

        var report = await document.MutateAsync(d => d.Redact(byPage, options, ct), ct).ConfigureAwait(false);
        Log(byPage.Count, report);
        return report;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The handle is not a PDFium handle, <see cref="RedactionOptions.PageOrder"/> is
    /// missing, or a redaction refers to an unknown page.</exception>
    /// <exception cref="NotSupportedException">
    /// The document is encrypted, its key cannot be derived, and it stores objects in object streams; or reading it takes far
    /// more work than its size allows (a file made to exhaust its reader). Nothing was written.
    /// </exception>
    public async Task<RedactionReport> RedactToFileAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, string outputPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var (document, byPage) = Resolve(handle, redactions, options);

        // A private copy of the current (unsaved) state: a failed or cancelled save leaves the open document as it was.
        var copy = await PrivatePdfCopy.TakeAsync(document, ct).ConfigureAwait(false);
        if (copy.UnlockFailure is { } reason)
        {
            _logger.LogWarning("The encrypted document cannot be decrypted for redaction ({Reason}); its strings are not scrubbed.", reason);
        }

        var (report, unsanitized, redactedText) = await document.InvokeAsync(
            _ =>
            {
                var native = copy.Load();
                try
                {
                    var pageReport = byPage.Count == 0 ? RedactionReport.Empty : native.Redact(byPage, options, ct);
                    return (pageReport, native.SaveToArray(PdfiumConstants.SaveNoIncremental), native.RedactedText.ToArray());
                }
                finally
                {
                    native.ReleaseOnWorker();
                }
            },
            ct).ConfigureAwait(false);

        var statistics = default(PdfSanitizeStatistics);
        var sanitizeOptions = copy.CreateSanitizeOptions(redactedText, ct) with { IsRedaction = byPage.Count > 0 };
        var sanitized = await Task.Run(() => PdfSanitizer.Rewrite(unsanitized, sanitizeOptions, out statistics), ct).ConfigureAwait(false);
        if (byPage.Count > 0)
        {
            var (plain, failure) = await Task.Run(() => ReadBack(sanitized, statistics!, document.Password, ct), ct).ConfigureAwait(false);
            var pages = plain is null || redactedText.Length == 0 ? [] : await ReadPagesAsync(document, plain, ct).ConfigureAwait(false);
            report = plain is null
                ? AddNotes(Unverified(report, failure!), statistics!)
                : await Task.Run(() => AddNotes(Search(report, plain, redactedText, pages, ct), statistics!), ct).ConfigureAwait(false);
        }

        await AtomicFile.WriteAsync(
            outputPath,
            async temp =>
            {
                await using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                await stream.WriteAsync(sanitized, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }).ConfigureAwait(false);

        _logger.LogInformation(
            "Redacted copy written: {Objects} object(s) kept, {Redacted} redacted annotation(s) and {Fields} emptied field(s) deleted, {Strings} string(s) scrubbed, {Metadata} XMP packet(s) and {Thumbs} thumbnail(s) removed.",
            statistics!.ObjectsWritten,
            statistics.RedactedObjectsDeleted,
            statistics.FieldsPruned,
            statistics.StringsScrubbed,
            statistics.MetadataStreamsRemoved,
            statistics.ThumbnailsRemoved);
        Log(byPage.Count, report);
        return report;
    }

    /// <summary>
    /// Checks the written bytes: removed text that still occurs anywhere in the file (an unredacted occurrence elsewhere, or
    /// a place the scrubber does not reach) is reported without quoting it, and so is everything that could not be searched. An
    /// encrypted file is opened again from its bytes with the document's password and decrypted in memory, so every string and
    /// stream is searched in clear text; when that is not possible the file cannot be verified.
    /// </summary>
    internal static RedactionReport CheckWritten(RedactionReport report, byte[] written, PdfSanitizeStatistics statistics, IReadOnlyList<string> redactedText, string? password, CancellationToken ct)
        => ReadBack(written, statistics, password, ct) is (var plain, var failure) && plain is not null
            ? Search(report, plain, redactedText, [], ct)
            : Unverified(report, failure!);

    /// <summary>Reads the written file back and decrypts it in memory.</summary>
    private static (byte[]? Plain, string? Failure) ReadBack(byte[] written, PdfSanitizeStatistics statistics, string? password, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (statistics.TextScanSkipped)
        {
            return (null, "The PDF is encrypted, so the saved file could not be searched for the removed text (outline titles, document properties and XMP metadata were not scrubbed).");
        }

        if (!statistics.IsProtected)
        {
            return (written, null);
        }

        try
        {
            var reader = PdfFileReader.Open(written, password, PdfWorkBudget.ForObjects(written.Length, ct));
            return reader.Protection is null || reader.UsedRecovery
                ? (null, "The saved PDF is encrypted and could not be opened again to search it for the removed text.")
                : (PdfPlainCopy.Create(reader, requireAllObjects: true), null);
        }
        catch (InvalidDataException)
        {
            return (null, "The saved PDF is encrypted and could not be read again to search it for the removed text.");
        }
    }

    /// <summary>
    /// Reads what the pages of the written file show. Only PDFium knows which characters the codes of a font stand for, so a
    /// copy of the removed text on another page cannot be found in the bytes alone.
    /// </summary>
    private static async Task<IReadOnlyList<string?>> ReadPagesAsync(PdfiumDocumentHandle worker, byte[] plain, CancellationToken ct)
    {
        var copy = await worker.InvokeAsync(
            _ =>
            {
                using var buffer = NativeMemoryBuffer.FromBytes(plain);
                return NativeDocument.Load(buffer, null, null, withoutForms: true);
            },
            ct).ConfigureAwait(false);
        try
        {
            var texts = new List<string?>();
            var count = await worker.InvokeAsync(_ => copy.PageCount, ct).ConfigureAwait(false);
            while (texts.Count < count)
            {
                var first = texts.Count;
                texts.AddRange(await worker.InvokeAsync(_ => Enumerable.Range(first, Math.Min(PagesPerTurn, count - first)).Select(i => ReadPage(copy, i)).ToArray(), ct).ConfigureAwait(false));
            }

            return texts;
        }
        finally
        {
            await worker.InvokeAsync(
                _ =>
                {
                    copy.ReleaseOnWorker();
                    return true;
                },
                CancellationToken.None).ConfigureAwait(false);
        }

        static string? ReadPage(NativeDocument document, int index)
        {
            try
            {
                return document.ReadShownText(index);
            }
            catch (InvalidOperationException)
            {
                return null; // A damaged page.
            }
        }
    }

    private static RedactionReport Search(RedactionReport report, byte[] plain, IReadOnlyList<string> redactedText, IReadOnlyList<string?> pages, CancellationToken ct)
    {
        ResidueReport residue;
        try
        {
            residue = ResidueSearch.Run(
                PdfFileReader.Open(plain, null, PdfWorkBudget.ForObjects(plain.Length, ct)),
                RedactedTextMatcher.CreateForRuns(redactedText, MinResidueLength),
                pages,
                PdfWorkBudget.ForSearch(plain.Length, ct));
        }
        catch (NotSupportedException)
        {
            return Unverified(report, "The saved PDF holds far more data than its size suggests, so it could not be searched for the removed text.");
        }

        if (residue.Pieces > 0)
        {
            var places = residue.HiddenPlaces.ToList();
            if (residue.Pages.Count > 0)
            {
                places.Insert(0, (residue.Pages.Count == 1 ? "page " : "pages ") + ResidueSearch.Describe(residue.Pages.Select(p => p.ToString(CultureInfo.InvariantCulture)).ToList()));
            }

            // The user can see a copy on a page and may have left it on purpose. One in a hidden place is a leak.
            report = report with
            {
                Warnings =
                [
                    .. report.Warnings,
                    $"{residue.Pieces} piece(s) of the removed text still occur elsewhere in the saved file: {ResidueSearch.Describe(places)}. Check these places before sharing the document.",
                ],
                Verified = report.Verified && residue.HiddenPlaces.Count == 0,
            };
        }

        return residue.Unsearched.Count == 0
            ? report
            : Unverified(report, $"Some parts of the saved file could not be searched for the removed content: {ResidueSearch.Describe(residue.Unsearched)}. Check them before sharing the document.");
    }

    private static RedactionReport Unverified(RedactionReport report, string warning) => report with { Warnings = [.. report.Warnings, warning], Verified = false };

    private static RedactionReport AddNotes(RedactionReport report, PdfSanitizeStatistics statistics)
        => statistics.Notes.Count == 0 ? report : report with { Warnings = [.. report.Warnings, .. statistics.Notes] };

    private static (PdfiumDocumentHandle Document, Dictionary<int, IReadOnlyList<RectD>> ByPage) Resolve(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(redactions);
        ArgumentNullException.ThrowIfNull(options);
        var document = handle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The handle was not created by the PDFium engine.", nameof(handle));
        if (redactions.Count == 0)
        {
            return (document, []);
        }

        if (options.PageOrder is null)
        {
            throw new ArgumentException("RedactionOptions.PageOrder is required to resolve the pages of the redactions.", nameof(options));
        }

        var pages = new SortedDictionary<int, List<RectD>>();
        foreach (var redaction in redactions)
        {
            ArgumentNullException.ThrowIfNull(redaction, nameof(redactions));
            var index = options.ResolvePageIndex(redaction);
            if (index < 0 || index >= document.PageCount)
            {
                throw new ArgumentException($"Redaction {redaction.Id} refers to a page that is not in the document.", nameof(redactions));
            }

            var bounds = redaction.BoundsInPagePoints.Normalize();
            if (bounds.IsEmpty || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
            {
                continue;
            }

            if (!pages.TryGetValue(index, out var list))
            {
                list = [];
                pages[index] = list;
            }

            list.Add(bounds);
        }

        return (document, pages.ToDictionary(p => p.Key, p => (IReadOnlyList<RectD>)p.Value));
    }

    private void Log(int pages, RedactionReport report)
    {
        _logger.LogInformation(
            "Redacted {Pages} page(s): {Glyphs} glyph(s) removed, {Rebuilt} text object(s) rebuilt, {PathsRemoved} path(s) removed, {PathsClipped} clipped, {Images} image(s) modified, verified: {Verified}, warnings: {Warnings}.",
            pages, report.GlyphsRemoved, report.TextObjectsRebuilt, report.PathsRemoved, report.PathsClipped, report.ImagesModified, report.Verified, report.Warnings.Count);
        foreach (var warning in report.Warnings)
        {
            _logger.LogWarning("Redaction: {Warning}", warning);
        }
    }
}
