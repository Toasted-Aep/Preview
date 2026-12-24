using System.Security.Cryptography;
using PreviewClone.Vault.Security;

namespace PreviewClone.Vault.Storage;

/// <summary>Reads and atomically writes DPAPI(CurrentUser)-protected files.</summary>
internal static class ProtectedFile
{
    /// <summary>Reads and decrypts a protected file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="entropy">The purpose entropy.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The plaintext, or <see langword="null"/> when the file does not exist.</returns>
    /// <exception cref="CryptographicException">The file is damaged or belongs to another user.</exception>
    public static async Task<byte[]?> ReadAsync(string path, byte[] entropy, CancellationToken ct = default)
    {
        var blob = await AtomicFile.TryReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return blob is null ? null : Dpapi.Unprotect(blob, entropy);
    }

    /// <summary>Encrypts and atomically writes a protected file; the plaintext buffer is zeroed afterwards.</summary>
    /// <param name="path">The file.</param>
    /// <param name="plaintext">The plaintext (cleared by this method).</param>
    /// <param name="entropy">The purpose entropy.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is in place.</returns>
    public static async Task WriteAsync(string path, byte[] plaintext, byte[] entropy, CancellationToken ct = default)
    {
        byte[] blob;
        try
        {
            blob = Dpapi.Protect(plaintext, entropy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        await AtomicFile.WriteAllBytesAsync(path, blob, ct).ConfigureAwait(false);
    }
}
