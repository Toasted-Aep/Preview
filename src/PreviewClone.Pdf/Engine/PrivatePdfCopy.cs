using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// The current (unsaved) state of an open document, taken so that it can be changed without touching the document.
/// </summary>
/// <remarks>
/// An encrypted document is copied in clear text, in memory only, together with the protection its replacement has to be
/// written with. When the key cannot be derived, the copy stays encrypted and <see cref="Protection"/> is
/// <see langword="null"/>.
/// </remarks>
internal sealed class PrivatePdfCopy
{
    private readonly byte[] _bytes;
    private readonly string? _password;
    private readonly string? _filePath;
    private readonly string? _headerVersion;
    private bool _isWithoutForms;

    private PrivatePdfCopy(byte[] bytes, string? password, string? filePath, PdfProtection? protection, string? headerVersion, string? unlockFailure)
    {
        _bytes = bytes;
        _password = password;
        _filePath = filePath;
        _headerVersion = headerVersion;
        Protection = protection;
        UnlockFailure = unlockFailure;
    }

    /// <summary>Gets the protection of the original when the copy was decrypted; whatever is written from it needs this.</summary>
    public PdfProtection? Protection { get; }

    /// <summary>Gets why an encrypted document could not be decrypted, or <see langword="null"/>.</summary>
    public string? UnlockFailure { get; }

    /// <summary>Gets the password <see cref="Bytes"/> open with: <see langword="null"/> once they were decrypted.</summary>
    public string? Password => _password;

    /// <summary>Gets the bytes of the copy: clear text when it was decrypted, so they must never be written or logged.</summary>
    public byte[] Bytes => _bytes;

    /// <summary>Takes a copy of an open document.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The copy.</returns>
    public static async Task<PrivatePdfCopy> TakeAsync(PdfiumDocumentHandle document, CancellationToken ct)
        => await TakeEncryptedAsync(document, ct).ConfigureAwait(false)
            ?? new PrivatePdfCopy(
                await document.InvokeAsync(d => d.SaveToArray(PdfiumConstants.SaveNoIncremental), ct).ConfigureAwait(false),
                document.Password,
                document.FilePath,
                null,
                null,
                null)
            {
                _isWithoutForms = document.IsWithoutForms,
            };

    /// <summary>Takes a copy of an open document when it is encrypted.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The copy, or <see langword="null"/> when the document is not encrypted.</returns>
    public static async Task<PrivatePdfCopy?> TakeEncryptedAsync(PdfiumDocumentHandle document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        var bytes = await document.InvokeAsync(d => d.IsEncrypted ? PdfiumDocumentHandle.SaveFileBase(d) : null, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        var (copy, failure) = await Task.Run(() => Decrypt(bytes, document.Password, document.FilePath, ct), ct).ConfigureAwait(false);
        if (copy is null)
        {
            // Without the key only PDFium can read the file: its full save writes every object on its own, still encrypted.
            var full = await document.InvokeAsync(d => d.SaveToArray(PdfiumConstants.SaveNoIncremental), ct).ConfigureAwait(false);
            copy = new PrivatePdfCopy(full, document.Password, document.FilePath, null, null, failure);
        }

        copy._isWithoutForms = document.IsWithoutForms;
        return copy;
    }

    /// <summary>Loads the copy into PDFium (PDFium thread only; the caller releases it).</summary>
    /// <returns>The document.</returns>
    public NativeDocument Load()
    {
        using var buffer = NativeMemoryBuffer.FromBytes(_bytes);
        return NativeDocument.Load(buffer, _password, _filePath, _isWithoutForms);
    }

    /// <summary>Encrypts a plain file that was made from pages of this copy, so it is not less protected than the document itself.</summary>
    /// <param name="plain">The plain file bytes.</param>
    /// <param name="ct">A token that stops the work.</param>
    /// <returns>The encrypted file bytes.</returns>
    /// <exception cref="NotSupportedException">The document's key cannot be derived.</exception>
    public byte[] Protect(byte[] plain, CancellationToken ct)
        => Protection is { } protection
            ? PdfPlainCopy.Protect(plain, protection, _headerVersion!, PdfWorkBudget.ForObjects(plain.Length, ct))
            : throw new NotSupportedException($"The PDF is encrypted in a way that cannot be kept for its pages ({UnlockFailure}); nothing was written.");

    /// <summary>Returns the options that write a file made from this copy with the original's protection.</summary>
    /// <param name="redactedText">The removed text to scrub.</param>
    /// <param name="ct">A token that stops the rewrite.</param>
    /// <returns>The options.</returns>
    public PdfSanitizeOptions CreateSanitizeOptions(IReadOnlyList<string> redactedText, CancellationToken ct)
        => new() { Cancellation = ct, RedactedText = redactedText, Password = _password, Protection = Protection, HeaderVersion = _headerVersion };

    private static (PrivatePdfCopy? Copy, string? Failure) Decrypt(byte[] bytes, string? password, string? filePath, CancellationToken ct)
    {
        try
        {
            var reader = PdfFileReader.Open(bytes, password, PdfWorkBudget.ForObjects(bytes.Length, ct));
            return reader.Protection is { } protection
                ? (new PrivatePdfCopy(PdfPlainCopy.Create(reader), null, filePath, protection, reader.HeaderVersion, null), null)
                : (null, reader.UnlockFailure ?? "the file does not declare its encryption");
        }
        catch (InvalidDataException ex)
        {
            return (null, ex.Message);
        }
    }
}
