using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Remembers, in memory and for this run of the program only, the passwords of the documents pages were extracted from.
/// Extracted pages of an encrypted document stay encrypted, so pages dragged from one window into another could not be
/// inserted without asking for a password the user has already given for the same key.
/// </summary>
/// <remarks>Entries are found by the password entries of the encryption dictionary, so a password is only ever tried on a
/// file that is protected with the very key it belongs to.</remarks>
internal sealed class ExtractedPagePasswords
{
    private const int MaxEntries = 32;

    private readonly Lock _gate = new();
    private readonly List<(string Fingerprint, string Password)> _entries = [];

    /// <summary>Remembers the password of a document whose pages were extracted.</summary>
    /// <param name="protection">The document's protection.</param>
    /// <param name="password">The password it was opened with (nothing to remember when it opened without one).</param>
    public void Remember(PdfProtection protection, string? password)
    {
        ArgumentNullException.ThrowIfNull(protection);
        if (string.IsNullOrEmpty(password) || PdfProtection.Fingerprint(protection.EncryptDictionary) is not { } fingerprint)
        {
            return;
        }

        lock (_gate)
        {
            _entries.RemoveAll(e => e.Fingerprint == fingerprint);
            if (_entries.Count == MaxEntries)
            {
                _entries.RemoveAt(0);
            }

            _entries.Add((fingerprint, password));
        }
    }

    /// <summary>Finds the password of a file that was made from the pages of a document opened before.</summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>The password, or <see langword="null"/>.</returns>
    public string? Find(NativeMemoryBuffer file)
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return null;
            }
        }

        if (ReadFingerprint(file.ToArray()) is not { } fingerprint)
        {
            return null;
        }

        lock (_gate)
        {
            return _entries.Find(e => e.Fingerprint == fingerprint).Password;
        }
    }

    private static string? ReadFingerprint(byte[] file)
    {
        try
        {
            var reader = PdfFileReader.Open(file);
            return reader.ResolveDictionary(reader.Trailer["Encrypt"]) is { } dictionary
                ? PdfProtection.Fingerprint(new PdfDictionary { ["O"] = reader.Resolve(dictionary["O"]), ["U"] = reader.Resolve(dictionary["U"]) })
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }
}
