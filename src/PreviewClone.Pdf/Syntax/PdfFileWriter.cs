namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Writes a complete single-revision PDF file with a classic cross-reference table, optionally encrypted with the
/// protection of the document it replaces.
/// </summary>
internal sealed class PdfFileWriter
{
    /// <summary>From this many unused numbers on, the table lists the used ones only (<see cref="Finish"/>).</summary>
    private const int MaxFreeEntries = 1 << 16;

    private readonly MemoryStream _output;
    private readonly Func<PdfReference, (int Number, int Generation)?> _mapReference;
    private readonly PdfProtection? _protection;
    private readonly SortedDictionary<int, (long Offset, int Generation)> _offsets = [];
    private readonly HashSet<PdfReference> _own = new(ReferenceEqualityComparer.Instance);

    /// <summary>Starts a file.</summary>
    /// <param name="version">The header version, e.g. <c>1.7</c>.</param>
    /// <param name="mapReference">Maps a reference to its output number and generation, or null when the target is gone.</param>
    /// <param name="capacity">The expected size.</param>
    /// <param name="protection">The protection to encrypt with, or <see langword="null"/>.</param>
    public PdfFileWriter(string version, Func<PdfReference, (int Number, int Generation)?> mapReference, int capacity = 0, PdfProtection? protection = null)
    {
        _mapReference = mapReference ?? throw new ArgumentNullException(nameof(mapReference));
        _protection = protection;
        _output = new MemoryStream(capacity);
        PdfWriter.WriteAscii(_output, $"%PDF-{version}\n");
        _output.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
    }

    /// <summary>Writes an indirect object (encrypted when the file is protected).</summary>
    /// <param name="number">The object number in this file.</param>
    /// <param name="generation">The generation number in this file.</param>
    /// <param name="value">The plain value.</param>
    /// <param name="isDocumentMetadata">Whether this is the catalog's <c>/Metadata</c> stream.</param>
    /// <param name="resolve">Resolves indirect values of <paramref name="value"/>.</param>
    public void WriteObject(int number, int generation, PdfObject value, bool isDocumentMetadata = false, Func<PdfObject?, PdfObject?>? resolve = null)
        => WriteRaw(number, generation, _protection is null ? value : _protection.Security.Encrypt(value, number, generation, isDocumentMetadata, resolve));

    /// <summary>Writes the cross-reference table and the trailer.</summary>
    /// <param name="trailer">The trailer entries; <c>/Size</c>, and for a protected file <c>/Encrypt</c> and <c>/ID</c>, are added.</param>
    /// <returns>The file bytes.</returns>
    public byte[] Finish(PdfDictionary trailer)
    {
        ArgumentNullException.ThrowIfNull(trailer);
        var entries = new PdfDictionary { ["Size"] = PdfNull.Instance };
        foreach (var (key, value) in trailer.Entries)
        {
            // The trailer itself is never encrypted, so a protected file keeps the document information in an object.
            entries[key] = _protection is not null && value is PdfDictionary direct ? Add(direct) : value;
        }

        if (_protection is not null)
        {
            var number = NextNumber();
            WriteRaw(number, 0, _protection.EncryptDictionary);
            entries["Encrypt"] = Own(number);
            entries["ID"] = _protection.FileId;
        }

        var size = NextNumber();
        entries["Size"] = new PdfNumber(size, true);
        var xref = _output.Position;
        if (size - _offsets.Count > MaxFreeEntries && size / 4 > _offsets.Count)
        {
            WriteSparseTable();
        }
        else
        {
            WriteTable(size);
        }

        PdfWriter.WriteAscii(_output, "trailer\n");
        PdfWriter.Write(_output, entries, MapWithOwnObjects);
        PdfWriter.WriteAscii(_output, $"\nstartxref\n{xref}\n%%EOF\n");
        return _output.ToArray();
    }

    private void WriteTable(int size)
    {
        PdfWriter.WriteAscii(_output, $"xref\n0 {size}\n");
        var free = Enumerable.Range(1, size - 1).Where(n => !_offsets.ContainsKey(n)).ToList();
        PdfWriter.WriteAscii(_output, $"{(free.Count > 0 ? free[0] : 0):D10} 65535 f\r\n");
        var nextFree = 0;
        for (var n = 1; n < size; n++)
        {
            if (_offsets.TryGetValue(n, out var entry))
            {
                PdfWriter.WriteAscii(_output, $"{entry.Offset:D10} {entry.Generation:D5} n\r\n");
            }
            else
            {
                nextFree++;
                PdfWriter.WriteAscii(_output, $"{(nextFree < free.Count ? free[nextFree] : 0):D10} 65535 f\r\n");
            }
        }
    }

    /// <summary>
    /// Writes one subsection for every run of used numbers. A damaged or hostile file can number a handful of objects in
    /// the millions, and the unused numbers in between would take 20 bytes each.
    /// </summary>
    private void WriteSparseTable()
    {
        PdfWriter.WriteAscii(_output, "xref\n0 1\n0000000000 65535 f\r\n");
        var entries = _offsets.ToArray();
        for (var start = 0; start < entries.Length;)
        {
            var end = start + 1;
            while (end < entries.Length && entries[end].Key == entries[end - 1].Key + 1)
            {
                end++;
            }

            PdfWriter.WriteAscii(_output, $"{entries[start].Key} {end - start}\n");
            for (; start < end; start++)
            {
                PdfWriter.WriteAscii(_output, $"{entries[start].Value.Offset:D10} {entries[start].Value.Generation:D5} n\r\n");
            }
        }
    }

    private PdfReference Add(PdfDictionary value)
    {
        var number = NextNumber();
        WriteObject(number, 0, value);
        return Own(number);
    }

    /// <summary>Creates a reference that already is an output number.</summary>
    private PdfReference Own(int number)
    {
        var reference = new PdfReference(number, 0);
        _own.Add(reference);
        return reference;
    }

    private (int Number, int Generation)? MapWithOwnObjects(PdfReference reference)
        => _own.Contains(reference) ? (reference.Number, reference.Generation) : _mapReference(reference);

    private int NextNumber() => _offsets.Count == 0 ? 1 : _offsets.Keys.Last() + 1;

    private void WriteRaw(int number, int generation, PdfObject value)
    {
        _offsets[number] = (_output.Position, generation);
        PdfWriter.WriteAscii(_output, $"{number} {generation} obj\n");
        PdfWriter.Write(_output, value, _mapReference);
        PdfWriter.WriteAscii(_output, "\nendobj\n");
    }
}
