using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Lossless page-tree edits and saving on PDFium documents (<see cref="IPdfStructureEditor"/>). Every method mutates the
/// open document; the undoable commands in <c>PreviewClone.Pdf.Commands</c> wrap them and keep the payload in sync.
/// </summary>
public sealed class PdfiumStructureEditor : IPdfStructureEditor
{
    private readonly IPdfSecurityService? _security;
    private readonly ILogger _logger;
    private readonly ExtractedPagePasswords _extractedPasswords = new();

    /// <summary>Initializes the editor.</summary>
    /// <param name="security">The QPDF security service used for AES-256 encryption and linearization, if registered.</param>
    /// <param name="logger">The logger.</param>
    public PdfiumStructureEditor(IPdfSecurityService? security = null, ILogger<PdfiumStructureEditor>? logger = null)
    {
        _security = security;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public Task ReorderPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> newOrder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        var order = newOrder.ToArray();
        return Resolve(handle).MutateAsync(d => Run(() => d.ReorderPages(order)), ct);
    }

    /// <inheritdoc />
    public Task DeletePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var list = pages.ToArray();
        return Resolve(handle).MutateAsync(d => Run(() => d.DeletePages(list)), ct);
    }

    /// <inheritdoc />
    public Task InsertBlankPageAsync(IPdfDocumentHandle handle, int index, SizeD sizePoints, CancellationToken ct = default)
        => Resolve(handle).MutateAsync(d => Run(() => d.InsertBlankPage(index, sizePoints)), ct);

    /// <inheritdoc />
    /// <exception cref="Core.Abstractions.Engines.PasswordRequiredException">The source needs a (different) password.</exception>
    public async Task<int> InsertPagesFromFileAsync(IPdfDocumentHandle handle, int index, string path, IReadOnlyList<int>? pages, string? password, CancellationToken ct = default)
    {
        var target = Resolve(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var list = pages?.ToArray();
        using var buffer = await NativeMemoryBuffer.ReadFileAsync(fullPath, ct).ConfigureAwait(false);
        password ??= _extractedPasswords.Find(buffer);
        if (await Task.Run(() => PdfiumEngine.FindRefusal(buffer, password, ct), ct).ConfigureAwait(false) is { } refusal)
        {
            throw PdfiumEngine.Refused(Path.GetFileName(fullPath), refusal);
        }

        // PDFium garbles streams that are not protected with the file's default method, so it gets an encrypted file in
        // clear text, in memory only. When that is not possible, it reads the file itself.
        // The form of the other file is not needed, so PDFium does not have to read it. The work belongs to that file: when it
        // does not end, this document goes on as it was before.
        using var plain = await Task.Run(() => DecryptForImport(buffer, password, ct), ct).ConfigureAwait(false);
        return await target.MutateAsync(
            d =>
            {
                var source = plain is not null
                    ? NativeDocument.Load(plain, null, fullPath, withoutForms: true)
                    : NativeDocument.Load(buffer, password, fullPath, withoutForms: true);
                try
                {
                    return d.ImportPages(source, list, index);
                }
                finally
                {
                    source.ReleaseOnWorker();
                }
            },
            ct,
            new PdfiumWorkOwner(Path.GetFileName(fullPath), buffer.Length)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RotatePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, int quarterTurnsClockwise, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var list = pages.ToArray();
        return Resolve(handle).MutateAsync(d => Run(() => d.RotatePages(list, quarterTurnsClockwise)), ct);
    }

    /// <inheritdoc />
    public Task SetCropBoxAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, RectD? cropBoxPoints, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var list = pages.ToArray();
        return Resolve(handle).MutateAsync(d => Run(() => d.SetCropBox(list, cropBoxPoints)), ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Pages of an encrypted document are written with the same key, <c>/Encrypt</c> dictionary and <c>/ID</c>: the file
    /// opens with the document's passwords and has its permissions.
    /// </remarks>
    /// <exception cref="NotSupportedException">The document is encrypted in a way that cannot be kept.</exception>
    public async Task ExtractPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, string outputPath, CancellationToken ct = default)
    {
        var source = Resolve(handle);
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (pages.Count == 0)
        {
            throw new ArgumentException("At least one page must be extracted.", nameof(pages));
        }

        var list = pages.ToArray();
        if (await PrivatePdfCopy.TakeEncryptedAsync(source, ct).ConfigureAwait(false) is not { } copy)
        {
            await AtomicFile.WriteAsync(outputPath, temp => source.InvokeAsync(d => Extract(d, list, e => Run(() => WriteToFile(e, temp, PdfiumConstants.SaveNoIncremental))), ct)).ConfigureAwait(false);
            return;
        }

        // The pages are plain only in memory; the file gets the protection of the document they come from. They are taken
        // from a decrypted copy, because PDFium misreads streams that are not protected with the file's default method.
        var plain = await source.InvokeAsync(
            _ =>
            {
                var document = copy.Load();
                try
                {
                    return Extract(document, list, e => e.SaveToArray(PdfiumConstants.SaveNoIncremental));
                }
                finally
                {
                    document.ReleaseOnWorker();
                }
            },
            ct).ConfigureAwait(false);
        var bytes = await Task.Run(() => copy.Protect(plain, ct), ct).ConfigureAwait(false);
        await AtomicFile.WriteAsync(outputPath, temp => File.WriteAllBytesAsync(temp, bytes, ct)).ConfigureAwait(false);
        _extractedPasswords.Remember(copy.Protection!, source.Password);
    }

    /// <summary>Decrypts a file whose pages are inserted, or returns <see langword="null"/> when it is plain or its key is not known.</summary>
    private static NativeMemoryBuffer? DecryptForImport(NativeMemoryBuffer file, string? password, CancellationToken ct)
    {
        if (!file.Contains("/Encrypt"u8))
        {
            return null;
        }

        try
        {
            var bytes = file.ToArray();
            var reader = PdfFileReader.Open(bytes, password, PdfWorkBudget.ForObjects(bytes.Length, ct));
            return reader.Protection is null ? null : NativeMemoryBuffer.FromBytes(PdfPlainCopy.Create(reader, dropCryptFilters: true));
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static T Extract<T>(NativeDocument source, int[] pages, Func<NativeDocument, T> use)
    {
        var extracted = NativeDocument.CreateNew();
        try
        {
            extracted.ImportPages(source, pages, 0);
            extracted.CopyViewerPreferencesFrom(source);
            return use(extracted);
        }
        finally
        {
            extracted.ReleaseOnWorker();
        }
    }

    /// <inheritdoc />
    public Task WriteAnnotationsAsync(IPdfDocumentHandle handle, int page, IReadOnlyList<AnnotationRecord> annotations, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(annotations);
        var records = annotations.ToArray();
        var document = Resolve(handle);
        return document.MutateAsync(
            d =>
            {
                var pending = d.ReplaceMarkupAnnotations(page, records);
                if (pending.Count > 0)
                {
                    // Generated form-text appearances need font resources, which only a file-structure edit can add.
                    document.EditFileOnWorker(d, (_, update) => AppearanceFontPatch.Apply(update, page, pending));
                }

                return true;
            },
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The file is written next to <paramref name="outputPath"/> and swapped in atomically, so saving over the open
    /// document's own file is safe (the engine never locks it). <see cref="PdfSaveOptions.FlattenAnnotations"/> flattens a
    /// copy (the open document keeps its live annotations). <see cref="PdfSaveOptions.Sanitize"/> forces a full rewrite and
    /// then runs the garbage-collecting <see cref="PdfSanitizer"/>, so no unreferenced object (such as a content stream
    /// orphaned by redaction) survives; an encrypted document stays encrypted with the same key, passwords and permissions.
    /// Encryption and linearization are post-processed by the
    /// <see cref="IPdfSecurityService"/> (QPDF).
    /// </remarks>
    /// <exception cref="NotSupportedException">Encryption or linearization was requested but QPDF is unavailable.</exception>
    public async Task SaveAsync(IPdfDocumentHandle handle, string outputPath, PdfSaveOptions options, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        options ??= PdfSaveOptions.Default;
        var needsQpdf = options.Encryption is not null || options.Linearize;
        if (needsQpdf && _security is not { IsAvailable: true })
        {
            throw new NotSupportedException(_security?.UnavailableReason
                ?? "AES-256 encryption and linearization require QPDF. Run scripts/Fetch-Qpdf.ps1 (see native/qpdf/README.md) and restart Preview Clone.");
        }

        var temps = new List<string>();
        try
        {
            var current = AtomicFile.CreateTempPath(outputPath);
            temps.Add(current);
            string[] redactedText = [];
            var isRedacted = false;

            // An encrypted document is sanitized from a copy decrypted in memory; the rewrite encrypts it with the same key.
            var copyOfEncrypted = options.Sanitize ? await PrivatePdfCopy.TakeEncryptedAsync(document, ct).ConfigureAwait(false) : null;
            var unsanitized = await document.InvokeAsync(
                d =>
                {
                    redactedText = [.. d.RedactedText];
                    isRedacted = d.IsRedacted;
                    var invisibleText = options.InvisibleText is { Count: > 0 } layers ? layers : null;
                    if (options.FlattenAnnotations || invisibleText is not null)
                    {
                        // Flattening and embedded OCR text change the written file only: they run on a copy. Without
                        // flattening or sanitizing, an incremental save stays incremental (the copy keeps the source prefix).
                        var flags = options.Incremental && !options.FlattenAnnotations && !options.Sanitize && d.HasSourceBytes
                            ? PdfiumConstants.SaveIncremental
                            : PdfiumConstants.SaveNoIncremental;
                        var copy = copyOfEncrypted?.Load() ?? LoadCopy(d.SaveToArray(flags), document, d.IsWithoutForms);
                        try
                        {
                            if (options.FlattenAnnotations)
                            {
                                copy.FlattenAllPages();
                            }

                            IReadOnlyList<InvisibleWord> unencodable = [];
                            if (invisibleText is not null)
                            {
                                var report = copy.EmbedInvisibleText(invisibleText);
                                unencodable = report.Unencodable;
                                _logger.LogDebug(
                                    "Embedded {Added} recognised word(s) as invisible text in Helvetica ({Native} over native text skipped, {Other} outside WinAnsi pending).",
                                    report.WordsAdded,
                                    report.WordsSkippedNative,
                                    unencodable.Count);
                            }

                            if (options.Sanitize)
                            {
                                return AddUnencodableWords(copy.SaveToArray(PdfiumConstants.SaveNoIncremental), unencodable, copyOfEncrypted is null ? document.Password : copyOfEncrypted.Password, ct);
                            }

                            if (unencodable.Count > 0)
                            {
                                WriteBytes(current, AddUnencodableWords(copy.SaveToArray(flags), unencodable, document.Password, ct));
                            }
                            else
                            {
                                WriteToFile(copy, current, flags);
                            }
                        }
                        finally
                        {
                            copy.ReleaseOnWorker();
                        }
                    }
                    else if (options.Sanitize)
                    {
                        // A sanitized save is always a full rewrite (never incremental).
                        return copyOfEncrypted?.Bytes ?? d.SaveToArray(PdfiumConstants.SaveNoIncremental);
                    }
                    else
                    {
                        var flags = options.Incremental && d.HasSourceBytes ? PdfiumConstants.SaveIncremental : PdfiumConstants.SaveNoIncremental;
                        WriteToFile(d, current, flags);
                    }

                    return null;
                },
                ct).ConfigureAwait(false);

            if (unsanitized is not null)
            {
                // PDFium's full save keeps every object of the file, including content streams orphaned by redaction;
                // the managed garbage-collecting rewrite drops everything unreachable (off the PDFium thread).
                var statistics = default(PdfSanitizeStatistics);
                var sanitizeOptions = copyOfEncrypted?.CreateSanitizeOptions(redactedText, ct) ?? new PdfSanitizeOptions { RedactedText = redactedText, Cancellation = ct };
                sanitizeOptions = sanitizeOptions with { IsRedaction = isRedacted };
                var sanitized = await Task.Run(() => PdfSanitizer.Rewrite(unsanitized, sanitizeOptions, out statistics), ct).ConfigureAwait(false);
                await using (var stream = new FileStream(current, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    await stream.WriteAsync(sanitized, ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                _logger.LogDebug(
                    "Sanitized save dropped {Dropped} unreferenced object(s) of {Read}; deleted {Redacted} redacted annotation(s) and {Fields} emptied field(s), scrubbed {Strings} string(s), removed {Metadata} XMP packet(s) and {Thumbs} thumbnail(s).",
                    statistics!.ObjectsDropped,
                    statistics.ObjectsRead,
                    statistics.RedactedObjectsDeleted,
                    statistics.FieldsPruned,
                    statistics.StringsScrubbed,
                    statistics.MetadataStreamsRemoved,
                    statistics.ThumbnailsRemoved);
            }

            if (options.Encryption is { } encryption)
            {
                var encrypted = AtomicFile.CreateTempPath(outputPath);
                temps.Add(encrypted);
                await _security!.EncryptAsync(current, encrypted, encryption, document.Password, ct).ConfigureAwait(false);
                current = encrypted;
            }

            if (options.Linearize)
            {
                var linearized = AtomicFile.CreateTempPath(outputPath);
                temps.Add(linearized);
                var password = options.Encryption is { } e ? (e.OwnerPassword is { Length: > 0 } owner ? owner : e.OpenPassword) : document.Password;
                await _security!.LinearizeAsync(current, linearized, password, ct).ConfigureAwait(false);
                current = linearized;
            }

            ct.ThrowIfCancellationRequested();
            AtomicFile.Commit(current, outputPath);
            _logger.LogDebug("Saved PDF to {Path} (flatten: {Flatten}, sanitize: {Sanitize}, encrypt: {Encrypt}, linearize: {Linearize}).", outputPath, options.FlattenAnnotations, options.Sanitize, options.Encryption is not null, options.Linearize);
        }
        finally
        {
            foreach (var temp in temps)
            {
                AtomicFile.TryDelete(File.Exists(temp) ? temp : null);
            }
        }
    }

    /// <summary>Writes a native document to a new file (PDFium thread only).</summary>
    internal static void WriteToFile(NativeDocument document, string path, uint flags)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        document.Save(stream, flags);
        stream.Flush(flushToDisk: true);
    }

    private static NativeDocument LoadCopy(byte[] bytes, PdfiumDocumentHandle document, bool isWithoutForms)
    {
        using var buffer = NativeMemoryBuffer.FromBytes(bytes);
        return NativeDocument.Load(buffer, document.Password, document.FilePath, isWithoutForms);
    }

    private static void WriteBytes(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Appends the recognised words WinAnsi cannot encode as an incremental update (<see cref="InvisibleTextPatch"/>). An
    /// encrypted or structurally unreadable file keeps the words that were already embedded and logs the rest as skipped,
    /// because the optional OCR text must never fail the export.
    /// </summary>
    private byte[] AddUnencodableWords(byte[] saved, IReadOnlyList<InvisibleWord> words, string? password, CancellationToken ct)
    {
        if (words.Count == 0)
        {
            return saved;
        }

        try
        {
            var update = new PdfIncrementalUpdate(PdfFileReader.Open(saved, password, PdfWorkBudget.ForObjects(saved.Length, ct)));
            var written = InvisibleTextPatch.Apply(update, words);
            _logger.LogDebug("Embedded {Written} recognised word(s) outside WinAnsi as invisible text with ToUnicode fonts.", written);
            return update.Build();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            _logger.LogWarning(ex, "{Count} recognised word(s) outside WinAnsi could not be embedded as invisible text.", words.Count);
            return saved;
        }
    }

    private static PdfiumDocumentHandle Resolve(IPdfDocumentHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return handle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The handle was not created by the PDFium engine.", nameof(handle));
    }

    private static bool Run(Action action)
    {
        action();
        return true;
    }
}
