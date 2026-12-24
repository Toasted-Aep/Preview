using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// The PDF document engine (<see cref="IPdfEngine"/>) backed by PDFium. Opening reads the whole file into memory owned by
/// the document, so the source file is never locked and can be saved over in place.
/// </summary>
public sealed class PdfiumEngine : IPdfEngine
{
    /// <summary>The PDF file signature.</summary>
    public static ReadOnlySpan<byte> Signature => "%PDF-"u8;

    private static readonly string[] s_extensions = [".pdf"];
    private static readonly (string Key, string DisplayName)[] s_infoKeys =
    [
        ("Title", "Title"),
        ("Author", "Author"),
        ("Subject", "Subject"),
        ("Keywords", "Keywords"),
        ("Creator", "Content Creator"),
        ("Producer", "Encoding Software"),
        ("CreationDate", "Creation Date"),
        ("ModDate", "Modification Date"),
    ];

    private readonly PdfiumWorker _worker;
    private readonly IOverlaySceneGraphFactory _overlayFactory;
    private readonly IPdfSecurityService? _security;
    private readonly ILogger _logger;

    /// <summary>Initializes the engine.</summary>
    /// <param name="worker">The PDFium worker.</param>
    /// <param name="overlayFactory">Creates the overlay scene graph of opened documents.</param>
    /// <param name="security">The optional QPDF security service (enables <see cref="DocumentCapabilities.Encrypt"/>).</param>
    /// <param name="logger">The logger.</param>
    public PdfiumEngine(PdfiumWorker worker, IOverlaySceneGraphFactory overlayFactory, IPdfSecurityService? security = null, ILogger<PdfiumEngine>? logger = null)
    {
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _overlayFactory = overlayFactory ?? throw new ArgumentNullException(nameof(overlayFactory));
        _security = security;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public DocumentKind Kind => DocumentKind.Pdf;

    /// <inheritdoc />
    public IReadOnlyCollection<string> SupportedExtensions => s_extensions;

    /// <summary>Returns whether <paramref name="header"/> contains the <c>%PDF-</c> signature.</summary>
    /// <param name="header">The first bytes of the file (readers accept the signature within the first 1024 bytes).</param>
    /// <returns>Whether the signature is present.</returns>
    public static bool HasPdfSignature(ReadOnlySpan<byte> header) => header[..Math.Min(header.Length, 1024)].IndexOf(Signature) >= 0;

    /// <inheritdoc />
    public bool CanOpen(string extension, ReadOnlySpan<byte> header)
        => HasPdfSignature(header) || string.Equals(DocumentEngineRegistry.NormalizeExtension(extension ?? string.Empty), ".pdf", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IPdfDocumentHandle GetHandle(PreviewDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return doc.EngineHandle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The document was not opened by the PDFium engine (or has been closed).", nameof(doc));
    }

    /// <inheritdoc />
    /// <exception cref="PasswordRequiredException">The document needs a password, or the given one is wrong.</exception>
    /// <exception cref="InvalidDataException">The content is not a readable PDF, or one that would block PDFium.</exception>
    /// <exception cref="PdfNotRespondingException">PDFium does not come back from the file.</exception>
    public async Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= DocumentOpenOptions.Default;
        string? filePath = null;
        NativeMemoryBuffer buffer;
        switch (source)
        {
            case FileDocumentSource file:
                filePath = Path.GetFullPath(file.Path);
                buffer = await NativeMemoryBuffer.ReadFileAsync(filePath, ct).ConfigureAwait(false);
                break;
            case StreamDocumentSource stream:
                buffer = await NativeMemoryBuffer.ReadStreamAsync(stream.Stream, ct).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"The PDF engine cannot open a {source.GetType().Name}; bitmaps are opened by the image engine or converted with IPdfDocumentFactory.");
        }

        LoadResult loaded;
        var fileSize = buffer.Length;
        var owner = new PdfiumWorkOwner(filePath is null ? source.DisplayName : Path.GetFileName(filePath), fileSize);
        try
        {
            // Lazy open: the page tree is scanned here, off the PDFium thread, so the load below never has to load (and
            // content-parse) a page just to learn its boxes or whether it carries markup (see PageTreeScanner).
            var scan = ScanPageTree(buffer, options.Password, ct, out var findings);
            if (findings.Refusal is { } refusal)
            {
                throw Refused(owner.FileName, refusal);
            }

            loaded = await _worker.InvokeAsync(() => Load(buffer, options.Password, filePath, scan, !findings.CanReadForm, ct), owner, ct).ConfigureAwait(false);
        }
        finally
        {
            // The native document holds its own reference to the memory until it is closed.
            buffer.Dispose();
        }

        var handle = new PdfiumDocumentHandle(_worker, loaded.Document, loaded.Pages.Count, filePath, options.Password, loaded.HasOpenPassword, owner);
        try
        {
            var payload = new PdfDocState(loaded.Pages)
            {
                Security = loaded.Security,
                HasLogicalPageLabels = loaded.HasLabels,
            };
            var overlay = _overlayFactory.Create(DocumentKind.Pdf);
            overlay.LoadFrom(loaded.Annotations);
            var document = new PreviewDocument(payload, filePath, overlay, new PdfViewState())
            {
                EngineHandle = handle,
                Metadata = BuildMetadata(loaded, fileSize),
                Capabilities = ComputeCapabilities(loaded.Security, loaded.HasForms, _security?.IsAvailable == true),
                PersistenceMode = options.PersistenceOverride ?? PersistenceMode.ExplicitSave,
            };
            if (filePath is null)
            {
                document.DisplayName = string.IsNullOrWhiteSpace(source.DisplayName) ? PreviewDocument.UntitledDisplayName : source.DisplayName;
            }

            _logger.LogDebug("Opened PDF {Name}: {Pages} pages, encrypted: {Encrypted}.", document.DisplayName, payload.PageCount, loaded.Security.IsEncrypted);
            return document;
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Returns why a file must not get to PDFium (<see cref="HostileContent"/>), or <see langword="null"/>.</summary>
    /// <param name="file">The file.</param>
    /// <param name="password">Its password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The reason for <see cref="Refused"/>.</returns>
    internal static string? FindRefusal(NativeMemoryBuffer file, string? password, CancellationToken ct)
    {
        if (file.Length is 0 or > PageTreeScanner.MaxScanBytes)
        {
            return null;
        }

        PageTreeScanner.TryScan(file.ToArray(), password, ct, out var findings);
        return findings.Refusal;
    }

    /// <summary>Returns the error for a file that must not get to PDFium (<see cref="HostileContent"/>).</summary>
    /// <param name="fileName">The file name.</param>
    /// <param name="reason">The rest of the sentence "… was not opened: ".</param>
    /// <returns>The error.</returns>
    internal static InvalidDataException Refused(string? fileName, string reason)
        => new($"{(fileName is null ? "The PDF" : $"“{fileName}”")} was not opened: {reason}.");

    /// <summary>Computes the capabilities of a PDF given its permissions.</summary>
    /// <param name="security">The security state.</param>
    /// <param name="hasForms">Whether it has an interactive form.</param>
    /// <param name="canEncrypt">Whether AES-256 encryption is available (QPDF present).</param>
    /// <returns>The capabilities.</returns>
    internal static DocumentCapabilities ComputeCapabilities(PdfSecurityInfo security, bool hasForms, bool canEncrypt)
    {
        var caps = DocumentCapabilities.MultiPage | DocumentCapabilities.TextSearch | DocumentCapabilities.TextSelection
            | DocumentCapabilities.Rotate | DocumentCapabilities.Crop | DocumentCapabilities.Markup | DocumentCapabilities.Highlight;
        if (hasForms)
        {
            caps |= DocumentCapabilities.FormFill;
        }

        if (canEncrypt)
        {
            caps |= DocumentCapabilities.Encrypt;
        }

        if (!security.IsEncrypted)
        {
            return caps;
        }

        if (!security.Allows(PdfPermissions.Modify) && !security.Allows(PdfPermissions.Assemble))
        {
            caps &= ~(DocumentCapabilities.Rotate | DocumentCapabilities.Crop);
        }

        if (!security.Allows(PdfPermissions.Annotate))
        {
            caps &= ~(DocumentCapabilities.Markup | DocumentCapabilities.Highlight);
        }

        if (!security.Allows(PdfPermissions.FillForms) && !security.Allows(PdfPermissions.Annotate))
        {
            caps &= ~DocumentCapabilities.FormFill;
        }

        if (!security.Allows(PdfPermissions.Copy))
        {
            caps &= ~DocumentCapabilities.TextSelection;
        }

        return caps;
    }

    /// <summary>Scans the page tree of the file bytes (see <see cref="PageTreeScanner"/>); <see langword="null"/> when skipped or failed.</summary>
    private IReadOnlyList<ScannedPage>? ScanPageTree(NativeMemoryBuffer buffer, string? password, CancellationToken ct, out HostileFindings findings)
    {
        findings = HostileFindings.None;
        if (buffer.Length == 0 || buffer.Length > PageTreeScanner.MaxScanBytes)
        {
            return null;
        }

        var scan = PageTreeScanner.TryScan(buffer.ToArray(), password, ct, out findings);
        if (scan is null)
        {
            _logger.LogDebug("The page tree could not be scanned; every page is loaded while opening.");
        }

        return scan;
    }

    /// <summary>
    /// Loads the document on the PDFium thread. Only the pages that must be loaded are: page geometry comes from the
    /// page-tree scan (verified against PDFium's displayed page size, which needs no content parsing) and markup is
    /// imported only from pages whose <c>/Annots</c> may hold an annotation the overlay models. Every other page is loaded
    /// on demand (rendering, text, search, links, forms, edits). Without a usable scan every page is loaded, as before.
    /// </summary>
    private static LoadResult Load(NativeMemoryBuffer buffer, string? password, string? filePath, IReadOnlyList<ScannedPage>? scan, bool withoutForms, CancellationToken ct)
    {
        var native = NativeDocument.Load(buffer, password, filePath, withoutForms);
        try
        {
            var count = native.PageCount;
            if (scan is not null && scan.Count != count)
            {
                scan = null; // The managed reader and PDFium disagree about the page tree: trust PDFium.
            }

            var pages = new List<PdfPageRef>(count);
            var annotations = new List<AnnotationRecord>();
            var hasLabels = false;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var label = native.ReadPageLabel(i);
                hasLabels |= label is not null;
                var (geometry, confirmed) = scan is null ? (native.ReadGeometry(i), false) : native.ReadGeometryLazily(i, scan[i].Geometry);
                pages.Add(PdfPageRef.Create(i, geometry, label, filePath));
                if (!confirmed || scan![i].MayHaveMarkup)
                {
                    annotations.AddRange(native.ReadAnnotations(i));
                }
            }

            var encrypted = native.ReadSecurity(false).IsEncrypted;
            var hasOpenPassword = encrypted && !string.IsNullOrEmpty(password) && !NativeDocument.OpensWithoutPassword(buffer);
            var info = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, _) in s_infoKeys)
            {
                if (native.ReadMetaText(key) is { } value)
                {
                    info[key] = value;
                }
            }

            return new LoadResult(native, pages, annotations, hasLabels, native.ReadSecurity(hasOpenPassword), hasOpenPassword, native.HasForms, info, native.ReadFileVersion());
        }
        catch
        {
            native.ReleaseOnWorker();
            throw;
        }
    }

    private static DocumentMetadata BuildMetadata(LoadResult loaded, long fileSize)
    {
        var metadata = new DocumentMetadata
        {
            FileSizeBytes = fileSize,
            PageCount = loaded.Pages.Count,
        };
        foreach (var (key, displayName) in s_infoKeys)
        {
            if (!loaded.Info.TryGetValue(key, out var value))
            {
                continue;
            }

            if (key is "CreationDate" or "ModDate" && PdfDate.TryParse(value, out var date))
            {
                value = date.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            }

            metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Pdf, key, displayName, value, false));
        }

        if (loaded.Info.TryGetValue("Keywords", out var keywords))
        {
            foreach (var keyword in keywords.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                metadata.Keywords.Add(keyword);
            }
        }

        if (loaded.FileVersion is { } version)
        {
            metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Pdf, "Version", "Version", string.Create(CultureInfo.InvariantCulture, $"{version / 10}.{version % 10}"), false));
        }

        metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Pdf, "Encryption", "Security", loaded.Security.IsEncrypted ? loaded.Security.EncryptionMethod : "None", false));
        return metadata;
    }

    private sealed record LoadResult(
        NativeDocument Document,
        IReadOnlyList<PdfPageRef> Pages,
        IReadOnlyList<AnnotationRecord> Annotations,
        bool HasLabels,
        PdfSecurityInfo Security,
        bool HasOpenPassword,
        bool HasForms,
        IReadOnlyDictionary<string, string> Info,
        int? FileVersion);
}
