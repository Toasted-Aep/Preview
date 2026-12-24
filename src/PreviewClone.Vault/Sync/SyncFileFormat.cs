using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PreviewClone.Vault.Sync;

/// <summary>
/// The encrypted sync file <c>PreviewClone.signatures.vault</c> (M3-DESIGN §7). Layout (little endian):
/// <code>
/// offset size
///   0     8  magic "PCSIGVLT"
///   8     2  format version (1)
///  10     1  KDF id (1 = PBKDF2-HMAC-SHA256)
///  11     1  reserved (0)
///  12     4  PBKDF2 iterations (600 000 by default)
///  16    16  random salt (fixed for the life of the sync file)
///  32    12  random AES-GCM nonce (new for every write)
///  44    16  key check = HMAC-SHA256(checkKey, salt)[0..16] (tells a wrong passphrase from a damaged file)
///  60     n  AES-256-GCM ciphertext of the UTF-8 JSON payload
/// 60+n   16  GCM tag
/// </code>
/// The 60 header bytes are the GCM associated data, so any change to them is detected. The PBKDF2 output is a master key;
/// the encryption key and the key-check key are HKDF-SHA256 expansions of it with distinct labels.
/// </summary>
internal static class SyncFileFormat
{
    /// <summary>The header size in bytes.</summary>
    public const int HeaderSize = 60;

    /// <summary>The GCM tag size.</summary>
    public const int TagSize = 16;

    /// <summary>The nonce size.</summary>
    public const int NonceSize = 12;

    /// <summary>The salt size.</summary>
    public const int SaltSize = 16;

    /// <summary>The master/encryption key size (AES-256).</summary>
    public const int KeySize = 32;

    /// <summary>The supported format version.</summary>
    public const ushort Version = 1;

    /// <summary>The KDF id of PBKDF2-HMAC-SHA256.</summary>
    public const byte KdfPbkdf2Sha256 = 1;

    /// <summary>The largest iteration count accepted from a header (bounds the work an untrusted file can cause).</summary>
    public const int MaximumIterations = 10_000_000;

    private const int KeyCheckSize = 16;
    private static readonly byte[] EncryptionLabel = Encoding.ASCII.GetBytes("PreviewClone signature vault v1 encryption");
    private static readonly byte[] KeyCheckLabel = Encoding.ASCII.GetBytes("PreviewClone signature vault v1 key check");

    /// <summary>Gets the magic bytes.</summary>
    public static ReadOnlySpan<byte> Magic => "PCSIGVLT"u8;

    /// <summary>Parses the header of a sync file.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="header">The header when valid.</param>
    /// <param name="error">Why the file is not a usable sync file.</param>
    /// <returns><see langword="true"/> when the header is valid.</returns>
    public static bool TryReadHeader(ReadOnlySpan<byte> file, out SyncFileHeader? header, out string? error)
    {
        header = null;
        if (file.Length < HeaderSize + TagSize || !file[..8].SequenceEqual(Magic))
        {
            error = "The sync folder contains a file that is not a Preview Clone signature vault.";
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(file[8..]);
        if (version != Version || file[10] != KdfPbkdf2Sha256)
        {
            error = "The signature sync file was written by a newer version of Preview Clone.";
            return false;
        }

        var iterations = BinaryPrimitives.ReadInt32LittleEndian(file[12..]);
        if (iterations is <= 0 or > MaximumIterations)
        {
            error = "The signature sync file has an invalid header.";
            return false;
        }

        header = new SyncFileHeader(iterations, file.Slice(16, SaltSize).ToArray(), file.Slice(32, NonceSize).ToArray(), file.Slice(44, KeyCheckSize).ToArray());
        error = null;
        return true;
    }

    /// <summary>Derives the master key from a passphrase (PBKDF2-HMAC-SHA256).</summary>
    /// <param name="passphrase">The passphrase.</param>
    /// <param name="salt">The salt.</param>
    /// <param name="iterations">The iteration count.</param>
    /// <returns>The 32-byte master key.</returns>
    public static byte[] DeriveMasterKey(string passphrase, ReadOnlySpan<byte> salt, int iterations)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        return Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, iterations, HashAlgorithmName.SHA256, KeySize);
    }

    /// <summary>Returns the key check value for a master key and salt.</summary>
    /// <param name="masterKey">The master key.</param>
    /// <param name="salt">The salt.</param>
    /// <returns>The 16-byte key check.</returns>
    public static byte[] ComputeKeyCheck(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> salt)
    {
        Span<byte> checkKey = stackalloc byte[KeySize];
        Span<byte> mac = stackalloc byte[32];
        try
        {
            HKDF.Expand(HashAlgorithmName.SHA256, masterKey, checkKey, KeyCheckLabel);
            HMACSHA256.HashData(checkKey, salt, mac);
            return mac[..KeyCheckSize].ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(checkKey);
        }
    }

    /// <summary>Returns <see langword="true"/> when the master key matches the header's key check.</summary>
    /// <param name="header">The header.</param>
    /// <param name="masterKey">The master key.</param>
    /// <returns>Whether the key is right.</returns>
    public static bool KeyMatches(SyncFileHeader header, ReadOnlySpan<byte> masterKey)
        => CryptographicOperations.FixedTimeEquals(ComputeKeyCheck(masterKey, header.Salt), header.KeyCheck);

    /// <summary>Encrypts a payload into a complete sync file with a fresh random nonce.</summary>
    /// <param name="plaintext">The payload.</param>
    /// <param name="masterKey">The master key.</param>
    /// <param name="salt">The salt recorded in the header.</param>
    /// <param name="iterations">The iteration count recorded in the header.</param>
    /// <returns>The file bytes.</returns>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> salt, int iterations)
    {
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException("The salt must be 16 bytes.", nameof(salt));
        }

        var file = new byte[HeaderSize + plaintext.Length + TagSize];
        Magic.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), Version);
        file[10] = KdfPbkdf2Sha256;
        file[11] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12), iterations);
        salt.CopyTo(file.AsSpan(16));
        RandomNumberGenerator.Fill(file.AsSpan(32, NonceSize));
        ComputeKeyCheck(masterKey, salt).CopyTo(file.AsSpan(44));

        Span<byte> key = stackalloc byte[KeySize];
        try
        {
            HKDF.Expand(HashAlgorithmName.SHA256, masterKey, key, EncryptionLabel);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(
                file.AsSpan(32, NonceSize),
                plaintext,
                file.AsSpan(HeaderSize, plaintext.Length),
                file.AsSpan(HeaderSize + plaintext.Length, TagSize),
                file.AsSpan(0, HeaderSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return file;
    }

    /// <summary>Decrypts a sync file.</summary>
    /// <param name="file">The file bytes (header already validated).</param>
    /// <param name="masterKey">The master key.</param>
    /// <returns>The payload (callers should zero it when done).</returns>
    /// <exception cref="AuthenticationTagMismatchException">The file was modified or damaged, or the key is wrong.</exception>
    public static byte[] Decrypt(ReadOnlySpan<byte> file, ReadOnlySpan<byte> masterKey)
    {
        if (file.Length < HeaderSize + TagSize)
        {
            throw new CryptographicException("The sync file is truncated.");
        }

        var length = file.Length - HeaderSize - TagSize;
        var plaintext = new byte[length];
        Span<byte> key = stackalloc byte[KeySize];
        try
        {
            HKDF.Expand(HashAlgorithmName.SHA256, masterKey, key, EncryptionLabel);
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(file.Slice(32, NonceSize), file.Slice(HeaderSize, length), file.Slice(HeaderSize + length, TagSize), plaintext, file[..HeaderSize]);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}

/// <summary>A parsed sync file header.</summary>
/// <param name="Iterations">The PBKDF2 iteration count.</param>
/// <param name="Salt">The PBKDF2 salt.</param>
/// <param name="Nonce">The GCM nonce of this write.</param>
/// <param name="KeyCheck">The key check value.</param>
internal sealed record SyncFileHeader(int Iterations, byte[] Salt, byte[] Nonce, byte[] KeyCheck);
