using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Reads the object structure of a PDF file: classic cross-reference tables, cross-reference streams (including hybrid
/// files and <c>/Prev</c> chains), object streams, and a full-scan recovery when the cross-reference data is damaged.
/// Encrypted files opened with <see cref="Open(byte[], string?, PdfWorkBudget?)"/> and the right password are read in clear text
/// (<see cref="Protection"/>); otherwise they are read structurally and strings and stream data stay encrypted.
/// </summary>
internal sealed partial class PdfFileReader
{
    /// <summary>
    /// The highest object number that is read (ISO 32000-1 annex C). PDFium stops at half of it, so nothing a page shows is
    /// lost, and a table written for the file cannot become larger than all of its content.
    /// </summary>
    public const int MaxObjectNumber = 8_388_607;

    private const int MaxResolveDepth = 32;

    /// <summary>
    /// How many objects may be read to read one object: a stream needs its length, filters and parameters, an object in an
    /// object stream needs that stream. A longer chain is a trap that would overflow the stack.
    /// </summary>
    private const int MaxLoadDepth = 32;

    private readonly byte[] _data;
    private readonly PdfWorkBudget _budget;
    private readonly Dictionary<int, XrefEntry> _xref = [];
    private readonly Dictionary<int, PdfObject> _cache = [];
    private readonly HashSet<int> _unreadable = [];
    private readonly Dictionary<int, ObjectStreamIndex?> _objectStreams = [];
    private readonly HashSet<int> _loading = [];
    private Dictionary<int, long>? _recoveredOffsets;
    private IReadOnlyList<PdfDictionary>? _pages;
    private int _brokenChains;

    private PdfFileReader(byte[] data, PdfWorkBudget? budget)
    {
        _data = data;
        _budget = budget ?? PdfWorkBudget.ForObjects(data.Length);
        HeaderVersion = ReadHeaderVersion(data);
    }

    /// <summary>Gets the merged trailer dictionary (newest section first).</summary>
    public PdfDictionary Trailer { get; private set; } = new();

    /// <summary>Gets the version from the <c>%PDF-x.y</c> header (defaults to 1.7).</summary>
    public string HeaderVersion { get; }

    /// <summary>Gets a value indicating whether the cross-reference data was rebuilt by scanning the file.</summary>
    public bool UsedRecovery { get; private set; }

    /// <summary>Gets a value indicating whether the file declares encryption.</summary>
    public bool IsEncrypted => Trailer.ContainsKey("Encrypt");

    /// <summary>Gets the raw file bytes.</summary>
    public byte[] Data => _data;

    /// <summary>
    /// Gets or sets the token that stops loading objects. It is the one the file was opened with; whoever keeps the reader
    /// for later operations sets the token of each of them.
    /// </summary>
    public CancellationToken Cancellation
    {
        get => _budget.Cancellation;
        set => _budget.Cancellation = value;
    }

    /// <summary>Gets the numbers of all in-use objects.</summary>
    public IEnumerable<int> ObjectNumbers => _xref.Where(e => e.Value.Type != 0).Select(e => e.Key).Order();

    /// <summary>Opens a file as it is stored; an encrypted one is not unlocked.</summary>
    /// <param name="data">The file bytes.</param>
    /// <returns>The reader.</returns>
    /// <exception cref="InvalidDataException">The bytes are not a PDF file.</exception>
    /// <exception cref="NotSupportedException">The file needs far more work than its size allows (<see cref="PdfWorkBudget"/>).</exception>
    public static PdfFileReader Open(byte[] data) => OpenAsStored(data, null);

    /// <summary>Opens a file as it is stored; an encrypted one is not unlocked.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="budget">The budget its objects are loaded with, or <see langword="null"/> for one of its own.</param>
    /// <returns>The reader.</returns>
    /// <exception cref="InvalidDataException">The bytes are not a PDF file.</exception>
    /// <exception cref="NotSupportedException">The file needs far more work than its size allows (<see cref="PdfWorkBudget"/>).</exception>
    public static PdfFileReader OpenAsStored(byte[] data, PdfWorkBudget? budget)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Open(new PdfFileReader(data, budget));
    }

    private static PdfFileReader Open(PdfFileReader reader)
    {
        reader.Cancellation.ThrowIfCancellationRequested();
        var parsed = false;
        try
        {
            if (reader.ParseCrossReferences())
            {
                reader._unreadable.Clear(); // Looked up while the table was still incomplete.
                reader.Unlock();
                parsed = reader.GetCatalog() is not null;
            }
        }
        catch (InvalidDataException)
        {
            parsed = false;
        }

        if (!parsed)
        {
            reader.Recover();
            if (reader.GetCatalog() is null)
            {
                throw new InvalidDataException("The data is not a readable PDF file (no document catalog).");
            }
        }

        reader.ForgetPassword();
        return reader;
    }

    /// <summary>Returns the generation number recorded for an object (0 for objects in object streams).</summary>
    /// <param name="number">The object number.</param>
    /// <returns>The generation.</returns>
    public int GetGeneration(int number) => _xref.TryGetValue(number, out var e) && e.Type == 1 ? e.Generation : 0;

    /// <summary>Returns whether an object lives inside an object stream.</summary>
    /// <param name="number">The object number.</param>
    /// <returns>Whether it is compressed.</returns>
    public bool IsCompressed(int number) => _xref.TryGetValue(number, out var e) && e.Type == 2;

    /// <summary>Returns where the top-level objects begin (objects in object streams have no place of their own).</summary>
    /// <returns>The offsets and object numbers in file order.</returns>
    public IReadOnlyList<(long Offset, int Number)> GetObjectOffsets()
        => _xref.Where(e => e.Value.Type == 1).Select(e => (e.Value.Offset, e.Key)).Order().ToList();

    /// <summary>Loads an object by number.</summary>
    /// <param name="number">The object number.</param>
    /// <returns>The object, or <see langword="null"/> when it is free or missing.</returns>
    public PdfObject? GetObject(int number)
    {
        if (_cache.TryGetValue(number, out var cached))
        {
            return cached;
        }

        if (!_xref.TryGetValue(number, out var entry) || entry.Type == 0 || _unreadable.Contains(number))
        {
            return null;
        }

        if (_loading.Count >= MaxLoadDepth || !_loading.Add(number))
        {
            _brokenChains++;
            return null;
        }

        var brokenBefore = _brokenChains;
        try
        {
            _budget.Spend();
            PdfObject? result = entry.Type == 1 ? LoadAt(number, entry.Offset) : LoadCompressed(entry.StreamNumber, entry.Index, number);
            if (result is null && entry.Type == 1 && RecoveredOffset(number) is { } offset && offset != entry.Offset)
            {
                result = LoadAt(number, offset);
            }

            if (result is not null)
            {
                _cache[number] = result;
            }
            else if (_brokenChains == brokenBefore)
            {
                // Whoever asks, the answer stays the same; a damaged object can be large and needed by many others.
                _unreadable.Add(number);
            }

            return result;
        }
        finally
        {
            _loading.Remove(number);
        }
    }

    /// <summary>Follows references to a direct object.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The direct object, or <see langword="null"/>.</returns>
    public PdfObject? Resolve(PdfObject? value)
    {
        for (var i = 0; i < MaxResolveDepth && value is PdfReference reference; i++)
        {
            value = GetObject(reference.Number);
        }

        return value is PdfReference ? null : value;
    }

    /// <summary>Resolves a value to a dictionary (a stream yields its dictionary).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The dictionary, or <see langword="null"/>.</returns>
    public PdfDictionary? ResolveDictionary(PdfObject? value) => Resolve(value) switch
    {
        PdfDictionary d => d,
        PdfStream s => s.Dictionary,
        _ => null,
    };

    /// <summary>
    /// Returns whether a stream holds cross-reference data. The entries decide when the type is missing: PDFium leaves
    /// <c>/Type</c> out of the cross-reference stream of an incremental save.
    /// </summary>
    /// <param name="dictionary">The stream dictionary.</param>
    /// <returns>Whether it is a cross-reference stream.</returns>
    public static bool IsCrossReferenceStream(PdfDictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        return dictionary.ContainsKey("Type")
            ? dictionary.GetName("Type") == "XRef"
            : dictionary["W"] is PdfArray { Count: >= 3 } && dictionary["Size"] is PdfNumber && dictionary.ContainsKey("Root");
    }

    /// <summary>Returns whether a value only carries other objects: cross-reference data or an object stream.</summary>
    /// <param name="value">The value.</param>
    /// <returns>Whether it is such a container.</returns>
    public static bool IsContainer(PdfObject? value)
        => value is PdfStream { Dictionary: var d } && (d.GetName("Type") == "ObjStm" || IsCrossReferenceStream(d));

    /// <summary>Returns the document catalog.</summary>
    /// <returns>The catalog, or <see langword="null"/>.</returns>
    public PdfDictionary? GetCatalog() => ResolveDictionary(Trailer["Root"]);

    /// <summary>Returns the page dictionaries in document order.</summary>
    /// <returns>The pages.</returns>
    public IReadOnlyList<PdfDictionary> GetPages() => _pages ??= CollectPages();

    private List<PdfDictionary> CollectPages()
    {
        var pages = new List<PdfDictionary>();
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        if (GetCatalog() is { } catalog && ResolveDictionary(catalog["Pages"]) is { } root)
        {
            Walk(root, 0);
        }

        return pages;

        void Walk(PdfDictionary node, int depth)
        {
            if (depth > 64 || !visited.Add(node))
            {
                return;
            }

            if (Resolve(node["Kids"]) is PdfArray kids && node.GetName("Type") != "Page")
            {
                foreach (var kid in kids.Items)
                {
                    if (ResolveDictionary(kid) is { } child)
                    {
                        Walk(child, depth + 1);
                    }
                }
            }
            else
            {
                pages.Add(node);
            }
        }
    }

    /// <summary>Returns a page attribute, following <c>/Parent</c> inheritance.</summary>
    /// <param name="page">The page.</param>
    /// <param name="key">The key (Resources, MediaBox, CropBox, Rotate).</param>
    /// <returns>The resolved value, or <see langword="null"/>.</returns>
    public PdfObject? GetInherited(PdfDictionary page, string key)
    {
        var node = page;
        for (var depth = 0; node is not null && depth < 64; depth++)
        {
            if (Resolve(node[key]) is { } value && value is not PdfNull)
            {
                return value;
            }

            node = ResolveDictionary(node["Parent"]);
        }

        return null;
    }

    /// <summary>Returns the decoded, concatenated content of a page (streams separated by a newline).</summary>
    /// <param name="page">The page.</param>
    /// <param name="budget">The budget of the walk the content is read for, or <see langword="null"/> for one of its own.</param>
    /// <returns>The content, or <see langword="null"/> when a stream cannot be decoded or the content is too large.</returns>
    public byte[]? GetPageContent(PdfDictionary page, PdfWorkBudget? budget = null)
    {
        budget ??= PdfWorkBudget.ForContent(_data.Length, Cancellation);
        var contents = Resolve(page["Contents"]);
        var streams = contents switch
        {
            PdfStream s => [s],
            PdfArray a => a.Items.Select(Resolve).OfType<PdfStream>().ToList(),
            _ => new List<PdfStream>(),
        };
        using var output = new MemoryStream();
        foreach (var stream in streams)
        {
            var decoded = PdfFilters.Decode(stream, Resolve, budget);
            if (decoded is null || output.Length + decoded.Length > PdfFilters.MaxDecodedBytes)
            {
                return null;
            }

            output.Write(decoded);
            output.WriteByte((byte)'\n');
        }

        return output.ToArray();
    }

    private static string ReadHeaderVersion(byte[] data)
    {
        var limit = Math.Min(data.Length, 1024);
        var text = Encoding.Latin1.GetString(data, 0, limit);
        var index = text.IndexOf("%PDF-", StringComparison.Ordinal);
        if (index >= 0 && index + 8 <= text.Length && char.IsDigit(text[index + 5]) && text[index + 6] == '.' && char.IsDigit(text[index + 7]))
        {
            return text.Substring(index + 5, 3);
        }

        return "1.7";
    }

    private bool ParseCrossReferences()
    {
        var startxref = FindLast("startxref"u8);
        if (startxref < 0)
        {
            return false;
        }

        var lexer = CreateLexer(startxref + "startxref".Length);
        var offset = lexer.ReadInteger();
        if (offset <= 0 || offset >= _data.Length)
        {
            return false;
        }

        var visited = new HashSet<long>();
        var first = true;
        while (offset > 0 && offset < _data.Length && visited.Add(offset))
        {
            var section = ReadSection(offset);
            if (section is null)
            {
                // Without an older section its objects would silently be missing: scan the whole file for them instead.
                return false;
            }

            if (first)
            {
                Trailer = section;
                first = false;
            }
            else
            {
                // Older trailers only fill keys the newest one lacks (e.g. /Info or /ID kept from the original).
                foreach (var entry in section.Entries)
                {
                    if (!Trailer.ContainsKey(entry.Key) && entry.Key is not ("Prev" or "XRefStm"))
                    {
                        Trailer[entry.Key] = entry.Value;
                    }
                }
            }

            offset = section["Prev"] is PdfNumber prev ? prev.AsLong : 0;
        }

        return !first;
    }

    private PdfDictionary? ReadSection(long offset)
    {
        var lexer = CreateLexer((int)offset);
        if (lexer.TryKeyword("xref"))
        {
            return ReadClassicSection(lexer);
        }

        lexer.Position = (int)offset;
        return ReadStreamSection(lexer);
    }

    private PdfDictionary? ReadClassicSection(PdfLexer lexer)
    {
        var entries = new List<(int Number, XrefEntry Entry)>();
        while (true)
        {
            var save = lexer.Position;
            var start = lexer.ReadInteger();
            if (start < 0)
            {
                lexer.Position = save;
                break;
            }

            var count = lexer.ReadInteger();
            if (count < 0)
            {
                return null;
            }

            for (long i = 0; i < count; i++)
            {
                var field1 = lexer.ReadInteger();
                var field2 = lexer.ReadInteger();
                if (field1 < 0 || field2 < 0 || lexer.Next() != PdfTokenKind.Keyword || lexer.Text is not ("n" or "f"))
                {
                    return null;
                }

                var number = start + i;
                if (number > int.MaxValue)
                {
                    return null;
                }

                if (number > MaxObjectNumber)
                {
                    continue;
                }

                entries.Add(((int)number, lexer.Text == "n" && field1 > 0
                    ? new XrefEntry(1, field1, (int)field2, 0, 0)
                    : new XrefEntry(0, 0, 0, 0, 0)));
            }
        }

        if (!lexer.TryKeyword("trailer") || lexer.ReadObject() is not PdfDictionary trailer)
        {
            return null;
        }

        // Hybrid files: the /XRefStm entries of this section take precedence over its table entries.
        if (trailer["XRefStm"] is PdfNumber xrefStm && xrefStm.AsLong > 0 && xrefStm.AsLong < _data.Length)
        {
            ReadStreamSection(CreateLexer((int)xrefStm.AsLong));
        }

        foreach (var (number, entry) in entries)
        {
            _xref.TryAdd(number, entry);
        }

        return trailer;
    }

    private PdfDictionary? ReadStreamSection(PdfLexer lexer)
    {
        var number = lexer.ReadInteger();
        var generation = lexer.ReadInteger();
        if (number < 0 || generation < 0 || !lexer.TryKeyword("obj"))
        {
            return null;
        }

        if (ReadIndirectBody(lexer, (int)number) is not PdfStream stream || !IsCrossReferenceStream(stream.Dictionary))
        {
            return null;
        }

        var data = PdfFilters.Decode(stream, Resolve, _budget);
        if (data is null || stream.Dictionary["W"] is not PdfArray w || w.Count < 3)
        {
            return null;
        }

        var widths = w.Items.Take(3).Select(x => x is PdfNumber n ? (int)Math.Clamp(n.AsLong, 0, 8) : 0).ToArray();
        var size = stream.Dictionary["Size"] is PdfNumber s ? s.AsLong : 0;
        var index = stream.Dictionary["Index"] is PdfArray idx && idx.Count >= 2
            ? idx.Items.Select(x => x is PdfNumber n ? n.AsLong : 0).ToArray()
            : [0, size];
        var rowLength = widths.Sum();
        if (rowLength == 0)
        {
            return null;
        }

        var position = 0;
        for (var pair = 0; pair + 1 < index.Length; pair += 2)
        {
            for (long i = 0; i < index[pair + 1] && position + rowLength <= data.Length; i++)
            {
                _budget.Spend();
                var type = widths[0] == 0 ? 1 : ReadField(data, ref position, widths[0]);
                var f2 = ReadField(data, ref position, widths[1]);
                var f3 = ReadField(data, ref position, widths[2]);
                var objectNumber = index[pair] + i;
                if (objectNumber is < 0 or > MaxObjectNumber)
                {
                    continue;
                }

                var entry = type switch
                {
                    1 => new XrefEntry(1, f2, (int)f3, 0, 0),
                    2 => new XrefEntry(2, 0, 0, (int)f2, (int)f3),
                    _ => new XrefEntry(0, 0, 0, 0, 0),
                };
                _xref.TryAdd((int)objectNumber, entry);
            }
        }

        return stream.Dictionary;
    }

    private static long ReadField(byte[] data, ref int position, int width)
    {
        long value = 0;
        for (var i = 0; i < width; i++)
        {
            value = (value << 8) | data[position++];
        }

        return value;
    }

    private PdfObject? LoadAt(int number, long offset)
    {
        if (offset <= 0 || offset >= _data.Length)
        {
            return null;
        }

        var lexer = CreateLexer((int)offset);
        var parsedNumber = lexer.ReadInteger();
        var generation = lexer.ReadInteger();
        if (parsedNumber != number || generation < 0 || !lexer.TryKeyword("obj"))
        {
            return null;
        }

        return ReadIndirectBody(lexer, number) is { } value ? DecryptLoaded(value, number, (int)Math.Min(generation, int.MaxValue)) : null;
    }

    private PdfObject? ReadIndirectBody(PdfLexer lexer, int number)
    {
        var value = lexer.ReadObject();
        if (value is null or PdfKeyword)
        {
            return value is PdfKeyword { Text: "endobj" } ? PdfNull.Instance : null;
        }

        if (value is not PdfDictionary dictionary)
        {
            return value;
        }

        var save = lexer.Position;
        if (!lexer.TryKeyword("stream"))
        {
            lexer.Position = save;
            return dictionary;
        }

        var dataStart = lexer.Position;
        if (dataStart < _data.Length && _data[dataStart] == '\r')
        {
            dataStart++;
        }

        if (dataStart < _data.Length && _data[dataStart] == '\n')
        {
            dataStart++;
        }

        var length = -1L;
        var lengthValue = dictionary["Length"];
        if (lengthValue is PdfReference lengthRef && lengthRef.Number != number)
        {
            lengthValue = GetObject(lengthRef.Number);
        }

        if (lengthValue is PdfNumber n)
        {
            length = n.AsLong;
        }

        if (length >= 0 && dataStart + length <= _data.Length && IsEndStreamAt(dataStart + length))
        {
            return CreateStream((int)dataStart, (int)(dataStart + length));
        }

        // Missing or wrong /Length: search for the endstream keyword.
        var end = IndexOf("endstream"u8, dataStart);
        if (end < 0)
        {
            _budget.SpendBytes(_data.Length - dataStart);
            return null;
        }

        var dataEnd = end;
        if (dataEnd > dataStart && _data[dataEnd - 1] == '\n')
        {
            dataEnd--;
        }

        if (dataEnd > dataStart && _data[dataEnd - 1] == '\r')
        {
            dataEnd--;
        }

        return CreateStream(dataStart, dataEnd);

        // Streams of a sound file never overlap, so their copies add up to the file at most.
        PdfStream CreateStream(int from, int to)
        {
            _budget.SpendBytes(to - from);
            return new PdfStream(dictionary, _data.AsSpan(from, to - from).ToArray());
        }
    }

    private PdfLexer CreateLexer(int position) => new(_data, position, budget: _budget);

    private bool IsEndStreamAt(long position)
    {
        var p = (int)position;
        while (p < _data.Length && PdfLexer.IsWhite(_data[p]))
        {
            p++;
        }

        _budget.SpendBytes(p - position);
        return p + 9 <= _data.Length && _data.AsSpan(p, 9).SequenceEqual("endstream"u8);
    }

    private PdfObject? LoadCompressed(int streamNumber, int index, int number)
    {
        if (!_objectStreams.TryGetValue(streamNumber, out var objectStream))
        {
            var brokenBefore = _brokenChains;
            objectStream = LoadObjectStreamIndex(streamNumber);
            if (objectStream is not null || _brokenChains == brokenBefore)
            {
                _objectStreams[streamNumber] = objectStream;
            }
        }

        if (objectStream is null)
        {
            return null;
        }

        var position = -1;
        if (index >= 0 && index < objectStream.Numbers.Length && objectStream.Numbers[index] == number)
        {
            position = objectStream.Offsets[index];
        }
        else if (objectStream.Find(number) is { } found)
        {
            position = objectStream.Offsets[found];
        }

        if (position < 0 || position >= objectStream.Data.Length)
        {
            return null;
        }

        var lexer = new PdfLexer(objectStream.Data, position, budget: _budget);
        var value = lexer.ReadObject();
        return value is PdfKeyword ? null : value;
    }

    private ObjectStreamIndex? LoadObjectStreamIndex(int streamNumber)
    {
        if (GetObject(streamNumber) is not PdfStream stream || stream.Dictionary.GetName("Type") != "ObjStm")
        {
            return null;
        }

        var data = PdfFilters.Decode(stream, Resolve, _budget);
        if (data is null)
        {
            return null;
        }

        var count = Resolve(stream.Dictionary["N"]) is PdfNumber n ? (int)Math.Clamp(n.AsLong, 0, 1_000_000) : 0;
        var first = Resolve(stream.Dictionary["First"]) is PdfNumber f ? (int)Math.Clamp(f.AsLong, 0, data.Length) : 0;
        var lexer = new PdfLexer(data, 0, first, _budget);
        var numbers = new List<int>();
        var offsets = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var objectNumber = lexer.ReadInteger();
            var offset = lexer.ReadInteger();
            if (objectNumber < 0 || offset < 0)
            {
                break;
            }

            numbers.Add((int)Math.Min(objectNumber, int.MaxValue));
            offsets.Add((int)Math.Min(first + offset, int.MaxValue));
        }

        return new ObjectStreamIndex([.. numbers], [.. offsets], data);
    }

    private long? RecoveredOffset(int number)
    {
        _recoveredOffsets ??= ScanObjects();
        return _recoveredOffsets.TryGetValue(number, out var offset) ? offset : null;
    }

    private void Recover()
    {
        UsedRecovery = true;
        ResetProtection();
        _xref.Clear();
        ForgetObjects();
        _recoveredOffsets = ScanObjects();
        foreach (var (number, offset) in _recoveredOffsets)
        {
            _xref[number] = new XrefEntry(1, offset, 0, 0, 0);
        }

        var trailer = new PdfDictionary();
        var position = 0;
        while ((position = IndexOf("trailer"u8, position)) >= 0)
        {
            var lexer = CreateLexer(position + 7);
            if (lexer.ReadObject() is PdfDictionary dictionary)
            {
                foreach (var entry in dictionary.Entries)
                {
                    trailer[entry.Key] = entry.Value;
                }
            }

            position += 7;
        }

        // Cross-reference streams carry the trailer keys too.
        foreach (var number in _recoveredOffsets.Keys)
        {
            if (GetObject(number) is PdfStream { Dictionary: var d } && IsCrossReferenceStream(d))
            {
                foreach (var key in new[] { "Root", "Info", "ID", "Encrypt" })
                {
                    if (d[key] is { } value)
                    {
                        trailer[key] = value;
                    }
                }
            }
        }

        // The trailer names the encryption: unlock before looking into object streams, which are encrypted as a whole.
        Trailer = trailer;
        Unlock();

        // Objects inside object streams that have no top-level definition.
        foreach (var number in _recoveredOffsets.Keys.ToArray())
        {
            if (GetObject(number) is PdfStream { Dictionary: var d } && d.GetName("Type") == "ObjStm" && LoadObjectStreamIndex(number) is { } index)
            {
                _objectStreams[number] = index;
                for (var i = 0; i < index.Numbers.Length; i++)
                {
                    if (index.Numbers[i] <= MaxObjectNumber)
                    {
                        _xref.TryAdd(index.Numbers[i], new XrefEntry(2, 0, 0, number, i));
                    }
                }
            }
        }

        if (ResolveDictionary(trailer["Root"]) is not { } root || root.GetName("Type") is not (null or "Catalog"))
        {
            trailer["Root"] = null;
            foreach (var number in _xref.Keys.Order())
            {
                if (GetObject(number) is PdfDictionary d && d.GetName("Type") == "Catalog")
                {
                    trailer["Root"] = new PdfReference(number, GetGeneration(number));
                }
            }
        }

        trailer["Prev"] = null;
        trailer["XRefStm"] = null;
    }

    private void ForgetObjects()
    {
        _cache.Clear();
        _unreadable.Clear();
        _objectStreams.Clear();
    }

    private Dictionary<int, long> ScanObjects()
    {
        _budget.SpendBytes(_data.Length);
        var found = new Dictionary<int, long>();
        var data = _data;
        for (var i = 0; i + 3 < data.Length; i++)
        {
            // Match "<digits> <digits> obj" starting at a token boundary.
            if (data[i] < '0' || data[i] > '9' || (i > 0 && !PdfLexer.IsWhite(data[i - 1]) && !PdfLexer.IsDelimiter(data[i - 1])))
            {
                continue;
            }

            var p = i;
            long number = 0;
            while (p < data.Length && data[p] >= '0' && data[p] <= '9' && number < int.MaxValue)
            {
                number = (number * 10) + (data[p++] - '0');
            }

            var ws = p;
            while (p < data.Length && PdfLexer.IsWhite(data[p]))
            {
                p++;
            }

            if (p == ws || p >= data.Length || data[p] < '0' || data[p] > '9')
            {
                continue;
            }

            while (p < data.Length && data[p] >= '0' && data[p] <= '9')
            {
                p++;
            }

            ws = p;
            while (p < data.Length && PdfLexer.IsWhite(data[p]))
            {
                p++;
            }

            if (p == ws || p + 3 > data.Length || !data.AsSpan(p, 3).SequenceEqual("obj"u8))
            {
                continue;
            }

            if (p + 3 < data.Length && !PdfLexer.IsWhite(data[p + 3]) && !PdfLexer.IsDelimiter(data[p + 3]))
            {
                continue;
            }

            if (number <= MaxObjectNumber)
            {
                found[(int)number] = i;
            }

            i = p + 2;
        }

        return found;
    }

    private int FindLast(ReadOnlySpan<byte> needle) => _data.AsSpan().LastIndexOf(needle);

    private int IndexOf(ReadOnlySpan<byte> needle, int start)
    {
        if (start >= _data.Length)
        {
            return -1;
        }

        var index = _data.AsSpan(start).IndexOf(needle);
        return index < 0 ? -1 : start + index;
    }

    private readonly record struct XrefEntry(int Type, long Offset, int Generation, int StreamNumber, int Index);

    private sealed record ObjectStreamIndex(int[] Numbers, int[] Offsets, byte[] Data)
    {
        private Dictionary<int, int>? _byNumber;

        /// <summary>Returns where an object is when the cross-reference data names the wrong place.</summary>
        public int? Find(int number)
        {
            if (_byNumber is null)
            {
                _byNumber = [];
                for (var i = 0; i < Numbers.Length; i++)
                {
                    _byNumber.TryAdd(Numbers[i], i);
                }
            }

            return _byNumber.TryGetValue(number, out var index) ? index : null;
        }
    }
}
