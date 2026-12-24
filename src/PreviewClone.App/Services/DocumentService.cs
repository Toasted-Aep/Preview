using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.App.Services;

/// <summary>Callback that asks the user for a document password; <see langword="null"/> cancels.</summary>
/// <param name="fileName">The file name shown in the prompt.</param>
/// <param name="wasIncorrect">Whether a previous attempt was wrong.</param>
/// <returns>The password, or <see langword="null"/>.</returns>
internal delegate Task<string?> PasswordPrompt(string fileName, bool wasIncorrect);

/// <summary>
/// Opens and saves documents. Every open goes through <see cref="IDocumentEngineRegistry"/>; saving goes through
/// <see cref="Core.Abstractions.Persistence.IDocumentPersistenceService"/> when registered, with a port-based fallback
/// (PDF structure editor / image codec registry) so Save works before the persistence layer is wired.
/// </summary>
internal sealed class DocumentService
{
    private readonly EngineServices _engines;
    private readonly IPreferencesStore _preferences;
    private readonly ShellStateStore _shellState;
    private readonly ILogger<DocumentService> _logger;

    public DocumentService(EngineServices engines, IPreferencesStore preferences, ShellStateStore shellState, ILogger<DocumentService> logger)
    {
        _engines = engines;
        _preferences = preferences;
        _shellState = shellState;
        _logger = logger;
    }

    /// <summary>Gets every extension an installed engine claims (".pdf", ".png", …).</summary>
    public IReadOnlyList<string> SupportedExtensions => _engines.Engines
        .SelectMany(e => e.SupportedExtensions)
        .Select(DocumentEngineRegistry.NormalizeExtension)
        .Where(e => e.Length > 1)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>Gets a value indicating whether any document engine is installed.</summary>
    public bool HasEngines => _engines.Engines.Count > 0;

    /// <summary>Returns whether a file looks openable by extension (sniffing happens on open).</summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> when an engine claims the extension.</returns>
    public bool IsSupportedFile(string path)
    {
        var ext = DocumentEngineRegistry.NormalizeExtension(Path.GetExtension(path));
        return SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Opens a file, prompting for a password when the engine requires one.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="passwordPrompt">The password prompt.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The document, or <see langword="null"/> when the user cancelled the password prompt.</returns>
    /// <exception cref="NotSupportedException">No engine can open the file.</exception>
    public async Task<PreviewDocument?> OpenFileAsync(string path, PasswordPrompt passwordPrompt, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(passwordPrompt);
        var full = Path.GetFullPath(path);
        var engine = await ResolveEngineAsync(full, ct).ConfigureAwait(true)
            ?? throw new NotSupportedException(HasEngines
                ? $"“{Path.GetFileName(full)}” is not a format Preview Clone can open."
                : "No document engines are installed in this build, so files cannot be opened yet.");

        string? password = null;
        while (true)
        {
            try
            {
                var openStarted = PdfOpenTrace.Begin();
                var document = await engine.OpenAsync(new FileDocumentSource(full), new DocumentOpenOptions(password), ct).ConfigureAwait(true);
                Prepare(document);
                _logger.LogInformation("Opened {Path} with {Engine} ({Kind}).", full, engine.GetType().Name, document.Kind);
                PdfOpenTrace.Opened(document, openStarted, _logger);
                return document;
            }
            catch (PasswordRequiredException ex)
            {
                ct.ThrowIfCancellationRequested(); // the user went on: nobody waits for this file any more
                password = await passwordPrompt(Path.GetFileName(full), password is not null || ex.WasPasswordIncorrect).ConfigureAwait(true);
                if (password is null)
                {
                    return null;
                }
            }
        }
    }

    /// <summary>Opens an in-memory bitmap (New from Clipboard) through the image engine.</summary>
    /// <param name="bitmap">The bitmap.</param>
    /// <param name="nameHint">The display name.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The document.</returns>
    /// <exception cref="NotSupportedException">No image engine is installed.</exception>
    public async Task<PreviewDocument> OpenBitmapAsync(ImageFrameBuffer bitmap, string nameHint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var engine = _engines.GetEngine(DocumentKind.Image)
            ?? throw new NotSupportedException("The image engine is not installed in this build, so New from Clipboard is unavailable.");
        var document = await engine.OpenAsync(new BitmapDocumentSource(bitmap, nameHint), DocumentOpenOptions.Default, ct).ConfigureAwait(true);
        Prepare(document);
        return document;
    }

    /// <summary>Saves a document in place.</summary>
    /// <param name="document">The document (must have a file path).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The save result reported by the persistence service (redactions applied, reload done), or null for the port-based fallback.</returns>
    public async Task<PreviewClone.Core.Abstractions.Persistence.DocumentSaveResult?> SaveAsync(PreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.FilePath is null)
        {
            throw new InvalidOperationException("The document has no file yet; use Save As.");
        }

        if (_engines.PersistenceService is { } persistence)
        {
            // An explicit save: staged redactions were confirmed by the caller, so the Auto-Save redaction guard lets it through.
            using var approval = Versions.AutoSaveRedactionGuard.ApproveExplicitSave(document);
            return await persistence.SaveDocumentAsync(document, ct).ConfigureAwait(true);
        }

        await FallbackSaveAsync(document, document.FilePath, ct).ConfigureAwait(true);
        return null;
    }

    /// <summary>Saves a document to a new path (the document then refers to that path).</summary>
    /// <param name="document">The document.</param>
    /// <param name="path">The target path.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The save result reported by the persistence service, or null for the port-based fallback.</returns>
    public async Task<PreviewClone.Core.Abstractions.Persistence.DocumentSaveResult?> SaveAsAsync(PreviewDocument document, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (_engines.PersistenceService is { } persistence)
        {
            using var approval = Versions.AutoSaveRedactionGuard.ApproveExplicitSave(document);
            return await persistence.SaveDocumentAsAsync(document, path, ct).ConfigureAwait(true);
        }

        await FallbackSaveAsync(document, path, ct).ConfigureAwait(true);
        document.FilePath = path;
        return null;
    }

    /// <summary>Remembers the current page of a PDF (when the preference asks for it).</summary>
    /// <param name="document">The document.</param>
    public void RememberPage(PreviewDocument document)
    {
        if (document.Kind == DocumentKind.Pdf && document.FilePath is { } path && _preferences.Current.PdfRememberLastPage)
        {
            _shellState.RememberPage(path, document.ViewState.ActiveIndex);
        }
    }

    private async Task<IDocumentEngine?> ResolveEngineAsync(string path, CancellationToken ct)
    {
        var registry = _engines.EngineRegistry;
        if (registry is DocumentEngineRegistry concrete)
        {
            return await concrete.ResolveFileAsync(path, ct).ConfigureAwait(true);
        }

        var header = new byte[DocumentEngineRegistry.HeaderLength];
        int read;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(true);
        }

        return registry.Resolve(path, header.AsSpan(0, read));
    }

    private void Prepare(PreviewDocument document)
    {
        var prefs = _preferences.Current;
        if (document.ViewState is PdfViewState pdfView)
        {
            pdfView.LayoutMode = prefs.PdfDefaultLayout;
            pdfView.UseLogicalPageNumbers = prefs.PdfUseLogicalPageNumbers;
            if (prefs.PdfRememberLastPage && _shellState.GetRememberedPage(document.FilePath) is { } page
                && document.Payload is PdfDocState pdf && page < pdf.PageCount)
            {
                pdfView.ActiveIndex = page;
            }
        }
    }

    private async Task FallbackSaveAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        if (ProtectedFilePolicy.ProtectsFile(document) && string.Equals(Path.GetFullPath(document.FilePath!), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(ProtectedFilePolicy.OverwriteRefusal(document));
        }

        var savePoint = document.UndoStack.GetCurrentSavePoint(); // an edit made while the file is being written keeps the document edited
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var temp = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            switch (document.Payload)
            {
                case PdfDocState:
                    var editor = _engines.PdfStructureEditor ?? throw new NotSupportedException("Saving PDFs requires the PDF engine.");
                    var handle = _engines.GetPdfHandle(document) ?? throw new NotSupportedException("The PDF has no engine handle.");
                    await WriteAnnotationsAsync(document, editor, handle, ct).ConfigureAwait(true);
                    await editor.SaveAsync(handle, temp, PdfSaveOptions.Default, ct).ConfigureAwait(true);
                    break;
                case ImageDocState image:
                    var codecs = _engines.CodecRegistry ?? throw new NotSupportedException("Saving images requires the image engine.");
                    var format = codecs.FindByExtension(Path.GetExtension(path)) ?? throw new NotSupportedException($"“{Path.GetExtension(path)}” is not a format Preview Clone can write.");
                    if (!format.CanEncode)
                    {
                        throw new NotSupportedException($"{format.DisplayName} files can be opened but not written.");
                    }

                    var frames = format.SupportsMultiFrame ? image.Frames.ToArray() : [image.Frames[0]];
                    var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                    await using (output.ConfigureAwait(false))
                    {
                        var bits = frames.Any(f => f.Format.IsInteger16()) && format.BitDepths.Contains(16) ? 16 : 8;
                        var options = new ImageEncodeOptions(format.Id, 0.9, image.SourceHasAlpha && format.SupportsAlpha, bits, image.DpiX, image.DpiY, image.SourceProfile)
                        {
                            LoopCount = image.LoopCount,
                            KeepFrameDepth = true,
                        };
                        await codecs.EncodeAsync(frames, output, options, ct).ConfigureAwait(true);
                    }

                    break;
                default:
                    throw new NotSupportedException($"Saving {document.Kind} documents is not available in this milestone.");
            }

            File.Move(temp, path, overwrite: true);
            if (document.Payload is ImageDocState written)
            {
                written.IsDepthReduced = false;
                written.FileOnlyContent = FileOnlyContent.None;
            }

            document.UndoStack.MarkSaved(savePoint);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static async Task WriteAnnotationsAsync(PreviewDocument document, IPdfStructureEditor editor, IPdfDocumentHandle handle, CancellationToken ct)
    {
        // Same rule as the Export layer's writer: pages with records get exactly those (unchanged annotations are left
        // untouched by the engine); pages whose markup was all deleted are cleared.
        var byPage = document.Overlay.ToAnnotationRecords().GroupBy(r => r.PageIndex).ToDictionary(g => g.Key, g => g.ToArray());
        for (var page = 0; page < handle.PageCount; page++)
        {
            if (byPage.TryGetValue(page, out var records))
            {
                await editor.WriteAnnotationsAsync(handle, page, records, ct).ConfigureAwait(true);
            }
            else if ((await handle.GetAnnotationsAsync(page, ct).ConfigureAwait(true)).Count > 0)
            {
                await editor.WriteAnnotationsAsync(handle, page, [], ct).ConfigureAwait(true);
            }
        }
    }
}
