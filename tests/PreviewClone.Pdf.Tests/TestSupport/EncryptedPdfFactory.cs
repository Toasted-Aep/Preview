using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>The cipher of a generated encrypted fixture.</summary>
public enum FixtureCipher
{
    Rc4,
    AesV2,
    AesV3,
}

/// <summary>How a generated fixture (V4 and V5) protects its embedded files.</summary>
public enum FixtureEmbeddedFiles
{
    /// <summary>Like every other stream (no <c>/EFF</c>).</summary>
    AsStreams,

    /// <summary><c>/EFF /Identity</c>: the embedded files are stored in clear text.</summary>
    Open,

    /// <summary><c>/EFF</c> names a filter of its own (RC4 in a V4 file; in a V5 file the same cipher).</summary>
    OwnFilter,

    /// <summary>Only the embedded files are encrypted: <c>/StmF</c> and <c>/StrF</c> are <c>/Identity</c>.</summary>
    OnlyThey,
}

/// <summary>One variant of the standard security handler.</summary>
/// <param name="Name">The name shown in the test list.</param>
/// <param name="V">The <c>/V</c> algorithm.</param>
/// <param name="R">The <c>/R</c> revision.</param>
/// <param name="KeyBytes">The file key length.</param>
/// <param name="Cipher">The cipher of strings and streams.</param>
/// <param name="EncryptMetadata">The <c>/EncryptMetadata</c> value (V4 and V5).</param>
public sealed record EncryptionProfile(string Name, int V, int R, int KeyBytes, FixtureCipher Cipher, bool EncryptMetadata = true)
{
    public static readonly EncryptionProfile Rc4R2 = new("RC4-40 V1 R2", 1, 2, 5, FixtureCipher.Rc4);
    public static readonly EncryptionProfile Rc4R3 = new("RC4-128 V2 R3", 2, 3, 16, FixtureCipher.Rc4);
    public static readonly EncryptionProfile Rc4R3Short = new("RC4-64 V2 R3", 2, 3, 8, FixtureCipher.Rc4);
    public static readonly EncryptionProfile Rc4R4 = new("RC4-128 V4 R4", 4, 4, 16, FixtureCipher.Rc4);
    public static readonly EncryptionProfile AesR4 = new("AES-128 V4 R4", 4, 4, 16, FixtureCipher.AesV2);
    public static readonly EncryptionProfile AesR4OpenMetadata = new("AES-128 V4 R4 open metadata", 4, 4, 16, FixtureCipher.AesV2, EncryptMetadata: false);
    public static readonly EncryptionProfile AesR5 = new("AES-256 V5 R5", 5, 5, 32, FixtureCipher.AesV3);
    public static readonly EncryptionProfile AesR6 = new("AES-256 V5 R6", 5, 6, 32, FixtureCipher.AesV3);
    public static readonly EncryptionProfile AesR6OpenMetadata = new("AES-256 V5 R6 open metadata", 5, 6, 32, FixtureCipher.AesV3, EncryptMetadata: false);

    public static IReadOnlyList<EncryptionProfile> All { get; } =
        [Rc4R2, Rc4R3, Rc4R3Short, Rc4R4, AesR4, AesR4OpenMetadata, AesR5, AesR6, AesR6OpenMetadata];

    public static EncryptionProfile Find(string name) => All.Single(p => p.Name == name);
}

/// <summary>
/// Encrypts a plain PDF with any revision of the standard security handler (ISO 32000-1 §7.6 and ISO 32000-2 §7.6). This is
/// a second, independent implementation of the algorithms (it only shares the object parser and serializer with the
/// product code), so a mistake in the product's handler cannot cancel itself out in the tests.
/// </summary>
internal static class EncryptedPdfFactory
{
    private static readonly byte[] s_padding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    /// <summary>Encrypts a plain PDF.</summary>
    /// <param name="plain">The plain file (object numbers are kept).</param>
    /// <param name="profile">The handler variant.</param>
    /// <param name="userPassword">The user (open) password; may be empty.</param>
    /// <param name="ownerPassword">The owner password.</param>
    /// <param name="permissions">The <c>/P</c> value.</param>
    /// <param name="objectStreams">Whether every object that may live in an object stream does (with a cross-reference stream).</param>
    /// <param name="identityStreams">Objects whose stream is stored in clear text through a <c>/Crypt</c> filter named <c>Identity</c> (V4 and V5).</param>
    /// <param name="embeddedFiles">How the embedded files are protected (V4 and V5).</param>
    /// <param name="openStreams">Objects whose stream is stored in clear text although nothing in the file says so, as PDFium left metadata behind.</param>
    /// <returns>The encrypted file.</returns>
    public static byte[] Encrypt(byte[] plain, EncryptionProfile profile, string userPassword, string ownerPassword, int permissions = -44, bool objectStreams = false, IReadOnlyCollection<int>? identityStreams = null, FixtureEmbeddedFiles embeddedFiles = FixtureEmbeddedFiles.AsStreams, IReadOnlyCollection<int>? openStreams = null)
    {
        var reader = PdfFileReader.Open(plain);
        var id = MD5.HashData(Encoding.UTF8.GetBytes("fixture " + profile.Name));
        var (key, dictionary) = profile.R >= 5
            ? CreateR5Or6(profile, userPassword, ownerPassword, permissions)
            : CreateR2To4(profile, userPassword, ownerPassword, permissions, id);
        ProtectEmbeddedFiles(dictionary, profile, embeddedFiles);
        var metadata = reader.GetCatalog()?["Metadata"] is PdfReference m ? m.Number : -1;
        var numbers = reader.ObjectNumbers.ToList();
        var next = numbers.Max() + 1;
        var encryptNumber = next++;
        var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%âãÏÓ\n");
        var rows = new SortedDictionary<int, (int Type, long Field2, int Field3)>();
        var compressed = objectStreams ? numbers.Where(n => reader.GetObject(n) is not PdfStream).ToList() : [];
        foreach (var number in numbers.Except(compressed))
        {
            rows[number] = (1, output.Position, 0);
            Write($"{number} 0 obj\n");
            var value = Transform(reader.GetObject(number)!, number, isMetadata: number == metadata);
            PdfWriter.Write(output, value, r => (r.Number, r.Generation));
            Write("\nendobj\n");
        }

        rows[encryptNumber] = (1, output.Position, 0);
        Write($"{encryptNumber} 0 obj\n");
        PdfWriter.Write(output, dictionary, r => (r.Number, r.Generation));
        Write("\nendobj\n");

        var trailer = new PdfDictionary();
        foreach (var name in new[] { "Root", "Info" })
        {
            trailer[name] = reader.Trailer[name];
        }

        trailer["Encrypt"] = new PdfReference(encryptNumber, 0);
        trailer["ID"] = new PdfArray([new PdfString(id, true), new PdfString(id, true)]);
        if (!objectStreams)
        {
            var xref = output.Position;
            Write($"xref\n0 {next}\n0000000000 65535 f \n");
            for (var n = 1; n < next; n++)
            {
                Write(rows.TryGetValue(n, out var row) ? $"{row.Field2:D10} 00000 n \n" : "0000000000 65535 f \n");
            }

            trailer["Size"] = new PdfNumber(next, true);
            Write("trailer\n");
            PdfWriter.Write(output, trailer, r => (r.Number, r.Generation));
            Write($"\nstartxref\n{xref}\n%%EOF\n");
            return output.ToArray();
        }

        // Strings inside an object stream are not encrypted on their own: the stream as a whole is.
        var streamNumber = next++;
        var header = new StringBuilder();
        var bodies = new MemoryStream();
        for (var i = 0; i < compressed.Count; i++)
        {
            header.Append($"{compressed[i]} {bodies.Position} ");
            PdfWriter.Write(bodies, reader.GetObject(compressed[i])!, r => (r.Number, r.Generation));
            bodies.WriteByte((byte)'\n');
            rows[compressed[i]] = (2, streamNumber, i);
        }

        var container = new PdfDictionary
        {
            ["Type"] = new PdfName("ObjStm"),
            ["N"] = new PdfNumber(compressed.Count, true),
            ["First"] = new PdfNumber(header.Length, true),
            ["Filter"] = new PdfName("FlateDecode"),
        };
        rows[streamNumber] = (1, output.Position, 0);
        Write($"{streamNumber} 0 obj\n");
        var packed = RedactionPdfs.Deflate([.. Encoding.Latin1.GetBytes(header.ToString()), .. bodies.ToArray()]);
        PdfWriter.Write(output, new PdfStream(container, Apply(packed, streamNumber)), r => (r.Number, r.Generation));
        Write("\nendobj\n");

        var xrefNumber = next++;
        var xrefOffset = output.Position;
        rows[xrefNumber] = (1, xrefOffset, 0);
        var table = new MemoryStream();
        for (var n = 0; n < next; n++)
        {
            var (type, field2, field3) = rows.TryGetValue(n, out var row) ? row : (0, 0L, 65535);
            table.WriteByte((byte)type);
            table.Write([(byte)(field2 >> 24), (byte)(field2 >> 16), (byte)(field2 >> 8), (byte)field2]);
            table.Write([(byte)(field3 >> 8), (byte)field3]);
        }

        trailer["Type"] = new PdfName("XRef");
        trailer["Size"] = new PdfNumber(next, true);
        trailer["W"] = new PdfArray([new PdfNumber(1, true), new PdfNumber(4, true), new PdfNumber(2, true)]);
        trailer["Filter"] = new PdfName("FlateDecode");
        Write($"{xrefNumber} 0 obj\n");
        PdfWriter.Write(output, new PdfStream(trailer, RedactionPdfs.Deflate(table.ToArray())), r => (r.Number, r.Generation));
        Write($"\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();

        PdfObject Transform(PdfObject value, int number, bool isMetadata = false)
        {
            switch (value)
            {
                case PdfString s:
                    return embeddedFiles == FixtureEmbeddedFiles.OnlyThey ? s : new PdfString(Apply(s.Bytes, number), true);
                case PdfArray a:
                    return new PdfArray(a.Items.Select(i => Transform(i, number)).ToList());
                case PdfDictionary d:
                    {
                        var copy = new PdfDictionary();
                        foreach (var (name, entry) in d.Entries)
                        {
                            // The /Contents of a signature dictionary is never encrypted.
                            copy[name] = name == "Contents" && d.GetName("Type") is "Sig" or "DocTimeStamp" ? entry : Transform(entry, number);
                        }

                        return copy;
                    }

                case PdfStream s:
                    {
                        var streamDictionary = (PdfDictionary)Transform(s.Dictionary, number);
                        if ((isMetadata && !profile.EncryptMetadata) || openStreams?.Contains(number) == true)
                        {
                            return new PdfStream(streamDictionary, s.RawData);
                        }

                        if (identityStreams?.Contains(number) == true)
                        {
                            streamDictionary["Filter"] = new PdfArray([new PdfName("Crypt"), .. s.Dictionary["Filter"] is { } f ? [f] : Array.Empty<PdfObject>()]);
                            streamDictionary["DecodeParms"] = new PdfArray(
                            [
                                new PdfDictionary { ["Type"] = new PdfName("CryptFilterDecodeParms"), ["Name"] = new PdfName("Identity") },
                                .. s.Dictionary["Filter"] is null ? Array.Empty<PdfObject>() : [PdfNull.Instance],
                            ]);
                            return new PdfStream(streamDictionary, s.RawData);
                        }

                        if (embeddedFiles != FixtureEmbeddedFiles.AsStreams)
                        {
                            var isEmbedded = s.Dictionary.GetName("Type") == "EmbeddedFile";
                            return new PdfStream(streamDictionary, embeddedFiles switch
                            {
                                FixtureEmbeddedFiles.Open when isEmbedded => s.RawData,
                                FixtureEmbeddedFiles.OwnFilter when isEmbedded && profile.V == 4 => ApplyWith(FixtureCipher.Rc4, s.RawData, number),
                                FixtureEmbeddedFiles.OnlyThey when !isEmbedded => s.RawData,
                                _ => Apply(s.RawData, number),
                            });
                        }

                        return new PdfStream(streamDictionary, Apply(s.RawData, number));
                    }

                default:
                    return value;
            }
        }

        byte[] Apply(byte[] data, int number) => ApplyWith(profile.Cipher, data, number);

        byte[] ApplyWith(FixtureCipher cipher, byte[] data, int number)
        {
            if (cipher == FixtureCipher.AesV3)
            {
                return AesCbc(key, data);
            }

            byte[] input = [.. key, (byte)number, (byte)(number >> 8), (byte)(number >> 16), 0, 0, .. cipher == FixtureCipher.AesV2 ? "sAlT"u8 : default];
            var objectKey = MD5.HashData(input)[..Math.Min(key.Length + 5, 16)];
            return cipher == FixtureCipher.AesV2 ? AesCbc(objectKey, data) : Rc4(objectKey, data);
        }
    }

    private static void ProtectEmbeddedFiles(PdfDictionary dictionary, EncryptionProfile profile, FixtureEmbeddedFiles embeddedFiles)
    {
        if (embeddedFiles == FixtureEmbeddedFiles.AsStreams)
        {
            return;
        }

        Assert.True(profile.V >= 4, "Only V4 and V5 have crypt filters.");
        var filters = (PdfDictionary)dictionary["CF"]!;
        switch (embeddedFiles)
        {
            case FixtureEmbeddedFiles.Open:
                dictionary["EFF"] = new PdfName("Identity");
                break;
            case FixtureEmbeddedFiles.OwnFilter:
                filters["FileCF"] = profile.V == 4
                    ? new PdfDictionary { ["Type"] = new PdfName("CryptFilter"), ["CFM"] = new PdfName("V2"), ["AuthEvent"] = new PdfName("EFOpen"), ["Length"] = new PdfNumber(16, true) }
                    : filters["StdCF"];
                dictionary["EFF"] = new PdfName("FileCF");
                break;
            case FixtureEmbeddedFiles.OnlyThey:
                dictionary["StmF"] = dictionary["StrF"] = new PdfName("Identity");
                dictionary["EFF"] = new PdfName("StdCF");
                break;
        }
    }

    private static (byte[] Key, PdfDictionary Dictionary) CreateR2To4(EncryptionProfile profile, string user, string owner, int permissions, byte[] id)
    {
        var n = profile.KeyBytes;
        var ownerKey = MD5.HashData(Pad(owner.Length == 0 ? user : owner));
        if (profile.R >= 3)
        {
            for (var i = 0; i < 50; i++)
            {
                ownerKey = MD5.HashData(ownerKey);
            }
        }

        ownerKey = ownerKey[..n];
        var o = Rc4(ownerKey, Pad(user));
        for (var i = 1; profile.R >= 3 && i <= 19; i++)
        {
            o = Rc4(ownerKey.Select(b => (byte)(b ^ i)).ToArray(), o);
        }

        var p = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(p, permissions);
        byte[] input = [.. Pad(user), .. o, .. p, .. id, .. profile.R >= 4 && !profile.EncryptMetadata ? new byte[] { 255, 255, 255, 255 } : []];
        var key = MD5.HashData(input);
        for (var i = 0; profile.R >= 3 && i < 50; i++)
        {
            key = MD5.HashData(key.AsSpan(0, n));
        }

        key = key[..n];
        byte[] u;
        if (profile.R == 2)
        {
            u = Rc4(key, s_padding);
        }
        else
        {
            var hash = Rc4(key, MD5.HashData([.. s_padding, .. id]));
            for (var i = 1; i <= 19; i++)
            {
                hash = Rc4(key.Select(b => (byte)(b ^ i)).ToArray(), hash);
            }

            u = [.. hash, .. new byte[16]];
        }

        var dictionary = CommonDictionary(profile, permissions);
        dictionary["O"] = new PdfString(o, true);
        dictionary["U"] = new PdfString(u, true);
        return (key, dictionary);
    }

    private static (byte[] Key, PdfDictionary Dictionary) CreateR5Or6(EncryptionProfile profile, string user, string owner, int permissions)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var userBytes = Encoding.UTF8.GetBytes(user);
        var ownerBytes = Encoding.UTF8.GetBytes(owner);
        var salts = RandomNumberGenerator.GetBytes(32);
        byte[] Hash(byte[] password, ReadOnlySpan<byte> salt, byte[] extra)
            => profile.R == 5 ? SHA256.HashData([.. password, .. salt, .. extra]) : Hash2B(password, salt.ToArray(), extra);

        byte[] u = [.. Hash(userBytes, salts.AsSpan(0, 8), []), .. salts.AsSpan(0, 16)];
        var ue = AesNoPadding(Hash(userBytes, salts.AsSpan(8, 8), []), key);
        byte[] o = [.. Hash(ownerBytes, salts.AsSpan(16, 8), u), .. salts.AsSpan(16, 16)];
        var oe = AesNoPadding(Hash(ownerBytes, salts.AsSpan(24, 8), u), key);
        var perms = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(perms, permissions);
        perms.AsSpan(4, 4).Fill(0xFF);
        perms[8] = (byte)(profile.EncryptMetadata ? 'T' : 'F');
        "adb"u8.CopyTo(perms.AsSpan(9));
        using var aes = Aes.Create();
        aes.Key = key;
        var dictionary = CommonDictionary(profile, permissions);
        dictionary["O"] = new PdfString(o, true);
        dictionary["U"] = new PdfString(u, true);
        dictionary["OE"] = new PdfString(oe, true);
        dictionary["UE"] = new PdfString(ue, true);
        dictionary["Perms"] = new PdfString(aes.EncryptEcb(perms, PaddingMode.None), true);
        return (key, dictionary);
    }

    private static PdfDictionary CommonDictionary(EncryptionProfile profile, int permissions)
    {
        var dictionary = new PdfDictionary
        {
            ["Filter"] = new PdfName("Standard"),
            ["V"] = new PdfNumber(profile.V, true),
            ["R"] = new PdfNumber(profile.R, true),
            ["Length"] = new PdfNumber(profile.KeyBytes * 8, true),
            ["P"] = new PdfNumber(permissions, true),
        };
        if (profile.V >= 4)
        {
            dictionary["CF"] = new PdfDictionary
            {
                ["StdCF"] = new PdfDictionary
                {
                    ["Type"] = new PdfName("CryptFilter"),
                    ["CFM"] = new PdfName(profile.Cipher switch { FixtureCipher.Rc4 => "V2", FixtureCipher.AesV2 => "AESV2", _ => "AESV3" }),
                    ["AuthEvent"] = new PdfName("DocOpen"),
                    ["Length"] = new PdfNumber(profile.KeyBytes, true),
                },
            };
            dictionary["StmF"] = new PdfName("StdCF");
            dictionary["StrF"] = new PdfName("StdCF");
            if (!profile.EncryptMetadata)
            {
                dictionary["EncryptMetadata"] = PdfBoolean.False;
            }
        }

        return dictionary;
    }

    private static byte[] Hash2B(byte[] password, byte[] salt, byte[] extra)
    {
        var k = SHA256.HashData([.. password, .. salt, .. extra]);
        for (var round = 0; ; round++)
        {
            byte[] block = [.. password, .. k, .. extra];
            var k1 = Enumerable.Repeat(block, 64).SelectMany(b => b).ToArray();
            using var aes = Aes.Create();
            aes.Key = k[..16];
            var e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            k = (e.Take(16).Sum(b => b) % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
            if (round >= 63 && e[^1] <= round + 1 - 32)
            {
                return k[..32];
            }
        }
    }

    private static byte[] AesNoPadding(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(data, new byte[16], PaddingMode.None);
    }

    private static byte[] AesCbc(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = RandomNumberGenerator.GetBytes(16);
        return [.. iv, .. aes.EncryptCbc(data, iv, PaddingMode.PKCS7)];
    }

    private static byte[] Pad(string password)
    {
        var bytes = Encoding.Latin1.GetBytes(password);
        return [.. bytes.Take(32), .. s_padding.Take(32 - Math.Min(32, bytes.Length))];
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var result = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            result[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 0xFF]);
        }

        return result;
    }
}
