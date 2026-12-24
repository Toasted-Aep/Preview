using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// One PDFium document and everything attached to it: the unmanaged file copy it reads from, the form-fill environment
/// and an LRU cache of loaded pages and text pages. Every member must be called on the PDFium worker thread.
/// </summary>
/// <remarks>
/// Native objects are released explicitly (in the order PDFium requires: text pages, pages with
/// <c>FORM_OnBeforeClosePage</c>, form environment, document, memory) rather than through <see cref="SafeHandle"/>s,
/// because a SafeHandle could be released on the finalizer thread, which must never touch PDFium. The worker registers
/// each instance and releases leaked ones before <c>FPDF_DestroyLibrary</c>.
/// </remarks>
internal sealed unsafe partial class NativeDocument : IPdfiumResource
{
    private const int MaxCachedPages = 16;
    private const int MaxCachedTexts = 256;

    /// <summary>The largest source whose saves are corrected: the whole file has to fit into one array.</summary>
    private const long MaxCorrectedBytes = 2_000_000_000;

    // FPDF_FORMFILLINFO version 1 is 280 bytes on 64-bit targets; a zeroed, larger block leaves every optional callback
    // null (PDFium checks each one before calling it) and must stay alive until FPDFDOC_ExitFormFillEnvironment.
    private const int FormFillInfoBytes = 512;

    private readonly PdfiumThread _thread;
    private readonly NativeMemoryBuffer? _buffer;
    private readonly string? _password;
    private readonly LinkedList<CachedPage> _lru = new();
    private readonly Dictionary<int, LinkedListNode<CachedPage>> _pages = [];
    private readonly Dictionary<int, PageText> _texts = [];
    private void* _formInfo;
    private bool _released;
    private bool? _sourceShowsMetadata;
    private bool? _hasCompressedMetadata;

    private NativeDocument(PdfiumThread thread, nint document, NativeMemoryBuffer? buffer, string? password = null, bool withoutForms = false)
    {
        IsWithoutForms = withoutForms;
        _thread = thread;
        Handle = document;
        _buffer = buffer;
        _password = password;
        if (!withoutForms)
        {
            InitializeForms();
        }

        thread.Register(this);
    }

    /// <summary>Gets the <c>FPDF_DOCUMENT</c>.</summary>
    public nint Handle { get; private set; }

    /// <summary>Gets the <c>FPDF_FORMHANDLE</c>, or 0 when the environment could not be created.</summary>
    public nint FormHandle { get; private set; }

    /// <summary>
    /// Gets a value indicating whether PDFium was not told to read the interactive form because that would not end
    /// (<see cref="HostileContent"/>). The fields are not shown; they stay in the file.
    /// </summary>
    public bool IsWithoutForms { get; }

    /// <summary>Gets the number of pages.</summary>
    public int PageCount
    {
        get
        {
            EnsureAlive();
            return Math.Max(0, PdfiumNative.FPDF_GetPageCount(Handle));
        }
    }

    /// <summary>Opens a document from a memory block. The block is referenced until the document is released.</summary>
    /// <param name="buffer">The file content.</param>
    /// <param name="password">The open password, or <see langword="null"/>.</param>
    /// <param name="filePath">The source path, for error messages.</param>
    /// <param name="withoutForms">Whether to leave the interactive form alone (<see cref="IsWithoutForms"/>).</param>
    /// <returns>The document.</returns>
    /// <exception cref="PasswordRequiredException">A password is required or incorrect.</exception>
    public static NativeDocument Load(NativeMemoryBuffer buffer, string? password, string? filePath, bool withoutForms = false)
    {
        var thread = RequireThread();
        var addedRef = false;
        buffer.DangerousAddRef(ref addedRef);
        try
        {
            var document = LoadRaw(buffer, password);
            if (document == 0)
            {
                throw MapLoadError(PdfiumNative.FPDF_GetLastError(), password, filePath);
            }

            return new NativeDocument(thread, document, buffer, password, withoutForms);
        }
        catch
        {
            if (addedRef)
            {
                buffer.DangerousRelease();
            }

            throw;
        }
    }

    /// <summary>Creates an empty document (<c>FPDF_CreateNewDocument</c>).</summary>
    /// <returns>The document.</returns>
    public static NativeDocument CreateNew()
    {
        var thread = RequireThread();
        var document = PdfiumNative.FPDF_CreateNewDocument();
        if (document == 0)
        {
            throw new InvalidOperationException("PDFium could not create a new document.");
        }

        return new NativeDocument(thread, document, null);
    }

    /// <summary>Returns whether the content opens without a password (i.e. it has no open password).</summary>
    /// <param name="buffer">The file content.</param>
    /// <returns>Whether it opens without a password.</returns>
    public static bool OpensWithoutPassword(NativeMemoryBuffer buffer)
    {
        RequireThread();
        var addedRef = false;
        buffer.DangerousAddRef(ref addedRef);
        try
        {
            var document = LoadRaw(buffer, null);
            if (document == 0)
            {
                return false;
            }

            PdfiumNative.FPDF_CloseDocument(document);
            return true;
        }
        finally
        {
            if (addedRef)
            {
                buffer.DangerousRelease();
            }
        }
    }

    /// <summary>Returns a loaded page (cached; <c>FORM_OnAfterLoadPage</c> has been called).</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The <c>FPDF_PAGE</c>.</returns>
    public nint GetPage(int index) => GetCachedPage(index).Value.Page;

    /// <summary>
    /// Loads a page and pins it in the cache until the returned scope is disposed, so loading other pages meanwhile
    /// (for example to resolve link destinations) can never close a page handle that is still being enumerated.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <returns>The pin scope; <see cref="PagePin.Page"/> is the <c>FPDF_PAGE</c>.</returns>
    private PagePin PinPage(int index)
    {
        var cached = GetCachedPage(index).Value;
        cached.Pins++;
        return new PagePin(this, cached);
    }

    /// <summary>Returns the text page of a page (cached with the page).</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The <c>FPDF_TEXTPAGE</c>.</returns>
    public nint GetTextPage(int index)
    {
        var node = GetCachedPage(index);
        var cached = node.Value;
        if (cached.TextPage == 0)
        {
            cached.TextPage = PdfiumNative.FPDFText_LoadPage(cached.Page);
            if (cached.TextPage == 0)
            {
                throw new InvalidOperationException($"PDFium could not extract the text of page {index + 1}.");
            }
        }

        return cached.TextPage;
    }

    /// <summary>Closes every cached page and forgets cached text (after any structural or page-dictionary edit).</summary>
    public void InvalidatePages()
    {
        foreach (var cached in _lru)
        {
            ClosePage(cached);
        }

        _lru.Clear();
        _pages.Clear();
        _texts.Clear();
    }

    /// <summary>Reads the boxes and rotation of a page.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The geometry (crop box <see langword="null"/> when absent or equal to the media box).</returns>
    public PdfPageGeometry ReadGeometry(int index)
    {
        var page = GetPage(index);
        float left, bottom, right, top;
        var rotation = PageRotationExtensions.FromDegrees((PdfiumNative.FPDFPage_GetRotation(page) & 3) * 90);
        RectD media;
        if (PdfiumNative.FPDFPage_GetMediaBox(page, &left, &bottom, &right, &top) != 0)
        {
            media = RectD.FromLTRB(left, bottom, right, top).Normalize();
        }
        else
        {
            // FPDFPage_GetMediaBox reads only the page dictionary itself. For an inherited (or missing) /MediaBox use the
            // box PDFium actually renders: its effective box, which follows /Parent inheritance for both boxes (an
            // inherited media box combined with the page's own crop box must not collapse to the crop box size at 0,0).
            FsRectF effective;
            if (PdfiumNative.FPDF_GetPageBoundingBox(page, &effective) != 0)
            {
                media = RectD.FromLTRB(effective.Left, effective.Bottom, effective.Right, effective.Top).Normalize();
            }
            else
            {
                double width = PdfiumNative.FPDF_GetPageWidthF(page);
                double height = PdfiumNative.FPDF_GetPageHeightF(page);
                media = rotation.SwapsDimensions() ? new RectD(0, 0, height, width) : new RectD(0, 0, width, height);
            }
        }

        RectD? crop = null;
        if (PdfiumNative.FPDFPage_GetCropBox(page, &left, &bottom, &right, &top) != 0)
        {
            var box = RectD.FromLTRB(left, bottom, right, top).Normalize();
            if (!box.IsEmpty && !box.IsNear(media, 0.01))
            {
                crop = box;
            }
        }

        return new PdfPageGeometry(media, crop, rotation);
    }

    /// <summary>Reads the logical label of a page.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The label, or <see langword="null"/> when the document defines none.</returns>
    public string? ReadPageLabel(int index)
    {
        EnsureIndex(index);
        var document = Handle;
        var label = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDF_GetPageLabel(document, index, buffer, length));
        return label.Length == 0 ? null : label;
    }

    /// <summary>Reads an Info dictionary entry (<c>FPDF_GetMetaText</c>).</summary>
    /// <param name="tag">The key, e.g. <c>Title</c>.</param>
    /// <returns>The value, or <see langword="null"/> when empty.</returns>
    public string? ReadMetaText(string tag)
    {
        EnsureAlive();
        var key = NativeText.Utf8Z(tag);
        var document = Handle;
        string value;
        fixed (byte* k = key)
        {
            var keyPointer = k;
            value = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDF_GetMetaText(document, keyPointer, buffer, length));
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Returns the file version (e.g. 17 for PDF 1.7), or <see langword="null"/>.</summary>
    /// <returns>The version.</returns>
    public int? ReadFileVersion()
    {
        EnsureAlive();
        int version;
        return PdfiumNative.FPDF_GetFileVersion(Handle, &version) != 0 ? version : null;
    }

    /// <summary>
    /// Gets a value indicating whether the document has compressed XMP packets, its own or ones that came with inserted pages:
    /// PDFium drops their filter.
    /// </summary>
    internal bool HasCompressedMetadata
        => _hasCompressedMetadata ??= _buffer is not null
            && PdfiumSaveCorrection.HasCompressedMetadata(new ReadOnlySpan<byte>(_buffer.Pointer, (int)Math.Min(_buffer.Length, int.MaxValue)));

    /// <summary>Saves the document to a stream.</summary>
    /// <remarks>
    /// What PDFium writes wrongly is corrected in memory before anything is written (<see cref="PdfiumSaveCorrection"/>): its own
    /// output of an encrypted document shows metadata that the file keeps secret.
    /// </remarks>
    /// <param name="output">The destination.</param>
    /// <param name="flags">The <c>FPDF_SaveAsCopy</c> flags.</param>
    /// <exception cref="NotSupportedException">The encrypted document is too large to be corrected.</exception>
    public void Save(Stream output, uint flags)
    {
        EnsureAlive();
        RemoveGeneratedAppearances(); // what PDFium added to annotations in this session does not belong in the file
        if (NeedsCorrection)
        {
            output.Write(SaveToArray(flags));
        }
        else
        {
            PdfiumWriter.Save(Handle, output, flags);
        }
    }

    /// <summary>Saves the document to a byte array (snapshots, temporary copies); see <see cref="Save"/>.</summary>
    /// <param name="flags">The <c>FPDF_SaveAsCopy</c> flags.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="NotSupportedException">The encrypted document is too large to be corrected.</exception>
    public byte[] SaveToArray(uint flags = PdfiumConstants.SaveNoIncremental)
    {
        EnsureAlive();
        RemoveGeneratedAppearances(); // see Save
        if (!NeedsCorrection)
        {
            return PdfiumWriter.SaveToArray(Handle, flags);
        }

        if (_buffer?.Length > MaxCorrectedBytes)
        {
            throw new NotSupportedException("This encrypted PDF is larger than 2 GB. It cannot be saved without showing its metadata to everybody, so it was not saved.");
        }

        // An update keeps every byte of the source, and with it metadata that an earlier save left readable.
        var isUpdate = _buffer is not null && flags == PdfiumConstants.SaveIncremental && !(IsEncrypted && SourceShowsMetadata());
        var saved = PdfiumWriter.SaveToArray(Handle, isUpdate ? PdfiumConstants.SaveIncremental : PdfiumConstants.SaveNoIncremental);
        return PdfiumSaveCorrection.Apply(saved, _buffer?.ToArray(), _password, isUpdate);
    }

    /// <summary>Takes over that pages of another document were inserted, whose compressed XMP packets need a correction from now on.</summary>
    /// <param name="source">The other document.</param>
    private void AdoptMetadataOf(NativeDocument source) => _hasCompressedMetadata = HasCompressedMetadata || source.HasCompressedMetadata;

    /// <summary>Gets a value indicating whether the thread this document was opened on was given up: nothing native of it may be used.</summary>
    public bool IsAbandoned => _thread.IsAbandoned;

    /// <summary>Gets the bytes the document was opened from, or <see langword="null"/>.</summary>
    internal NativeMemoryBuffer? Source => _buffer;

    /// <inheritdoc />
    public void ReleaseOnWorker() => Release(isStuck: false);

    /// <summary>Closes the document.</summary>
    /// <param name="isStuck">Whether a call on this very document has not come back: its bytes are still being read.</param>
    public void Release(bool isStuck)
    {
        if (_released)
        {
            return;
        }

        _released = true;
        if (_thread.IsAbandoned)
        {
            // The native part belongs to another copy of the library, whose only thread is stuck.
            if (!isStuck)
            {
                _buffer?.DangerousRelease();
            }

            return;
        }
        try
        {
            InvalidatePages();
            if (FormHandle != 0)
            {
                PdfiumNative.FPDFDOC_ExitFormFillEnvironment(FormHandle);
                FormHandle = 0;
            }

            if (_formInfo is not null)
            {
                NativeMemory.Free(_formInfo);
                _formInfo = null;
            }

            if (Handle != 0)
            {
                PdfiumNative.FPDF_CloseDocument(Handle);
                Handle = 0;
            }
        }
        finally
        {
            _buffer?.DangerousRelease();
            _thread.Unregister(this);
        }
    }

    /// <summary>Throws when <paramref name="index"/> is not a page index.</summary>
    /// <param name="index">The index.</param>
    public void EnsureIndex(int index)
    {
        var count = PageCount;
        if ((uint)index >= (uint)count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The page index must be between 0 and {count - 1}.");
        }
    }

    private static PdfiumThread RequireThread()
        => PdfiumThread.Current ?? throw new InvalidOperationException("PDFium may only be called on the PDFium worker thread.");

    private static nint LoadRaw(NativeMemoryBuffer buffer, string? password)
    {
        if (password is null)
        {
            return PdfiumNative.FPDF_LoadMemDocument64(buffer.Pointer, (nuint)buffer.Length, null);
        }

        // PDFium accepts UTF-8 (or Latin-1) passwords and converts between them as the security handler requires.
        var bytes = NativeText.Utf8Z(password);
        try
        {
            fixed (byte* p = bytes)
            {
                return PdfiumNative.FPDF_LoadMemDocument64(buffer.Pointer, (nuint)buffer.Length, p);
            }
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static Exception MapLoadError(uint error, string? password, string? filePath)
    {
        var name = filePath is null ? "The document" : $"'{Path.GetFileName(filePath)}'";
        return error switch
        {
            PdfiumConstants.ErrPassword => new PasswordRequiredException(filePath, wasPasswordIncorrect: !string.IsNullOrEmpty(password)),
            PdfiumConstants.ErrSecurity => new NotSupportedException($"{name} uses an unsupported security handler."),
            PdfiumConstants.ErrFormat => new InvalidDataException($"{name} is not a PDF file or is damaged."),
            PdfiumConstants.ErrFile => new IOException($"{name} could not be read."),
            _ => new InvalidDataException($"PDFium could not open {name} (error {error})."),
        };
    }

    private void InitializeForms()
    {
        _formInfo = NativeMemory.AllocZeroed(FormFillInfoBytes);
        *(int*)_formInfo = 1; // FPDF_FORMFILLINFO.version: stable interfaces only, no JavaScript platform.
        FormHandle = PdfiumNative.FPDFDOC_InitFormFillEnvironment(Handle, _formInfo);
        if (FormHandle == 0)
        {
            NativeMemory.Free(_formInfo);
            _formInfo = null;
        }
    }

    private LinkedListNode<CachedPage> GetCachedPage(int index)
    {
        EnsureIndex(index);
        if (_pages.TryGetValue(index, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node;
        }

        var page = PdfiumNative.FPDF_LoadPage(Handle, index);
        if (page == 0)
        {
            throw new InvalidDataException($"PDFium could not load page {index + 1}.");
        }

        PageLoadCount++;
        node = _lru.AddFirst(new CachedPage(index, page));
        _pages[index] = node;
        AttachToFormView(node.Value);
        TrimCache(node);
        return node;
    }

    private void TrimCache(LinkedListNode<CachedPage>? keep)
    {
        // Evict least recently used pages, skipping pinned ones (and the page just requested); the cache may stay over
        // its limit while pins are held and shrinks again when the last pin is released.
        var candidate = _lru.Last;
        while (_lru.Count > MaxCachedPages && candidate is not null)
        {
            var previous = candidate.Previous;
            if (candidate != keep && candidate.Value.Pins == 0)
            {
                _lru.Remove(candidate);
                _pages.Remove(candidate.Value.Index);
                ClosePage(candidate.Value);
            }

            candidate = previous;
        }
    }

    private void ClosePage(CachedPage cached)
    {
        if (cached.Page != 0)
        {
            RemoveGeneratedAppearances(cached);
        }

        if (cached.TextPage != 0)
        {
            PdfiumNative.FPDFText_ClosePage(cached.TextPage);
            cached.TextPage = 0;
        }

        if (cached.Page != 0)
        {
            if (FormHandle != 0)
            {
                PdfiumNative.FORM_OnBeforeClosePage(cached.Page, FormHandle);
            }

            PdfiumNative.FPDF_ClosePage(cached.Page);
            cached.Page = 0;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the output of PDFium has to be corrected. A plain document that is too large for it is
    /// written without: only a compressed XMP packet can be lost.
    /// </summary>
    private bool NeedsCorrection => IsEncrypted || (HasCompressedMetadata && !(_buffer?.Length > MaxCorrectedBytes));

    private bool SourceShowsMetadata()
        => _sourceShowsMetadata ??= PdfiumSaveCorrection.HasReadableMetadata(_buffer!.ToArray(), _password);

    private void EnsureAlive()
    {
        if (_released || Handle == 0)
        {
            throw new ObjectDisposedException(nameof(NativeDocument), "The PDF document has been closed.");
        }

        if (_thread.IsAbandoned)
        {
            throw new PdfNotRespondingException("The work was interrupted because another PDF did not respond. Try again.", null);
        }

        if (!_thread.IsCurrentThread)
        {
            throw new InvalidOperationException("PDFium may only be called on the PDFium worker thread.");
        }
    }

    private sealed class CachedPage(int index, nint page)
    {
        public int Index { get; } = index;

        public nint Page { get; set; } = page;

        public nint TextPage { get; set; }

        public int Pins { get; set; }

        /// <summary>Gets or sets the annotations that had no appearance when the page was loaded.</summary>
        public IReadOnlyList<AnnotationWithoutAppearance> WithoutAppearance { get; set; } = [];

        /// <summary>Gets or sets a value indicating whether <see cref="ShowMissingTexts"/> has run for the page.</summary>
        public bool ShowsMissingTexts { get; set; }
    }

    /// <summary>Keeps a cached page loaded while in scope (see <see cref="PinPage"/>).</summary>
    private readonly struct PagePin : IDisposable
    {
        private readonly NativeDocument _owner;
        private readonly CachedPage _cached;

        public PagePin(NativeDocument owner, CachedPage cached)
        {
            _owner = owner;
            _cached = cached;
        }

        /// <summary>Gets the pinned <c>FPDF_PAGE</c>.</summary>
        public nint Page => _cached.Page;

        /// <inheritdoc />
        public void Dispose()
        {
            if (_cached is null || _cached.Pins == 0)
            {
                return;
            }

            _cached.Pins--;
            if (_cached.Pins == 0 && _cached.Page != 0)
            {
                _owner.TrimCache(null);
            }
        }
    }
}
