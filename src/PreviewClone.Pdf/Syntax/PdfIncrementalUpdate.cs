using System.Globalization;
using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Collects object replacements and additions for a file read by <see cref="PdfFileReader"/> and appends them as a classic
/// incremental-update section (objects, <c>xref</c> table, trailer with <c>/Prev</c>), so every byte of the input survives
/// unchanged (existing digital signatures over the original byte range stay valid).
/// </summary>
/// <remarks>
/// Used for the few edits PDFium has no API for (M3: <c>/Alt</c> on structure elements, image XObject replacement with a
/// soft mask, resources of generated annotation appearances, radio groups switched off). When the reader unlocked an
/// encrypted file, its objects are in clear text and every object of the update is encrypted with the file's own key. When it
/// did not, objects are written back with their raw (still encrypted) strings and stream data under the same object number
/// and generation, which keeps them valid; an edit that introduces new strings or stream data must call
/// <see cref="RequirePlainText"/> and is refused for such a file.
/// </remarks>
internal sealed class PdfIncrementalUpdate
{
    private readonly PdfFileReader _reader;
    private readonly SortedDictionary<int, (int Generation, PdfObject Value)> _objects = [];
    private int _nextNumber;
    private bool _requiresPlainText;

    /// <summary>Initializes a new instance of the <see cref="PdfIncrementalUpdate"/> class.</summary>
    /// <param name="reader">The file the update is appended to.</param>
    public PdfIncrementalUpdate(PdfFileReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        // An absurd /Size is ignored: no reader finds an object with such a number.
        var size = reader.Trailer["Size"] is PdfNumber { AsLong: > 0 and <= PdfFileReader.MaxObjectNumber } n ? (int)n.AsLong : 1;
        _nextNumber = Math.Max(size, reader.ObjectNumbers.DefaultIfEmpty(0).Max() + 1);
    }

    /// <summary>Gets the reader of the base file.</summary>
    public PdfFileReader Reader => _reader;

    /// <summary>Gets a value indicating whether nothing was changed.</summary>
    public bool IsEmpty => _objects.Count == 0;

    /// <summary>Replaces an existing indirect object (same number and generation).</summary>
    /// <param name="number">The object number.</param>
    /// <param name="value">The new value (often the reader's cached object after modification).</param>
    public void Replace(int number, PdfObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        _objects[number] = (_reader.GetGeneration(number), value);
    }

    /// <summary>Adds a new indirect object.</summary>
    /// <param name="value">The value.</param>
    /// <returns>A reference to the new object.</returns>
    public PdfReference Add(PdfObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var number = _nextNumber++;
        _objects[number] = (0, value);
        return new PdfReference(number, 0);
    }

    /// <summary>Declares that the update introduces new strings or stream data (refused for a file that was not unlocked).</summary>
    /// <exception cref="NotSupportedException">The file is encrypted and its key is not known.</exception>
    public void RequirePlainText()
    {
        _requiresPlainText = true;
        ThrowIfEncrypted();
    }

    /// <summary>Returns the base file followed by the update section (or the base file unchanged when empty).</summary>
    /// <returns>The updated file.</returns>
    /// <exception cref="NotSupportedException">The update needs plain text but the file is encrypted and was not unlocked.</exception>
    public byte[] Build()
    {
        if (IsEmpty)
        {
            return _reader.Data;
        }

        if (_requiresPlainText)
        {
            ThrowIfEncrypted();
        }

        using var output = new MemoryStream(_reader.Data.Length + 4096);
        output.Write(_reader.Data);
        if (_reader.Data.Length > 0 && _reader.Data[^1] is not ((byte)'\n' or (byte)'\r'))
        {
            output.WriteByte((byte)'\n');
        }

        var offsets = new SortedDictionary<int, (long Offset, int Generation)>();
        foreach (var (number, (generation, value)) in _objects)
        {
            offsets[number] = (output.Position, generation);
            PdfWriter.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"{number} {generation} obj\n"));
            PdfWriter.Write(output, Protect(number, generation, value), r => (r.Number, r.Generation));
            PdfWriter.WriteAscii(output, "\nendobj\n");
        }

        var xref = output.Position;
        var text = new StringBuilder("xref\n");
        var numbers = offsets.Keys.ToArray();
        for (var start = 0; start < numbers.Length;)
        {
            var end = start;
            while (end + 1 < numbers.Length && numbers[end + 1] == numbers[end] + 1)
            {
                end++;
            }

            text.Append(CultureInfo.InvariantCulture, $"{numbers[start]} {end - start + 1}\n");
            for (var i = start; i <= end; i++)
            {
                var (offset, generation) = offsets[numbers[i]];
                text.Append(CultureInfo.InvariantCulture, $"{offset:D10} {generation:D5} n \n");
            }

            start = end + 1;
        }

        PdfWriter.WriteAscii(output, text.ToString());
        var trailer = new PdfDictionary();
        foreach (var (key, value) in _reader.Trailer.Entries)
        {
            // Cross-reference stream keys do not belong in a classic trailer.
            if (key is not ("Prev" or "Size" or "XRefStm" or "Type" or "W" or "Index" or "Filter" or "DecodeParms" or "Length"))
            {
                trailer[key] = value;
            }
        }

        trailer["Size"] = new PdfNumber(Math.Max(_nextNumber, numbers[^1] + 1), true);
        trailer["Prev"] = new PdfNumber(FindLastStartXref(_reader.Data), true);
        PdfWriter.WriteAscii(output, "trailer\n");
        PdfWriter.Write(output, trailer, r => (r.Number, r.Generation));
        PdfWriter.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"\nstartxref\n{xref}\n%%EOF\n"));
        return output.ToArray();
    }

    /// <summary>Creates a PDF text string: PDFDocEncoding-compatible ASCII as is, anything else as UTF-16BE with a BOM.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The string object.</returns>
    public static PdfString TextString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.All(c => c is >= ' ' and <= '~'))
        {
            return new PdfString(Encoding.ASCII.GetBytes(text), false);
        }

        var bytes = new byte[2 + (text.Length * 2)];
        bytes[0] = 0xFE;
        bytes[1] = 0xFF;
        Encoding.BigEndianUnicode.GetBytes(text, 0, text.Length, bytes, 2);
        return new PdfString(bytes, true);
    }

    private void ThrowIfEncrypted()
    {
        if (!_reader.IsReadable)
        {
            throw new NotSupportedException("This change cannot be written to a PDF with this kind of encryption. Save a copy without a password first, then try again.");
        }
    }

    /// <summary>Encrypts an object of the update when the file was unlocked (the encryption dictionary itself never is).</summary>
    private PdfObject Protect(int number, int generation, PdfObject value)
        => _reader.Protection is not { } protection || _reader.IsEncryptionDictionary(number)
            ? value
            : protection.Security.Encrypt(value, number, generation, _reader.IsDocumentMetadata(number), Resolve);

    private PdfObject? Resolve(PdfObject? value)
        => value is PdfReference reference && _objects.TryGetValue(reference.Number, out var changed) ? changed.Value : _reader.Resolve(value);

    private static long FindLastStartXref(byte[] data)
    {
        var marker = "startxref"u8;
        var index = data.AsSpan().LastIndexOf(marker);
        if (index < 0)
        {
            throw new InvalidDataException("The PDF has no startxref; it cannot be updated incrementally.");
        }

        var p = index + marker.Length;
        while (p < data.Length && PdfLexer.IsWhite(data[p]))
        {
            p++;
        }

        long value = 0;
        var digits = 0;
        while (p < data.Length && data[p] is >= (byte)'0' and <= (byte)'9' && digits < 19)
        {
            value = (value * 10) + (data[p] - '0');
            p++;
            digits++;
        }

        return digits > 0 ? value : throw new InvalidDataException("The PDF's startxref offset is not a number.");
    }
}
