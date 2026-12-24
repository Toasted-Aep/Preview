using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Export.IO;

namespace PreviewClone.Export.Internal;

/// <summary>
/// A private, permanently redacted copy of an open PDF (M2-DESIGN §4 "Export scrubs too"). The scrubber writes the live
/// document's current state with its staged redactions applied (<see cref="IPdfRedactionService.RedactToFileAsync"/>) to a
/// temporary file, which is opened through the PDF engine so pages can be rendered or extracted from it. The live
/// document is never scrubbed. Disposing closes the copy and deletes the temporary file.
/// </summary>
internal sealed class RedactedPdfCopy : IAsyncDisposable
{
    private readonly string _path;
    private PreviewDocument? _document;

    private RedactedPdfCopy(string path, PreviewDocument document, IPdfDocumentHandle handle, RedactionReport report)
    {
        _path = path;
        _document = document;
        Handle = handle;
        Report = report;
    }

    /// <summary>Gets the engine handle of the redacted copy (same page order as the live document).</summary>
    public IPdfDocumentHandle Handle { get; }

    /// <summary>Gets the scrubber's report for the copy.</summary>
    public RedactionReport Report { get; }

    /// <summary>Gets the temporary file holding the copy (deleted on dispose).</summary>
    public string FilePath => _path;

    /// <summary>Redacts a private copy of <paramref name="live"/> into a temporary file and opens it.</summary>
    /// <param name="redactor">The permanent redaction engine.</param>
    /// <param name="engine">The PDF engine that opens the copy.</param>
    /// <param name="live">The open (live) document; it is read, never modified.</param>
    /// <param name="redactions">The staged redactions.</param>
    /// <param name="options">The redaction options (with the live document's page order).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The opened copy; dispose it to close it and delete the file.</returns>
    /// <exception cref="InvalidDataException">The copy does not have the live document's page count.</exception>
    public static async Task<RedactedPdfCopy> CreateAsync(
        IPdfRedactionService redactor,
        IPdfEngine engine,
        IPdfDocumentHandle live,
        IReadOnlyList<RedactionRect> redactions,
        RedactionOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(live);
        var path = ExportFiles.CreatePrivateTempPath("RedactedExports", ".pdf");
        PreviewDocument? document = null;
        try
        {
            var report = await redactor.RedactToFileAsync(live, redactions, options, path, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // The copy keeps the live document's encryption, so it opens with the password that opened the live document.
            document = await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(live.OpenPassword, PersistenceMode.ReadOnly), ct).ConfigureAwait(false);
            var handle = engine.GetHandle(document);
            if (handle.PageCount != live.PageCount)
            {
                throw new InvalidDataException($"The redacted copy has {handle.PageCount} page(s) instead of {live.PageCount}; nothing was exported.");
            }

            return new RedactedPdfCopy(path, document, handle, report);
        }
        catch
        {
            if (document is not null)
            {
                await document.DisposeAsync().ConfigureAwait(false);
            }

            ExportFiles.TryDelete(path);
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        var document = Interlocked.Exchange(ref _document, null);
        try
        {
            if (document is not null)
            {
                await document.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            ExportFiles.TryDelete(_path);
        }
    }
}
