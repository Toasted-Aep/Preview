using System.Globalization;
using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Corrects what PDFium writes wrongly, so that a saved document holds every stream with its original content, protected the
/// way the encryption dictionary says.
/// </summary>
/// <remarks>
/// <para>
/// PDFium knows one method per encrypted file. It decrypts every stream with it while loading, encrypts every stream with it while
/// saving, and makes one exception: XMP packets are written in clear text, although <c>/EncryptMetadata</c> asks for their
/// encryption, so anybody could read the title, author and keywords of a protected file, and the next save would "decrypt"
/// the clear text into garbage. Wrong in the same way are
/// <list type="bullet">
/// <item>the packets of a file that leaves its metadata open (<c>/EncryptMetadata false</c>),</item>
/// <item>streams with a crypt filter of their own (<c>/Crypt</c>) and embedded files with an <c>/EFF</c> filter,</item>
/// <item>the value of a document time stamp, which is never encrypted.</item>
/// </list>
/// </para>
/// <para>
/// In any file, encrypted or not, PDFium leaves out the <c>/Filter</c> of a compressed XMP packet, so nobody can read it.
/// </para>
/// <para>
/// Objects of these kinds are replaced by their original from the document's source bytes, or, when they came from another
/// document, by what PDFium holds; all other bytes of PDFium's output stay as they are.
/// </para>
/// </remarks>
internal static class PdfiumSaveCorrection
{
    /// <summary>How far around <c>/Type /Metadata</c> the rest of the stream dictionary is looked for (real ones have some 100 bytes).</summary>
    private const int MaxDictionaryBytes = 4096;

    private static readonly byte[][] s_marks = ["/Metadata"u8.ToArray(), "/Crypt"u8.ToArray(), "/EmbeddedFile"u8.ToArray(), "/ByteRange"u8.ToArray()];

    /// <summary>Returns whether a file has compressed XMP packets, which PDFium garbles when it saves the document.</summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>Whether it (probably) has.</returns>
    public static bool HasCompressedMetadata(ReadOnlySpan<byte> file)
    {
        var name = "/Metadata"u8;
        for (var index = file.IndexOf(name); index >= 0;)
        {
            var before = file[Math.Max(0, index - MaxDictionaryBytes)..index];
            var after = file[(index + name.Length)..Math.Min(file.Length, index + MaxDictionaryBytes)];
            before = before[Math.Max(0, before.LastIndexOf("obj"u8))..];
            var end = after.IndexOf("stream"u8);
            if (end >= 0 && before.TrimEnd(" \t\r\n"u8).EndsWith("/Type"u8) && (before.IndexOf("/Filter"u8) >= 0 || after[..end].IndexOf("/Filter"u8) >= 0))
            {
                return true;
            }

            var next = file[(index + name.Length)..].IndexOf(name);
            index = next < 0 ? -1 : index + name.Length + next;
        }

        return false;
    }

    /// <summary>Returns whether metadata of an encrypted file can be read without the password although the file asks for its encryption.</summary>
    /// <param name="file">The file bytes.</param>
    /// <param name="password">The password it opens with.</param>
    /// <returns>Whether an earlier save damaged it that way.</returns>
    public static bool HasReadableMetadata(byte[] file, string? password)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.AsSpan().IndexOf(s_marks[0]) < 0 || PdfFileReader.Open(file, password) is not { Protection.Security: { EncryptsMetadata: true } security } reader)
        {
            return false;
        }

        foreach (var number in FindMarked(reader, 0, file.Length))
        {
            _ = reader.GetObject(number);
        }

        return security.OpenMetadata.Count > 0;
    }

    /// <summary>Corrects a file PDFium has written.</summary>
    /// <param name="saved">The output of the save.</param>
    /// <param name="source">The bytes the document was loaded from, or <see langword="null"/> for a new document.</param>
    /// <param name="password">The password it was loaded with.</param>
    /// <param name="isUpdate">Whether PDFium appended an update to <paramref name="source"/> instead of writing a new file.</param>
    /// <returns>The corrected file (<paramref name="saved"/> itself when nothing was wrong).</returns>
    /// <exception cref="InvalidDataException">The output cannot be read back.</exception>
    public static byte[] Apply(byte[] saved, byte[]? source, string? password, bool isUpdate)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var start = isUpdate && source is not null ? source.Length : 0;
        if (saved.Length <= start || !Array.Exists(s_marks, m => saved.AsSpan(start).IndexOf(m) >= 0))
        {
            return saved;
        }

        var output = PdfFileReader.Open(saved);
        var end = FindCrossReferences(saved, start);
        var candidates = FindMarked(output, start, end);
        if (candidates.Count == 0)
        {
            return saved;
        }

        var original = source is null ? null : PdfFileReader.Open(source, password);
        var metadata = output.DocumentMetadataNumber;
        var replacements = new SortedDictionary<int, (PdfObject Value, bool IsPlain)>();
        foreach (var number in candidates)
        {
            if (output.GetObject(number) is { } stored && Correct(stored, number, original, output, number == metadata) is { } correct)
            {
                replacements[number] = correct;
            }
        }

        return replacements.Count == 0 ? saved : Splice(output, start, end, replacements, original?.Protection?.Security, metadata);
    }

    /// <summary>Returns the right version of an object, or <see langword="null"/> when PDFium wrote it correctly.</summary>
    private static (PdfObject Value, bool IsPlain)? Correct(PdfObject stored, int number, PdfFileReader? original, PdfFileReader output, bool isDocumentMetadata)
    {
        if (!output.IsEncrypted || original is null)
        {
            return stored is PdfStream { Dictionary: var open } packet && PdfStandardSecurity.IsPdfiumMetadata(open) && WithFilter(packet, original?.GetObject(number)) is { } readable
                ? (readable, false)
                : null;
        }

        var security = original.Protection?.Security;
        if (stored is PdfDictionary signature)
        {
            // PDFium recognises /Type /Sig (or /FT /Sig) only.
            return security is not null && PdfStandardSecurity.IsSignature(signature) && (signature.GetName("Type") ?? signature.GetName("FT")) != "Sig"
                && original.GetObject(number) is PdfDictionary source && PdfStandardSecurity.IsSignature(source)
                    ? (source, true)
                    : null;
        }

        if (stored is not PdfStream { Dictionary: var dictionary } stream)
        {
            return null;
        }

        var isMetadata = isDocumentMetadata || dictionary.GetName("Type") == "Metadata";
        var hasOwnFilter = PdfStandardSecurity.HasOwnCryptFilter(dictionary, output.Resolve);
        if (security is null)
        {
            return isMetadata || hasOwnFilter || dictionary.GetName("Type") == "EmbeddedFile" ? CorrectWithoutKey(stored, number, original) : null;
        }

        if (!isMetadata && !hasOwnFilter && !(security.HasOwnEmbeddedFileMethod && dictionary.GetName("Type") == "EmbeddedFile"))
        {
            return null;
        }

        if (original.GetObject(number) is PdfStream plain)
        {
            return (plain, true);
        }

        // Pages of another document brought it along. PDFium holds its real content, and the file's default protection applies:
        // a crypt filter of the other document means nothing here, or would leave the stream open.
        var imported = (PdfStream)security.ReadWrittenByPdfium(stream, number);
        imported = WithFilter(imported, null) ?? imported;
        return (hasOwnFilter ? new PdfStream(PdfStandardSecurity.WithoutCryptFilter(imported.Dictionary, output.Resolve), imported.RawData) : imported, true);
    }

    /// <summary>Gives a packet the filter back that PDFium dropped, or returns <see langword="null"/> when it has not lost one.</summary>
    /// <param name="packet">The packet as PDFium wrote it.</param>
    /// <param name="source">The same object of the document's own file, if it has one.</param>
    private static PdfStream? WithFilter(PdfStream packet, PdfObject? source)
    {
        if (packet.Dictionary["Filter"] is not null)
        {
            return null;
        }

        if (source is PdfStream { Dictionary: var dictionary } original && PdfStandardSecurity.IsPdfiumMetadata(dictionary))
        {
            return dictionary["Filter"] is null ? null : original;
        }

        // The packet came with pages of another document. Compressed XMP uses this filter in practice.
        var entries = new PdfDictionary { ["Filter"] = new PdfName("FlateDecode") };
        foreach (var (key, value) in packet.Dictionary.Entries)
        {
            entries[key] = value;
        }

        var compressed = new PdfStream(entries, packet.RawData);
        return PdfStandardSecurity.LooksLikeXml(compressed) && !PdfStandardSecurity.LooksLikeXml(packet) ? compressed : null;
    }

    /// <summary>
    /// The key is not known (PDFium accepts some files that break the rules): an object that keeps its number and generation
    /// can be taken as it is stored. A packet that would be readable without the password is left out instead.
    /// </summary>
    private static (PdfObject Value, bool IsPlain)? CorrectWithoutKey(PdfObject stored, int number, PdfFileReader original)
    {
        if (original.GetGeneration(number) == 0
            && original.GetObject(number) is PdfStream source
            && !PdfStandardSecurity.LooksLikeXml(source, original.Resolve))
        {
            return (source, false);
        }

        return stored is PdfStream packet && PdfStandardSecurity.IsPdfiumMetadata(packet.Dictionary) ? (PdfNull.Instance, false) : null;
    }

    /// <summary>Returns the objects in a part of the file whose text names something PDFium handles wrongly.</summary>
    private static SortedSet<int> FindMarked(PdfFileReader reader, long start, long end)
    {
        var offsets = reader.GetObjectOffsets();
        var starts = offsets.Select(o => o.Offset).ToArray();
        var found = new SortedSet<int>();
        foreach (var mark in s_marks)
        {
            for (var position = start; position < end;)
            {
                var index = reader.Data.AsSpan((int)position, (int)(end - position)).IndexOf(mark);
                if (index < 0)
                {
                    break;
                }

                position += index + mark.Length;
                var at = Array.BinarySearch(starts, position);
                if (at < 0)
                {
                    at = ~at - 1;
                }

                if (at >= 0 && starts[at] >= start)
                {
                    found.Add(offsets[at].Number);
                }
            }
        }

        // The document's own packet may lack a /Type.
        var metadata = reader.DocumentMetadataNumber;
        if (metadata > 0 && offsets.Any(o => o.Number == metadata && o.Offset >= start))
        {
            found.Add(metadata);
        }

        return found;
    }

    /// <summary>
    /// Writes the file again with some objects replaced. PDFium writes the objects one after the other, followed by the
    /// cross-reference data, so everything in between is copied and only the offsets change.
    /// </summary>
    private static byte[] Splice(PdfFileReader file, int start, long end, SortedDictionary<int, (PdfObject Value, bool IsPlain)> replacements, PdfStandardSecurity? security, int metadata)
    {
        var data = file.Data;
        var isUpdate = start > 0;
        var result = new MemoryStream(data.Length + 4096);
        var offsets = new SortedDictionary<int, long>();
        var objects = file.GetObjectOffsets().Where(o => o.Offset >= start && o.Offset < end).ToList();
        result.Write(data, 0, (int)(objects.Count > 0 ? objects[0].Offset : end));
        for (var i = 0; i < objects.Count; i++)
        {
            var (offset, number) = objects[i];
            var next = i + 1 < objects.Count ? objects[i + 1].Offset : end;
            offsets[number] = result.Position;
            if (!replacements.TryGetValue(number, out var replacement))
            {
                result.Write(data, (int)offset, (int)(next - offset));
                continue;
            }

            var value = replacement.IsPlain ? security!.Encrypt(replacement.Value, number, 0, number == metadata, file.Resolve) : replacement.Value;
            PdfWriter.WriteAscii(result, string.Create(CultureInfo.InvariantCulture, $"{number} 0 obj\r\n"));

            // PDFium numbers every object it writes with generation 0; an update still refers to the objects of the file.
            PdfWriter.Write(result, value, r => (r.Number, isUpdate && !offsets.ContainsKey(r.Number) ? r.Generation : 0));
            PdfWriter.WriteAscii(result, "\r\nendobj\r\n");
        }

        WriteCrossReferences(result, file, offsets, isUpdate ? FindStartXref(data.AsSpan(0, start)) : null);
        return result.ToArray();
    }

    private static void WriteCrossReferences(MemoryStream output, PdfFileReader file, SortedDictionary<int, long> offsets, long? previous)
    {
        var xref = output.Position;
        var text = new StringBuilder("xref\n");
        var numbers = offsets.Keys.ToArray();
        if (previous is null)
        {
            // A complete table begins with the head of the list of free entries.
            text.Append("0 1\n0000000000 65535 f \n");
        }

        for (var from = 0; from < numbers.Length;)
        {
            var to = from + 1;
            while (to < numbers.Length && numbers[to] == numbers[to - 1] + 1)
            {
                to++;
            }

            text.Append(CultureInfo.InvariantCulture, $"{numbers[from]} {to - from}\n");
            for (; from < to; from++)
            {
                text.Append(CultureInfo.InvariantCulture, $"{offsets[numbers[from]]:D10} 00000 n \n");
            }
        }

        PdfWriter.WriteAscii(output, text.ToString());
        var trailer = new PdfDictionary();
        foreach (var (key, value) in file.Trailer.Entries)
        {
            if (key is not ("Prev" or "XRefStm" or "Type" or "W" or "Index" or "Filter" or "DecodeParms" or "Length"))
            {
                trailer[key] = value;
            }
        }

        var size = file.Trailer["Size"] is PdfNumber { AsLong: > 0 and <= PdfFileReader.MaxObjectNumber } declared ? declared.AsLong : 0;
        trailer["Size"] = new PdfNumber(Math.Max(size, numbers.Length > 0 ? numbers[^1] + 1L : 1), true);
        if (previous is { } offset)
        {
            trailer["Prev"] = new PdfNumber(offset, true);
        }

        PdfWriter.WriteAscii(output, "trailer\n");
        PdfWriter.Write(output, trailer, r => (r.Number, r.Generation));
        PdfWriter.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"\nstartxref\n{xref}\n%%EOF\n"));
    }

    /// <summary>Returns where the cross-reference data of the newest section begins.</summary>
    private static long FindCrossReferences(byte[] file, long start)
        => FindStartXref(file) is var offset && offset > start && offset < file.Length
            ? offset
            : throw new InvalidDataException("PDFium wrote a file without usable cross-reference data.");

    private static long FindStartXref(ReadOnlySpan<byte> file)
    {
        var index = file.LastIndexOf("startxref"u8);
        return index < 0 ? 0 : Math.Max(0, new PdfLexer(file[(index + "startxref".Length)..].ToArray(), 0).ReadInteger());
    }
}
