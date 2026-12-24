namespace PreviewClone.Pdf.Syntax;

/// <summary>Reading of encrypted files (see <see cref="PdfStandardSecurity"/>).</summary>
internal sealed partial class PdfFileReader
{
    /// <summary>The most values an encryption dictionary may hold once everything it refers to is counted (real ones hold about 20).</summary>
    private const int MaxEncryptionValues = 10_000;

    /// <summary>How deep the values of an encryption dictionary may be nested, references included (real ones reach 3).</summary>
    private const int MaxEncryptionDepth = 64;

    /// <summary>The longest file identifier that is hashed (real ones have 16 bytes).</summary>
    private const int MaxFileIdLength = 1 << 16;

    /// <summary>The entries of the encryption dictionary that the standard security handler reads (<c>/CF</c> is read on its own).</summary>
    private static readonly string[] s_handlerEntries =
        ["Filter", "V", "R", "Length", "P", "O", "U", "OE", "UE", "Perms", "EncryptMetadata", "StmF", "StrF", "EFF"];

    /// <summary>The entries of a crypt filter that the standard security handler reads.</summary>
    private static readonly string[] s_cryptFilterEntries = ["CFM", "Length"];

    private bool _unlock;
    private string? _password;
    private int _encryptNumber;
    private int _documentMetadataNumber;

    /// <summary>
    /// Gets what protects the file, once it was unlocked: strings and stream data are then returned in clear text and object
    /// streams are readable. <see langword="null"/> for a plain file and for an encrypted one that could not be unlocked.
    /// </summary>
    public PdfProtection? Protection { get; private set; }

    /// <summary>Gets why an encrypted file could not be unlocked, or <see langword="null"/>.</summary>
    public string? UnlockFailure { get; private set; }

    /// <summary>
    /// Gets a value indicating whether strings and streams can be interpreted: the file is not encrypted, or it was unlocked.
    /// </summary>
    public bool IsReadable => !IsEncrypted || Protection is not null;

    /// <summary>
    /// Opens a file and, when it is encrypted, unlocks it with a password. A file that cannot be unlocked is still opened
    /// structurally (<see cref="IsReadable"/> is <see langword="false"/>, <see cref="UnlockFailure"/> says why).
    /// </summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="password">The user or owner password; <see langword="null"/> for a file that opens without one.</param>
    /// <param name="budget">The budget its objects are loaded with, or <see langword="null"/> for one of its own.</param>
    /// <returns>The reader.</returns>
    /// <exception cref="InvalidDataException">The bytes are not a PDF file.</exception>
    /// <exception cref="NotSupportedException">The file needs far more work than its size allows (<see cref="PdfWorkBudget"/>).</exception>
    public static PdfFileReader Open(byte[] data, string? password, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Open(new PdfFileReader(data, budget) { _unlock = true, _password = password });
    }

    /// <summary>Returns whether an object is the document's own metadata stream (the catalog's <c>/Metadata</c>).</summary>
    /// <param name="number">The object number.</param>
    /// <returns>Whether it is.</returns>
    public bool IsDocumentMetadata(int number) => number > 0 && number == _documentMetadataNumber;

    /// <summary>Returns whether an object is the encryption dictionary (its strings are never encrypted).</summary>
    /// <param name="number">The object number.</param>
    /// <returns>Whether it is.</returns>
    public bool IsEncryptionDictionary(int number) => number > 0 && number == _encryptNumber;

    /// <summary>Gets the number of the document's own metadata stream (the catalog's <c>/Metadata</c>), or 0.</summary>
    public int DocumentMetadataNumber => _documentMetadataNumber > 0 ? _documentMetadataNumber : GetCatalog()?["Metadata"] is PdfReference metadata ? metadata.Number : 0;

    /// <summary>Forgets the password; only the derived key is kept for the reader's lifetime.</summary>
    private void ForgetPassword()
    {
        _unlock = false;
        _password = null;
    }

    private void ResetProtection()
    {
        Protection = null;
        UnlockFailure = null;
        _encryptNumber = 0;
        _documentMetadataNumber = 0;
    }

    /// <summary>Derives the key once the trailer is known, and forgets every object that was read before.</summary>
    private void Unlock()
    {
        ResetProtection();
        if (!IsEncrypted)
        {
            return;
        }

        _encryptNumber = Trailer["Encrypt"] is PdfReference r ? r.Number : 0;
        if (!_unlock)
        {
            return;
        }

        // The strings of the encryption dictionary, and of what it refers to, are read as they are stored.
        var encrypt = Resolve(Trailer["Encrypt"]) as PdfDictionary;
        var fileId = ReadFileId();
        PdfStandardSecurity? security = null;
        PdfDictionary? original = null;
        var failure = "the encryption dictionary is missing or damaged";
        if (encrypt is not null && fileId.All(s => s.Bytes.Length <= MaxFileIdLength) && ReadHandlerEntries(encrypt) is { } entries)
        {
            security = PdfStandardSecurity.TryCreate(entries, fileId.Count > 0 ? fileId[0].Bytes : [], _password, out failure);
            if (security is not null && (original = new ReferenceInliner(this).Copy(encrypt)) is null)
            {
                // A file written with the key needs the whole dictionary, the entries this handler does not know included.
                security = null;
                failure = "the encryption dictionary is damaged: it contains itself or an unreasonable number of values";
            }
        }

        ForgetObjects();
        if (security is null || original is null)
        {
            UnlockFailure = failure;
            return;
        }

        Protection = new PdfProtection(security, original, fileId.Count > 0 ? new PdfArray([.. fileId]) : null);

        // The catalog decides which metadata stream is the document's own; until then nothing else has been loaded.
        _documentMetadataNumber = GetCatalog()?["Metadata"] is PdfReference metadata ? metadata.Number : 0;
        _cache.Remove(_documentMetadataNumber);
    }

    private PdfObject DecryptLoaded(PdfObject value, int number, int generation)
        => Protection is not { } protection || number == _encryptNumber
            ? value
            : protection.Security.Decrypt(value, number, generation, IsDocumentMetadata(number), Resolve, _budget);

    /// <summary>Returns the two strings of the trailer's <c>/ID</c> (fewer when the file has no usable ones).</summary>
    private List<PdfString> ReadFileId()
        => Resolve(Trailer["ID"]) is PdfArray id ? id.Items.Take(2).Select(Resolve).TakeWhile(i => i is PdfString).Cast<PdfString>().ToList() : [];

    /// <summary>
    /// Returns the entries the standard security handler needs, without references. All of them are single values, so nothing
    /// is followed that could lead back to itself.
    /// </summary>
    /// <returns>The entries, or <see langword="null"/> when there are too many crypt filters.</returns>
    private PdfDictionary? ReadHandlerEntries(PdfDictionary encrypt)
    {
        var entries = ReadValues(encrypt, s_handlerEntries);
        if (Resolve(encrypt["CF"]) is PdfDictionary filters)
        {
            if (filters.Count > MaxEncryptionValues)
            {
                return null;
            }

            var copies = new PdfDictionary();
            foreach (var (name, filter) in filters.Entries)
            {
                copies[name] = Resolve(filter) is PdfDictionary dictionary ? ReadValues(dictionary, s_cryptFilterEntries) : PdfNull.Instance;
            }

            entries["CF"] = copies;
        }

        return entries;

        PdfDictionary ReadValues(PdfDictionary source, string[] keys)
        {
            var values = new PdfDictionary();
            foreach (var key in keys)
            {
                if (Resolve(source[key]) is PdfName or PdfNumber or PdfString or PdfBoolean)
                {
                    values[key] = Resolve(source[key]);
                }
            }

            return values;
        }
    }

    /// <summary>
    /// Copies the encryption dictionary with every reference replaced by its target. A file can make that endless (an array
    /// that refers to itself) or huge (arrays that hold each other several times over); then there is no copy.
    /// </summary>
    private sealed class ReferenceInliner(PdfFileReader reader)
    {
        /// <summary>The objects being copied, from the dictionary down to the current value.</summary>
        private readonly HashSet<int> _path = [];
        private int _values;

        /// <summary>Copies the dictionary.</summary>
        /// <returns>The copy, or <see langword="null"/> when the dictionary contains itself or too many values.</returns>
        public PdfDictionary? Copy(PdfDictionary dictionary)
        {
            if (reader._encryptNumber > 0)
            {
                _path.Add(reader._encryptNumber);
            }

            return Copy(dictionary, 0) as PdfDictionary;
        }

        private PdfObject? Copy(PdfObject value, int depth)
        {
            if (++_values > MaxEncryptionValues || depth > MaxEncryptionDepth)
            {
                return null;
            }

            switch (value)
            {
                case PdfReference reference:
                    if (!_path.Add(reference.Number))
                    {
                        return null;
                    }

                    var target = Copy(reader.GetObject(reference.Number) ?? PdfNull.Instance, depth + 1);
                    _path.Remove(reference.Number);
                    return target;
                case PdfArray array:
                    var items = new List<PdfObject>();
                    foreach (var item in array.Items)
                    {
                        if (Copy(item, depth + 1) is not { } copied)
                        {
                            return null;
                        }

                        items.Add(copied);
                    }

                    return new PdfArray(items);
                case PdfDictionary dictionary:
                    var result = new PdfDictionary();
                    foreach (var (key, entry) in dictionary.Entries)
                    {
                        if (Copy(entry, depth + 1) is not { } copied)
                        {
                            return null;
                        }

                        result[key] = copied;
                    }

                    return result;
                case PdfStream:
                    return PdfNull.Instance; // A stream cannot be written inside a dictionary.
                default:
                    return value;
            }
        }
    }
}
