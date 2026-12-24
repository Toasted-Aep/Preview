using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>How a string or stream of an encrypted PDF is encrypted (the <c>/CFM</c> of a crypt filter).</summary>
internal enum PdfCryptMethod
{
    /// <summary>Not encrypted (the <c>Identity</c> crypt filter).</summary>
    None,

    /// <summary>RC4 with a per-object key (only for files that already use it).</summary>
    Rc4,

    /// <summary>AES-128 in CBC mode with a per-object key (<c>AESV2</c>).</summary>
    AesV2,

    /// <summary>AES-256 in CBC mode with the file key (<c>AESV3</c>).</summary>
    AesV3,
}

/// <summary>
/// The standard security handler (ISO 32000-1 §7.6, ISO 32000-2 §7.6): derives the file encryption key from the user
/// <em>or</em> the owner password and decrypts and encrypts the strings and streams of single objects with it. Supported are
/// <c>/V</c> 1, 2, 4 and 5 with <c>/R</c> 2 to 6, i.e. RC4 with 40 to 128 bits, AES-128 and AES-256, crypt filters
/// (<c>/StmF</c>, <c>/StrF</c>, <c>/EFF</c>, <c>Identity</c> and per-stream <c>/Crypt</c> filters) and
/// <c>/EncryptMetadata</c>.
/// </summary>
/// <remarks>
/// Because the same key encrypts again, a rewritten file keeps the original <c>/Encrypt</c> dictionary and <c>/ID</c>: both
/// passwords and all permissions stay exactly as they were, although only one password is known. The key only lives in
/// memory; it is never logged or written.
/// </remarks>
internal sealed class PdfStandardSecurity
{
    /// <summary>The largest XMP packet that is inspected (they have some kilobytes).</summary>
    public const int MaxMetadataBytes = 32 * 1024 * 1024;

    private const int AesBlock = 16;

    /// <summary>The padding string of algorithm 2 (ISO 32000-1 §7.6.3.3).</summary>
    private static readonly byte[] s_passwordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private readonly byte[] _key;
    private readonly Dictionary<string, PdfCryptMethod> _filters;
    private readonly PdfCryptMethod _strings;
    private readonly PdfCryptMethod _streams;
    private readonly PdfCryptMethod _embeddedFiles;
    private readonly HashSet<int> _openMetadata = [];
    private bool _leavesAllMetadataOpen;

    private PdfStandardSecurity(byte[] key, bool encryptMetadata, Dictionary<string, PdfCryptMethod> filters, PdfCryptMethod strings, PdfCryptMethod streams, PdfCryptMethod embeddedFiles)
    {
        _key = key;
        EncryptsMetadata = encryptMetadata;
        _filters = filters;
        _strings = strings;
        _streams = streams;
        _embeddedFiles = embeddedFiles;
    }

    /// <summary>Gets a value indicating whether the document-level metadata stream is encrypted (<c>/EncryptMetadata</c>).</summary>
    public bool EncryptsMetadata { get; }

    /// <summary>
    /// Gets the numbers of the metadata streams that were read so far and are stored in clear text. When
    /// <see cref="EncryptsMetadata"/> is set, another program (or PDFium) damaged the file: anybody can read them.
    /// </summary>
    public IReadOnlySet<int> OpenMetadata => _openMetadata;

    /// <summary>Gets a value indicating whether embedded files are protected in another way than all other streams (<c>/EFF</c>).</summary>
    public bool HasOwnEmbeddedFileMethod => _embeddedFiles != _streams;

    /// <summary>Derives the file key.</summary>
    /// <param name="encrypt">The encryption dictionary with every indirect value resolved.</param>
    /// <param name="fileId">The first element of the trailer's <c>/ID</c> (empty when the file has none).</param>
    /// <param name="password">The user or owner password; <see langword="null"/> stands for the empty user password.</param>
    /// <param name="failure">Why the key could not be derived.</param>
    /// <returns>The handler, or <see langword="null"/>.</returns>
    public static PdfStandardSecurity? TryCreate(PdfDictionary encrypt, byte[] fileId, string? password, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(encrypt);
        ArgumentNullException.ThrowIfNull(fileId);
        if (encrypt.GetName("Filter") is not "Standard")
        {
            failure = $"the security handler '{encrypt.GetName("Filter") ?? "unknown"}' is not supported";
            return null;
        }

        var version = Integer(encrypt, "V", 0);
        var revision = Integer(encrypt, "R", 0);
        if (!((version is 1 or 2 && revision is 2 or 3) || (version == 4 && revision == 4) || (version == 5 && revision is 5 or 6)))
        {
            failure = $"the encryption version {version} (revision {revision}) is not supported";
            return null;
        }

        var filters = new Dictionary<string, PdfCryptMethod>(StringComparer.Ordinal) { ["Identity"] = PdfCryptMethod.None };
        PdfCryptMethod strings, streams, embedded;
        if (version < 4)
        {
            strings = streams = embedded = PdfCryptMethod.Rc4;
        }
        else
        {
            foreach (var (name, value) in (encrypt["CF"] as PdfDictionary)?.Entries ?? [])
            {
                if (name != "Identity")
                {
                    PdfCryptMethod? method = (value as PdfDictionary)?.GetName("CFM") switch
                    {
                        "V2" when version == 4 => PdfCryptMethod.Rc4,
                        "AESV2" when version == 4 => PdfCryptMethod.AesV2,
                        "AESV3" when version == 5 => PdfCryptMethod.AesV3,
                        _ => null,
                    };
                    if (method is null)
                    {
                        failure = $"the crypt filter '{name}' uses a method that is not supported";
                        return null;
                    }

                    filters[name] = method.Value;
                }
            }

            if (!TryFilter("StmF", PdfCryptMethod.None, out streams) || !TryFilter("StrF", PdfCryptMethod.None, out strings) || !TryFilter("EFF", streams, out embedded))
            {
                failure = "a crypt filter named by the encryption dictionary is missing";
                return null;
            }
        }

        // /EncryptMetadata only has a meaning from version 4 on.
        var encryptMetadata = version < 4 || encrypt["EncryptMetadata"] is not PdfBoolean { Value: false };
        var key = revision >= 5
            ? DeriveKeyR5(encrypt, revision, password ?? string.Empty)
            : DeriveKeyR2(encrypt, version, revision, fileId, password ?? string.Empty, encryptMetadata);
        if (key is null)
        {
            failure = "the password does not match the encryption dictionary";
            return null;
        }

        failure = null;
        return new PdfStandardSecurity(key, encryptMetadata, filters, strings, streams, embedded);

        bool TryFilter(string entry, PdfCryptMethod fallback, out PdfCryptMethod method)
        {
            method = fallback;
            return encrypt.GetName(entry) is not { } name || filters.TryGetValue(name, out method);
        }
    }

    /// <summary>Returns a decrypted copy of an indirect object as it is stored in the file.</summary>
    /// <param name="value">The object as parsed.</param>
    /// <param name="number">The object number.</param>
    /// <param name="generation">The generation number.</param>
    /// <param name="isDocumentMetadata">Whether this is the catalog's <c>/Metadata</c> stream.</param>
    /// <param name="resolve">Resolves indirect <c>/Filter</c> and <c>/DecodeParms</c> values.</param>
    /// <param name="budget">The budget a doubtful metadata packet is inspected with, or <see langword="null"/>.</param>
    /// <returns>The object with plain strings and stream data (a <c>/Crypt</c> filter stays in the dictionary).</returns>
    public PdfObject Decrypt(PdfObject value, int number, int generation, bool isDocumentMetadata = false, Func<PdfObject?, PdfObject?>? resolve = null, PdfWorkBudget? budget = null)
        => new Pass(this, number, generation, Encrypt: false, resolve, budget).Transform(value, isDocumentMetadata);

    /// <summary>Returns an encrypted copy of an indirect object, ready to be written under the given number.</summary>
    /// <param name="value">The plain object.</param>
    /// <param name="number">The object number it is written under.</param>
    /// <param name="generation">The generation number it is written under.</param>
    /// <param name="isDocumentMetadata">Whether this is the catalog's <c>/Metadata</c> stream.</param>
    /// <param name="resolve">Resolves indirect <c>/Filter</c> and <c>/DecodeParms</c> values.</param>
    /// <returns>The object with encrypted strings and stream data; AES uses a fresh random IV for each of them.</returns>
    public PdfObject Encrypt(PdfObject value, int number, int generation, bool isDocumentMetadata = false, Func<PdfObject?, PdfObject?>? resolve = null)
        => new Pass(this, number, generation, Encrypt: true, resolve, null).Transform(value, isDocumentMetadata);

    /// <summary>
    /// Returns an object as PDFium holds it in memory, read from what PDFium wrote for it: PDFium leaves XMP packets in clear
    /// text and encrypts every other stream with the default method, whatever the file says about it.
    /// </summary>
    /// <param name="value">The object as it is stored in the file PDFium wrote.</param>
    /// <param name="number">The object number (PDFium writes generation 0).</param>
    /// <returns>The plain object.</returns>
    public PdfObject ReadWrittenByPdfium(PdfObject value, int number)
    {
        var pass = new Pass(this, number, 0, Encrypt: false, null, null);
        return value is PdfStream stream
            ? new PdfStream((PdfDictionary)pass.Transform(stream.Dictionary), IsPdfiumMetadata(stream.Dictionary) ? stream.RawData : pass.Apply(_streams, stream.RawData))
            : pass.Transform(value);
    }

    /// <summary>Returns whether PDFium takes a stream for an XMP packet, which it writes without encryption.</summary>
    /// <param name="stream">The stream dictionary.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsPdfiumMetadata(PdfDictionary stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.GetName("Type") == "Metadata" && stream.GetName("Subtype") == "XML";
    }

    /// <summary>Returns whether a stream is protected through a crypt filter of its own (<c>/Crypt</c>).</summary>
    /// <param name="stream">The stream dictionary.</param>
    /// <param name="resolve">Resolves indirect <c>/Filter</c> values.</param>
    /// <returns>Whether it is.</returns>
    public static bool HasOwnCryptFilter(PdfDictionary stream, Func<PdfObject?, PdfObject?>? resolve)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return CryptFilterName(stream, resolve) is not null;
    }

    /// <summary>Returns a stream dictionary without its own crypt filter, so the default protection of a file applies.</summary>
    /// <param name="dictionary">The stream dictionary.</param>
    /// <param name="resolve">Resolves indirect <c>/Filter</c> and <c>/DecodeParms</c> values.</param>
    /// <returns>The dictionary.</returns>
    public static PdfDictionary WithoutCryptFilter(PdfDictionary dictionary, Func<PdfObject?, PdfObject?> resolve)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        ArgumentNullException.ThrowIfNull(resolve);
        var filters = ToList(resolve(dictionary["Filter"]));
        var parameters = ToList(resolve(dictionary["DecodeParms"] ?? dictionary["DP"]));
        var kept = Enumerable.Range(0, filters.Count).Where(i => resolve(filters[i]) is not PdfName { Value: "Crypt" }).ToList();
        var result = new PdfDictionary();
        foreach (var (key, value) in dictionary.Entries)
        {
            if (key is not ("Filter" or "DecodeParms" or "DP"))
            {
                result[key] = value;
            }
        }

        if (kept.Count > 0)
        {
            result["Filter"] = new PdfArray([.. kept.Select(i => filters[i])]);
            var rest = kept.Select(i => i < parameters.Count ? parameters[i] : PdfNull.Instance).ToList();
            if (rest.Exists(p => p is not PdfNull))
            {
                result["DecodeParms"] = new PdfArray(rest);
            }
        }

        return result;

        static List<PdfObject> ToList(PdfObject? value) => value switch
        {
            null or PdfNull => [],
            PdfArray array => array.Items,
            _ => [value],
        };
    }

    /// <summary>Returns whether an XMP packet looks like XML once its filters are removed.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolve">Resolves indirect references in the stream dictionary.</param>
    /// <returns>Whether it does.</returns>
    internal static bool LooksLikeXml(PdfStream stream, Func<PdfObject?, PdfObject?>? resolve = null)
    {
        // Whatever the packet inflates to, only its beginning is looked at.
        if (PdfFilters.DecodeStart(stream, resolve, 64) is not { } data)
        {
            return false;
        }

        // UTF-8 or UTF-16 with or without a byte order mark: the first characters are white space and "<".
        foreach (var b in data.AsSpan(0, Math.Min(data.Length, 64)))
        {
            if (b == (byte)'<')
            {
                return true;
            }

            if (b is not (0 or 9 or 10 or 13 or 32 or 0xEF or 0xBB or 0xBF or 0xFE or 0xFF))
            {
                return false;
            }
        }

        return data.Length == 0;
    }

    /// <summary>Returns whether a dictionary is a signature or a time stamp, whose <c>/Contents</c> is never encrypted.</summary>
    /// <param name="dictionary">The dictionary.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsSignature(PdfDictionary dictionary)
        => dictionary.GetName("Type") is "Sig" or "DocTimeStamp" || dictionary.ContainsKey("ByteRange");

    private PdfCryptMethod MethodFor(PdfDictionary stream, bool isDocumentMetadata, Func<PdfObject?, PdfObject?>? resolve)
    {
        if (CryptFilterName(stream, resolve) is { } name)
        {
            // A name the dictionary does not define: the default filter is the best guess, applied both ways.
            return _filters.TryGetValue(name, out var method) ? method : _streams;
        }

        if (!EncryptsMetadata && (isDocumentMetadata || (_leavesAllMetadataOpen && stream.GetName("Type") == "Metadata")))
        {
            return PdfCryptMethod.None;
        }

        return stream.GetName("Type") == "EmbeddedFile" ? _embeddedFiles : _streams;
    }

    /// <summary>Returns the crypt filter a stream names through its own <c>/Crypt</c> filter, or <see langword="null"/>.</summary>
    private static string? CryptFilterName(PdfDictionary stream, Func<PdfObject?, PdfObject?>? resolve)
    {
        var parameters = Follow(stream["DecodeParms"] ?? stream["DP"]);
        switch (Follow(stream["Filter"]))
        {
            case PdfName { Value: "Crypt" }:
                return (Follow(parameters is PdfArray { Count: > 0 } a ? a[0] : parameters) as PdfDictionary)?.GetName("Name") ?? "Identity";
            case PdfArray filters:
                var index = filters.Items.FindIndex(f => Follow(f) is PdfName { Value: "Crypt" });
                return index < 0
                    ? null
                    : (Follow(parameters is PdfArray list && index < list.Count ? list[index] : filters.Count == 1 ? parameters : null) as PdfDictionary)?.GetName("Name") ?? "Identity";
            default:
                return null;
        }

        PdfObject? Follow(PdfObject? value) => value is PdfReference ? resolve?.Invoke(value) : value;
    }

    /// <summary>Algorithm 1: the key of one object (RC4 and AES-128).</summary>
    private byte[] ObjectKey(int number, int generation, bool aes)
    {
        Span<byte> input = stackalloc byte[_key.Length + 9];
        _key.CopyTo(input);
        var p = _key.Length;
        input[p++] = (byte)number;
        input[p++] = (byte)(number >> 8);
        input[p++] = (byte)(number >> 16);
        input[p++] = (byte)generation;
        input[p++] = (byte)(generation >> 8);
        if (aes)
        {
            "sAlT"u8.CopyTo(input[p..]);
            p += 4;
        }

        return MD5.HashData(input[..p])[..Math.Min(_key.Length + 5, 16)];
    }

    private static byte[] EncryptAes(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var result = new byte[AesBlock + aes.GetCiphertextLengthCbc(data.Length, PaddingMode.PKCS7)];
        var iv = result.AsSpan(0, AesBlock);
        RandomNumberGenerator.Fill(iv);
        aes.EncryptCbc(data, iv, result.AsSpan(AesBlock), PaddingMode.PKCS7);
        return result;
    }

    /// <summary>
    /// Decrypts IV + AES-CBC data the way readers do: incomplete trailing blocks are ignored and invalid padding is kept as
    /// data, so nothing a reader would show is hidden from the redaction.
    /// </summary>
    private static byte[] DecryptAes(byte[] key, byte[] data)
    {
        var length = (data.Length - AesBlock) / AesBlock * AesBlock;
        if (length <= 0)
        {
            return [];
        }

        using var aes = Aes.Create();
        aes.Key = key;
        var plain = aes.DecryptCbc(data.AsSpan(AesBlock, length), data.AsSpan(0, AesBlock), PaddingMode.None);
        var padding = plain[^1];
        return padding is >= 1 and <= AesBlock ? plain[..^padding] : plain;
    }

    /// <summary>One direction over one indirect object.</summary>
    private readonly record struct Pass(PdfStandardSecurity Owner, int Number, int Generation, bool Encrypt, Func<PdfObject?, PdfObject?>? Resolve, PdfWorkBudget? Budget)
    {
        public PdfObject Transform(PdfObject value, bool isDocumentMetadata = false)
        {
            switch (value)
            {
                case PdfString text:
                    return Owner._strings == PdfCryptMethod.None ? text : new PdfString(Apply(Owner._strings, text.Bytes), text.WasHex);
                case PdfArray array:
                    {
                        var items = new List<PdfObject>(array.Count);
                        foreach (var item in array.Items)
                        {
                            items.Add(Transform(item));
                        }

                        return new PdfArray(items);
                    }

                case PdfDictionary dictionary:
                    return TransformDictionary(dictionary);
                case PdfStream { Dictionary: var d } stream:
                    {
                        if (PdfFileReader.IsCrossReferenceStream(d))
                        {
                            return stream; // Cross-reference streams are never encrypted, nor are the strings of their dictionary.
                        }

                        var transformed = TransformDictionary(d);
                        var method = Owner.MethodFor(d, isDocumentMetadata, Resolve);
                        return !Encrypt && (isDocumentMetadata || d.GetName("Type") == "Metadata")
                            ? DecryptMetadata(stream, transformed, method, isDocumentMetadata)
                            : new PdfStream(transformed, Apply(method, stream.RawData));
                    }

                default:
                    return value;
            }
        }

        private PdfDictionary TransformDictionary(PdfDictionary dictionary)
        {
            var result = new PdfDictionary();
            var signature = dictionary.ContainsKey("Contents") && IsSignature(dictionary);
            foreach (var (key, entry) in dictionary.Entries)
            {
                // The signature value itself is never encrypted (ISO 32000-2 §7.6.2).
                result[key] = signature && key == "Contents" ? entry : Transform(entry);
            }

            return result;
        }

        /// <summary>
        /// Reads a metadata stream. Writers disagree about files that leave their metadata open: some encrypt the packets of
        /// pages and images all the same. And PDFium stores packets in clear text in files that encrypt them, or encrypts the
        /// ones that are open. The variant that is an XML packet wins, so its content is never garbled or lost here.
        /// </summary>
        private PdfStream DecryptMetadata(PdfStream stream, PdfDictionary dictionary, PdfCryptMethod declared, bool isDocumentMetadata)
        {
            var open = new PdfStream(dictionary, stream.RawData);
            var decrypted = new PdfStream(dictionary, Apply(declared == PdfCryptMethod.None ? Owner._streams : declared, stream.RawData));
            var isOpen = declared == PdfCryptMethod.None;
            var (expected, other) = isOpen ? (open, decrypted) : (decrypted, open);

            // Garbled data begins with "<" once in about 250 files, so only a packet that can be read as a whole is believed.
            if (LooksLikeXml(other, Resolve) && Quality(other) > Quality(expected))
            {
                (expected, isOpen) = (other, !isOpen);
            }

            if (isOpen && Owner._streams != PdfCryptMethod.None && !HasOwnCryptFilter(dictionary, Resolve))
            {
                Owner._openMetadata.Add(Number);
                Owner._leavesAllMetadataOpen |= !isDocumentMetadata;
            }

            return expected;
        }

        /// <summary>Returns 2 for a well-formed packet, 1 for one with mistakes that still can be recognised, otherwise 0.</summary>
        private int Quality(PdfStream packet)
            => PdfFilters.Decode(packet, Resolve, Budget, MaxMetadataBytes) is not { } data ? 0
                : XmlText.TryRead(data, Budget) is not null ? 2
                : XmlText.HasPacketMarks(data) ? 1
                : 0;

        public byte[] Apply(PdfCryptMethod method, byte[] data)
        {
            switch (method)
            {
                case PdfCryptMethod.Rc4:
                    return Rc4(Owner.ObjectKey(Number, Generation, aes: false), data);
                case PdfCryptMethod.AesV2:
                    var key = Owner.ObjectKey(Number, Generation, aes: true);
                    return Encrypt ? EncryptAes(key, data) : DecryptAes(key, data);
                case PdfCryptMethod.AesV3:
                    return Encrypt ? EncryptAes(Owner._key, data) : DecryptAes(Owner._key, data);
                default:
                    return data;
            }
        }
    }

    // ------------------------------------------------------------------ key derivation, revisions 2 to 4

    private static byte[]? DeriveKeyR2(PdfDictionary encrypt, int version, int revision, byte[] fileId, string password, bool encryptMetadata)
    {
        if (encrypt["O"] is not PdfString { Bytes: { Length: >= 32 } o } || encrypt["U"] is not PdfString { Bytes: { Length: >= 32 } u })
        {
            return null;
        }

        o = o[..32];
        u = u[..32];
        var permissions = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(permissions, unchecked((uint)Integer64(encrypt, "P", 0)));
        foreach (var length in KeyLengths(encrypt, version, revision))
        {
            foreach (var bytes in LegacyPasswords(password))
            {
                if (UserKey(Pad(bytes), length) is { } key)
                {
                    return key;
                }

                // Algorithm 7: the owner password decrypts /O to the padded user password.
                var ownerKey = MD5.HashData(Pad(bytes));
                for (var i = 0; revision >= 3 && i < 50; i++)
                {
                    ownerKey = MD5.HashData(ownerKey); // Algorithm 3 feeds back the whole digest, unlike algorithm 2.
                }

                ownerKey = ownerKey[..length];
                var padded = o;
                for (var i = revision >= 3 ? 19 : 0; i >= 0; i--)
                {
                    padded = Rc4(Xor(ownerKey, (byte)i), padded);
                }

                if (UserKey(padded, length) is { } fromOwner)
                {
                    return fromOwner;
                }
            }
        }

        return null;

        // Algorithm 2 (the key) followed by algorithm 4 or 5 (the check against /U).
        byte[]? UserKey(byte[] padded, int length)
        {
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            md5.AppendData(padded);
            md5.AppendData(o);
            md5.AppendData(permissions);
            md5.AppendData(fileId);
            if (revision >= 4 && !encryptMetadata)
            {
                md5.AppendData([0xFF, 0xFF, 0xFF, 0xFF]);
            }

            var key = md5.GetHashAndReset();
            for (var i = 0; revision >= 3 && i < 50; i++)
            {
                key = MD5.HashData(key.AsSpan(0, length));
            }

            key = key[..length];
            if (revision == 2)
            {
                return CryptographicOperations.FixedTimeEquals(Rc4(key, s_passwordPadding), u) ? key : null;
            }

            byte[] input = [.. s_passwordPadding, .. fileId];
            var check = MD5.HashData(input);
            for (var i = 0; i <= 19; i++)
            {
                check = Rc4(Xor(key, (byte)i), check);
            }

            return CryptographicOperations.FixedTimeEquals(check, u.AsSpan(0, 16)) ? key : null;
        }
    }

    /// <summary>
    /// The key lengths to try, the declared one first. Writers disagree about where version 4 keeps it (bits or bytes, in the
    /// dictionary or in the crypt filter); the check against <c>/U</c> proves the right one.
    /// </summary>
    private static IEnumerable<int> KeyLengths(PdfDictionary encrypt, int version, int revision)
    {
        if (version == 1 || revision == 2)
        {
            return version == 1 ? [5] : new[] { Clamp(Integer(encrypt, "Length", 40)), 5 }.Distinct();
        }

        var candidates = new List<int>();
        if (version == 4)
        {
            candidates.Add(16);
            foreach (var (_, value) in (encrypt["CF"] as PdfDictionary)?.Entries ?? [])
            {
                if (value is PdfDictionary filter && Integer(filter, "Length", 0) is > 0 and var filterLength)
                {
                    candidates.Add(Clamp(filterLength < 40 ? filterLength * 8 : filterLength));
                }
            }
        }

        candidates.Add(Clamp(Integer(encrypt, "Length", 40)));
        candidates.Add(16);
        candidates.Add(5);
        return candidates.Distinct();

        static int Clamp(int bits) => Math.Clamp(bits / 8, 5, 16);
    }

    /// <summary>The byte forms of a password for revisions 2 to 4: PDFDocEncoding (Latin-1 covers its letters), then UTF-8 as some writers use.</summary>
    private static IEnumerable<byte[]> LegacyPasswords(string password)
    {
        if (password.All(c => c <= 0xFF))
        {
            yield return Encoding.Latin1.GetBytes(password);
        }

        if (password.Any(c => c > 0x7F))
        {
            yield return Encoding.UTF8.GetBytes(password);
        }
    }

    private static byte[] Pad(byte[] password)
    {
        var padded = new byte[32];
        var length = Math.Min(password.Length, 32);
        password.AsSpan(0, length).CopyTo(padded);
        s_passwordPadding.AsSpan(0, 32 - length).CopyTo(padded.AsSpan(length));
        return padded;
    }

    private static byte[] Xor(byte[] key, byte value)
    {
        var result = new byte[key.Length];
        for (var i = 0; i < key.Length; i++)
        {
            result[i] = (byte)(key[i] ^ value);
        }

        return result;
    }

    // ------------------------------------------------------------------ key derivation, revisions 5 and 6

    private static byte[]? DeriveKeyR5(PdfDictionary encrypt, int revision, string password)
    {
        if (encrypt["O"] is not PdfString { Bytes: { Length: >= 48 } o } || encrypt["U"] is not PdfString { Bytes: { Length: >= 48 } u }
            || encrypt["OE"] is not PdfString { Bytes: { Length: >= 32 } oe } || encrypt["UE"] is not PdfString { Bytes: { Length: >= 32 } ue })
        {
            return null;
        }

        u = u[..48];
        foreach (var bytes in UnicodePasswords(password))
        {
            // Bytes 0-31 are the hash, 32-39 the validation salt, 40-47 the key salt; the owner hash also covers /U.
            if (CryptographicOperations.FixedTimeEquals(Hash(bytes, o.AsSpan(32, 8), u), o.AsSpan(0, 32)))
            {
                return Unwrap(Hash(bytes, o.AsSpan(40, 8), u), oe);
            }

            if (CryptographicOperations.FixedTimeEquals(Hash(bytes, u.AsSpan(32, 8), []), u.AsSpan(0, 32)))
            {
                return Unwrap(Hash(bytes, u.AsSpan(40, 8), []), ue);
            }
        }

        return null;

        byte[] Hash(byte[] secret, ReadOnlySpan<byte> salt, byte[] userEntry)
        {
            byte[] input = [.. secret, .. salt, .. userEntry];
            var hash = SHA256.HashData(input);
            return revision == 5 ? hash : HashR6(hash, secret, userEntry);
        }

        static byte[] Unwrap(byte[] key, byte[] wrapped)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return aes.DecryptCbc(wrapped.AsSpan(0, 32), new byte[AesBlock], PaddingMode.None);
        }
    }

    /// <summary>Algorithm 2.B: the hardened hash of revision 6.</summary>
    private static byte[] HashR6(byte[] k, byte[] password, byte[] userEntry)
    {
        using var aes = Aes.Create();
        for (var round = 1; ; round++)
        {
            byte[] sequence = [.. password, .. k, .. userEntry];
            var repeated = new byte[sequence.Length * 64];
            for (var i = 0; i < 64; i++)
            {
                sequence.CopyTo(repeated.AsSpan(i * sequence.Length));
            }

            aes.Key = k[..16];
            var e = aes.EncryptCbc(repeated, k.AsSpan(16, 16), PaddingMode.None);

            // The first 16 bytes as a big-endian number modulo 3 equal their digit sum modulo 3 (256 mod 3 = 1).
            var sum = 0;
            foreach (var b in e.AsSpan(0, 16))
            {
                sum += b;
            }

            k = (sum % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
            if (round >= 64 && e[^1] <= round - 32)
            {
                return k[..32];
            }
        }
    }

    /// <summary>
    /// The byte forms of a password for revisions 5 and 6: UTF-8 as typed, UTF-8 after compatibility normalization (the part
    /// of SASLprep that changes characters), and Latin-1 as some writers use; each is cut to 127 bytes.
    /// </summary>
    private static IEnumerable<byte[]> UnicodePasswords(string password)
    {
        var typed = Encoding.UTF8.GetBytes(password);
        yield return Cut(typed);
        if (password.All(c => c <= 0x7F))
        {
            yield break;
        }

        string? normalized = null;
        try
        {
            normalized = password.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // Lone surrogates cannot be normalized; the typed form was tried.
        }

        if (normalized is not null && normalized != password)
        {
            yield return Cut(Encoding.UTF8.GetBytes(normalized));
        }

        if (password.All(c => c <= 0xFF))
        {
            yield return Cut(Encoding.Latin1.GetBytes(password));
        }

        static byte[] Cut(byte[] bytes) => bytes.Length > 127 ? bytes[..127] : bytes;
    }

    // ------------------------------------------------------------------ helpers

    private static int Integer(PdfDictionary dictionary, string key, int fallback)
        => dictionary[key] is PdfNumber n ? (int)Math.Clamp(n.AsLong, int.MinValue, int.MaxValue) : fallback;

    private static long Integer64(PdfDictionary dictionary, string key, long fallback)
        => dictionary[key] is PdfNumber n ? n.AsLong : fallback;

    /// <summary>RC4. .NET has no RC4 primitive; it is only used for files that are already encrypted with it.</summary>
    private static byte[] Rc4(byte[] key, byte[] data)
    {
        Span<byte> state = stackalloc byte[256];
        for (var i = 0; i < 256; i++)
        {
            state[i] = (byte)i;
        }

        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 0xFF;
            (state[i], state[j]) = (state[j], state[i]);
        }

        var result = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + state[i]) & 0xFF;
            (state[i], state[j]) = (state[j], state[i]);
            result[n] = (byte)(data[n] ^ state[(state[i] + state[j]) & 0xFF]);
        }

        return result;
    }
}

/// <summary>
/// What protects an encrypted file: the unlocked security handler, the <c>/Encrypt</c> dictionary and the <c>/ID</c> it
/// depends on. A file written with it opens with the same passwords and has the same permissions as the original.
/// </summary>
/// <param name="Security">The unlocked handler.</param>
/// <param name="EncryptDictionary">The encryption dictionary, without indirect values.</param>
/// <param name="FileId">The trailer's <c>/ID</c>, or <see langword="null"/> when the file has none.</param>
internal sealed record PdfProtection(PdfStandardSecurity Security, PdfDictionary EncryptDictionary, PdfObject? FileId)
{
    /// <summary>Returns a digest of the password entries: equal for files that open with the same passwords and key.</summary>
    /// <param name="encrypt">An encryption dictionary with its values inline.</param>
    /// <returns>The digest, or <see langword="null"/> when the dictionary has no password entries.</returns>
    public static string? Fingerprint(PdfDictionary encrypt)
    {
        ArgumentNullException.ThrowIfNull(encrypt);
        return encrypt["O"] is PdfString { Bytes: { Length: >= 32 } owner } && encrypt["U"] is PdfString { Bytes: { Length: >= 32 } user }
            ? Convert.ToHexString(SHA256.HashData([.. owner, .. user]))
            : null;
    }
}
