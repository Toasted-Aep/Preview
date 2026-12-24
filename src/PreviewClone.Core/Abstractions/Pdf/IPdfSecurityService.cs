using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// AES-256 encryption, decryption and linearization (QPDF-backed; optional). When <see cref="IsAvailable"/> is
/// <see langword="false"/> every operation throws <see cref="NotSupportedException"/> with
/// <see cref="UnavailableReason"/>.
/// </summary>
public interface IPdfSecurityService
{
    /// <summary>Gets a value indicating whether the native backend is loaded.</summary>
    bool IsAvailable { get; }

    /// <summary>Gets an actionable explanation when <see cref="IsAvailable"/> is <see langword="false"/>.</summary>
    string? UnavailableReason { get; }

    /// <summary>Encrypts a PDF with AES-256.</summary>
    /// <param name="inputPath">The source PDF.</param>
    /// <param name="outputPath">The encrypted output.</param>
    /// <param name="options">Passwords and permissions.</param>
    /// <param name="currentPassword">The source's password, if it is already encrypted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task EncryptAsync(string inputPath, string outputPath, PdfEncryptionOptions options, string? currentPassword = null, CancellationToken ct = default);

    /// <summary>Removes encryption from a PDF.</summary>
    /// <param name="inputPath">The encrypted PDF.</param>
    /// <param name="outputPath">The decrypted output.</param>
    /// <param name="password">The open or owner password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task DecryptAsync(string inputPath, string outputPath, string password, CancellationToken ct = default);

    /// <summary>Linearizes a PDF (fast web view).</summary>
    /// <param name="inputPath">The source PDF.</param>
    /// <param name="outputPath">The linearized output.</param>
    /// <param name="password">The source's password, if encrypted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task LinearizeAsync(string inputPath, string outputPath, string? password = null, CancellationToken ct = default);
}
