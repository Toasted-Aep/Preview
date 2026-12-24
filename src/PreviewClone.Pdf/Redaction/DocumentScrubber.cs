using System.Globalization;
using System.IO.Compression;
using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Removes redacted text from the places of a PDF file that are not page content, while <see cref="PdfSanitizer"/> writes the
/// file again: text strings, text streams, rich text, XMP packets, XFA forms and named destinations. What cannot be cleaned is
/// removed as a whole, and <see cref="Notes"/> tells the user when that took something that may have been harmless.
/// </summary>
internal sealed class DocumentScrubber
{
    /// <summary>The largest XMP packet that is inspected (they have some kilobytes); a larger one is removed unread.</summary>
    private const int MaxMetadataBytes = 32 * 1024 * 1024;

    /// <summary>How deep the private data of a program is looked through for streams.</summary>
    private const int MaxPrivateDepth = 5;

    private const string NewNamePrefix = "redacted-";

    /// <summary>Entries that hold a text string or, for long texts, a stream with one.</summary>
    private static readonly HashSet<string> s_textStreamKeys = ["V", "DV", "RC", "RV", "JS"];

    /// <summary>Entries whose strings are no text, but identifiers, codes or digests: changing them would break the file.</summary>
    private static readonly HashSet<string> s_technicalKeys =
        ["ID", "O", "U", "OE", "UE", "Perms", "Cert", "Registry", "Ordering", "Panose", "CharSet", "CheckSum", "DA", "Lang", "Filter"];

    private readonly PdfFileReader _reader;
    private readonly RedactedTextMatcher? _matcher;
    private readonly bool _isRedaction;
    private readonly PdfWorkBudget _budget;
    private readonly Dictionary<string, byte[]> _destinations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _destinationNames = new(StringComparer.Ordinal);
    private readonly HashSet<PdfStream> _scrubbedStreams = new(ReferenceEqualityComparer.Instance);
    private int _newNames;

    /// <summary>Initializes a scrubber.</summary>
    /// <param name="reader">The file, readable (plain or unlocked).</param>
    /// <param name="matcher">Finds the redacted text, or <see langword="null"/> when no text was redacted.</param>
    /// <param name="isRedaction">Whether content was redacted, so pictures and private data that show the old pages have to go.</param>
    public DocumentScrubber(PdfFileReader reader, RedactedTextMatcher? matcher, bool isRedaction)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _reader = reader;
        _matcher = matcher;
        _isRedaction = isRedaction || matcher is not null;
        _budget = PdfWorkBudget.ForContent(reader.Data.Length, reader.Cancellation);
    }

    /// <summary>Gets the objects with a new value, by their number.</summary>
    public Dictionary<int, PdfObject> Replaced { get; } = [];

    /// <summary>Gets the objects that have to go, by their number.</summary>
    public HashSet<int> Removed { get; } = [];

    /// <summary>Gets what the user has to know about, in sentences.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Gets the number of text strings, text streams and names that were changed.</summary>
    public int TextsScrubbed { get; private set; }

    /// <summary>Gets the number of XMP packets that were removed.</summary>
    public int MetadataRemoved { get; private set; }

    /// <summary>Returns whether the string of an entry is text, and not an identifier or a code.</summary>
    /// <param name="key">The key of the entry, or <see langword="null"/> for an item of an array.</param>
    /// <param name="value">The string.</param>
    /// <returns>Whether it is text.</returns>
    public static bool IsText(string? key, PdfString value)
        => (key is null || !s_technicalKeys.Contains(key))
            && !(key is "CreationDate" or "ModDate" or "M" or "LastModified" && value.Bytes is [(byte)'D', (byte)':', >= (byte)'0' and <= (byte)'9', ..]);

    /// <summary>Returns whether an array is an indexed colour space, whose last item is a table of colours.</summary>
    /// <param name="array">The array.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsColourTable(PdfArray array) => array.Count == 4 && array[0] is PdfName { Value: "Indexed" or "I" };

    /// <summary>Decides what happens to everything that is not a string of a single object. Call it before anything else.</summary>
    public void Prepare()
    {
        if (!_isRedaction)
        {
            return;
        }

        var packets = new SortedSet<int>();
        var texts = new SortedDictionary<int, string>();
        foreach (var number in _reader.ObjectNumbers)
        {
            if (Read(number) is { } value)
            {
                Survey(number, value, packets, texts);
            }
        }

        foreach (var number in packets)
        {
            if (Read(number) is PdfStream packet)
            {
                JudgePacket(number, packet);
            }
        }

        if (_matcher is null)
        {
            return;
        }

        foreach (var (number, key) in texts)
        {
            if (Read(number) is PdfStream text)
            {
                ScrubTextStream(number, text, key);
            }
        }

        ScrubForm();
        RenameDestinations();
        ScrubInformationKeys();
    }

    /// <summary>Removes redacted text from a string.</summary>
    /// <param name="value">The string.</param>
    /// <param name="key">The key of the entry that holds it, or <see langword="null"/> for an item of an array.</param>
    /// <param name="owner">The dictionary of the entry, or <see langword="null"/>.</param>
    /// <returns>The string, or <see langword="null"/> when the entry has to go.</returns>
    public PdfString? Scrub(PdfString value, string? key, PdfDictionary? owner)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_matcher is null || !IsText(key, value) || (key == "Contents" && owner is not null && PdfStandardSecurity.IsSignature(owner)))
        {
            return value;
        }

        if (key == "Dest" || (key == "D" && owner?.GetName("S") == "GoTo"))
        {
            if (_destinations.TryGetValue(Encoding.Latin1.GetString(value.Bytes), out var renamed))
            {
                return new PdfString(renamed, wasHex: false);
            }
        }

        if (ScrubText(value.Bytes, key) is not (true, var text))
        {
            return value;
        }

        TextsScrubbed++;
        return text is null ? null : new PdfString(PdfTextEncoding.Encode(text), wasHex: false);
    }

    /// <summary>Returns the new name of a destination that is referred to by name (PDF 1.1).</summary>
    /// <param name="value">The name.</param>
    /// <param name="key">The key of the entry that holds it.</param>
    /// <param name="owner">The dictionary of the entry, or <see langword="null"/>.</param>
    /// <returns>The name.</returns>
    public PdfName Rename(PdfName value, string? key, PdfDictionary? owner)
    {
        ArgumentNullException.ThrowIfNull(value);
        return key != "Dest" && !(key == "D" && owner?.GetName("S") == "GoTo") ? value
            : _destinationNames.TryGetValue(value.Value, out var renamed) ? new PdfName(renamed)
            : _matcher is not null && MatchesName(value.Value) ? new PdfName(NewName()) // Leads nowhere, before and after.
            : value;
    }

    /// <summary>Returns whether a string or an array of strings shows redacted text.</summary>
    /// <param name="value">The value.</param>
    /// <param name="key">The key of its entry.</param>
    /// <returns>Whether it does.</returns>
    public bool Matches(PdfString value, string? key)
    {
        ArgumentNullException.ThrowIfNull(value);
        return _matcher is not null && ScrubText(value.Bytes, key).Changed;
    }

    /// <summary>Returns whether redacted text was removed from a text stream.</summary>
    /// <param name="value">The stream as the file had it.</param>
    /// <returns>Whether it was.</returns>
    public bool Matches(PdfStream value) => _scrubbedStreams.Contains(value);

    /// <summary>Returns whether private data of a program (<c>/PieceInfo</c>) goes, because it may hold the original pages.</summary>
    /// <param name="value">The value of the entry.</param>
    /// <returns>Whether it does.</returns>
    public bool IsPrivateCopy(PdfObject value)
    {
        try
        {
            if (!_isRedaction || !HoldsStreams(value, 0))
            {
                return false;
            }
        }
        catch (NotSupportedException)
        {
            // Too much to look through: it goes.
        }

        const string note = "Private data of the program that made the PDF was removed, because it can hold the original content.";
        if (!Notes.Contains(note))
        {
            Notes.Add(note);
        }

        return true;
    }

    private static byte[] Compress(byte[] data)
    {
        var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>Returns a stream with new data. It is compressed, except for XMP packets, which other programs look for in the raw file.</summary>
    private static PdfStream WithData(PdfStream stream, byte[] data, bool compress = true)
    {
        var dictionary = new PdfDictionary();
        foreach (var (key, value) in stream.Dictionary.Entries)
        {
            if (key is not ("Filter" or "DecodeParms" or "DP" or "DL" or "Length" or "F" or "FFilter" or "FDecodeParms"))
            {
                dictionary[key] = value;
            }
        }

        if (compress)
        {
            dictionary["Filter"] = new PdfName("FlateDecode");
        }

        return new PdfStream(dictionary, compress ? Compress(data) : data);
    }

    private PdfObject? Read(int number)
    {
        _reader.Cancellation.ThrowIfCancellationRequested();
        try
        {
            return _reader.GetObject(number);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private byte[]? Decode(PdfStream stream, int maxBytes = PdfFilters.MaxDecodedBytes)
    {
        try
        {
            return PdfFilters.Decode(stream, _reader.Resolve, _budget, maxBytes);
        }
        catch (NotSupportedException)
        {
            return null; // The file holds more such data than can be inspected.
        }
    }

    /// <summary>Finds the streams that hold XMP packets or text, by their own type and by the entries that refer to them.</summary>
    private void Survey(int number, PdfObject value, SortedSet<int> packets, SortedDictionary<int, string> texts)
    {
        if (value is PdfStream { Dictionary: var top } && top.GetName("Type") == "Metadata")
        {
            packets.Add(number);
        }

        var pending = new Stack<PdfObject>([value]);
        while (pending.TryPop(out var item))
        {
            var dictionary = item switch
            {
                PdfDictionary d => d,
                PdfStream s => s.Dictionary,
                _ => null,
            };
            if (item is PdfArray array)
            {
                array.Items.ForEach(pending.Push);
            }

            if (dictionary is null)
            {
                continue;
            }

            foreach (var (key, entry) in dictionary.Entries)
            {
                if (entry is not PdfReference reference)
                {
                    pending.Push(entry);
                }
                else if (key == "Metadata")
                {
                    packets.Add(reference.Number);
                }
                else if (s_textStreamKeys.Contains(key))
                {
                    texts.TryAdd(reference.Number, key);
                }
            }
        }
    }

    /// <summary>Keeps a packet that is harmless, and removes one that repeats redacted text or cannot be read.</summary>
    private void JudgePacket(int number, PdfStream stream)
    {
        var packet = Decode(stream, MaxMetadataBytes);
        if (packet is not null && packet.AsSpan().IndexOfAnyExcept(" \n\r\0"u8) < 0)
        {
            return; // Empty.
        }

        XmlText? xml = null;
        try
        {
            xml = packet is null ? null : XmlText.TryRead(packet, _budget);
        }
        catch (NotSupportedException)
        {
            // As above: more data than can be inspected.
        }

        if (xml is null)
        {
            Removed.Add(number);
            MetadataRemoved++;
            const string note = "Metadata of the PDF could not be read, so it was removed: it may have repeated the redacted text.";
            if (!Notes.Contains(note))
            {
                Notes.Add(note);
            }
        }
        else if (_matcher?.Matches(xml) == true)
        {
            Removed.Add(number);
            MetadataRemoved++;
        }
        else if (xml.HoldsPictures)
        {
            // A small picture of a page shows what the page showed before the redaction.
            if (XmlScrubber.RemovePictures(XmlText.DecodeText(packet!)!) is { } clean)
            {
                Replaced[number] = WithData(stream, Encoding.UTF8.GetBytes(clean), compress: false);
            }
            else
            {
                Removed.Add(number);
                MetadataRemoved++;
            }
        }
    }

    private void ScrubTextStream(int number, PdfStream stream, string key)
    {
        if (Decode(stream) is { } data && ScrubText(data, key) is (true, var text))
        {
            Replaced[number] = WithData(stream, PdfTextEncoding.Encode(text ?? string.Empty));
            _scrubbedStreams.Add(stream);
            TextsScrubbed++;
        }
    }

    /// <summary>Removes redacted text from the bytes of a text string; the text is <see langword="null"/> when nothing can be kept.</summary>
    private (bool Changed, string? Text) ScrubText(byte[] bytes, string? key)
    {
        foreach (var reading in PdfTextEncoding.Readings(bytes))
        {
            if (key is "RC" or "RV" && XmlText.TryRead(reading) is { } xml)
            {
                if (_matcher!.Matches(xml))
                {
                    return (true, XmlScrubber.RemoveText(reading, _matcher));
                }

                continue;
            }

            if (_matcher!.TryScrub(reading, out var scrubbed))
            {
                return (true, scrubbed);
            }
        }

        return (false, null);
    }

    /// <summary>Cleans the XFA description of the form, which repeats the values and captions of the fields.</summary>
    private void ScrubForm()
    {
        if (_reader.GetCatalog() is not { } catalog || _reader.ResolveDictionary(catalog["AcroForm"]) is not { } form || form["XFA"] is not { } entry)
        {
            return;
        }

        // Either one stream, or pairs of a name and a part of the document.
        var parts = _reader.Resolve(entry) is PdfArray array ? array.Items.Where((_, i) => i % 2 == 1).ToList() : [entry];
        var streams = parts.Select(p => (Number: p is PdfReference r ? r.Number : 0, Stream: _reader.Resolve(p) as PdfStream)).ToList();
        var data = streams.Select(s => s.Stream is null ? null : Decode(s.Stream)).ToList();
        var texts = data.Select(d => d is null ? null : XmlText.DecodeText(d)).ToList();
        var document = texts.Contains(null) ? null : string.Concat(texts);
        var xml = document is null ? null : TryRead(document);
        if (xml is not null && !_matcher!.Matches(xml))
        {
            return;
        }

        var clean = xml is null ? null : XmlScrubber.RemoveText(document!, _matcher!);
        var number = streams.Count == 0 ? 0 : streams[0].Number;
        var formWithout = new PdfDictionary();
        foreach (var (key, value) in form.Entries)
        {
            if (key != "XFA")
            {
                formWithout[key] = value;
            }
            else if (clean is not null && number > 0)
            {
                // The parts become one document, which every reader accepts as well.
                formWithout[key] = new PdfReference(number, 0);
                Replaced[number] = WithData(streams[0].Stream!, Encoding.UTF8.GetBytes(clean));
                TextsScrubbed++;
            }
        }

        if (!formWithout.ContainsKey("XFA"))
        {
            Notes.Add(xml is null
                ? "The XFA description of the form could not be read, so it was removed: it may have repeated the redacted text."
                : "The XFA description of the form repeated the redacted text and was removed.");
        }

        Replace(catalog["AcroForm"], formWithout, "AcroForm");
    }

    private XmlText? TryRead(string document)
    {
        try
        {
            return XmlText.TryRead(document, _budget);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Gives entries of name trees whose name repeats redacted text a neutral name; links to them keep working.</summary>
    private void RenameDestinations()
    {
        if (_reader.GetCatalog() is not { } catalog)
        {
            return;
        }

        if (_reader.ResolveDictionary(catalog["Names"]) is { } names)
        {
            var result = new PdfDictionary();
            var changed = false;
            foreach (var (key, tree) in names.Entries)
            {
                var clean = _reader.ResolveDictionary(tree) is { } root ? RenameTree(root, key == "Dests") : null;
                result[key] = clean ?? tree;
                changed |= clean is not null;
            }

            if (changed)
            {
                Replace(catalog["Names"], result, "Names");
            }
        }

        if (_reader.ResolveDictionary(catalog["Dests"]) is { } old && old.Entries.Any(e => MatchesName(e.Key)))
        {
            var result = new PdfDictionary();
            foreach (var (key, value) in old.Entries)
            {
                var name = key;
                if (MatchesName(key))
                {
                    do
                    {
                        name = NewName();
                    }
                    while (old.ContainsKey(name));

                    _destinationNames[key] = name;
                    TextsScrubbed++;
                }

                result[name] = value;
            }

            Replace(catalog["Dests"], result, "Dests");
        }
    }

    /// <summary>Returns a tree with one node and the entries in the new order, or <see langword="null"/> when no name has to change.</summary>
    private PdfDictionary? RenameTree(PdfDictionary root, bool isDestinations)
    {
        var entries = new List<(byte[] Key, PdfObject Value)>();
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<PdfDictionary>([root]);
        while (pending.TryDequeue(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            if (_reader.Resolve(node["Names"]) is PdfArray pairs)
            {
                for (var i = 0; i + 1 < pairs.Count; i += 2)
                {
                    if (_reader.Resolve(pairs[i]) is PdfString key)
                    {
                        entries.Add((key.Bytes, pairs[i + 1]));
                    }
                }
            }

            if (_reader.Resolve(node["Kids"]) is PdfArray kids)
            {
                foreach (var kid in kids.Items)
                {
                    if (_reader.ResolveDictionary(kid) is { } child)
                    {
                        pending.Enqueue(child);
                    }
                }
            }
        }

        var used = entries.Select(e => Encoding.Latin1.GetString(e.Key)).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        for (var i = 0; i < entries.Count; i++)
        {
            _reader.Cancellation.ThrowIfCancellationRequested();
            if (!PdfTextEncoding.Readings(entries[i].Key).Any(_matcher!.Matches))
            {
                continue;
            }

            string name;
            do
            {
                name = NewName();
            }
            while (!used.Add(name));

            var bytes = Encoding.ASCII.GetBytes(name);
            if (isDestinations)
            {
                _destinations[Encoding.Latin1.GetString(entries[i].Key)] = bytes;
            }

            entries[i] = (bytes, entries[i].Value);
            changed = true;
            TextsScrubbed++;
        }

        if (!changed)
        {
            return null;
        }

        entries.Sort((a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        var flat = new List<PdfObject>(entries.Count * 2);
        foreach (var (key, value) in entries)
        {
            flat.Add(new PdfString(key, wasHex: false));
            flat.Add(value);
        }

        return new PdfDictionary { ["Names"] = new PdfArray(flat) };
    }

    private string NewName() => NewNamePrefix + (++_newNames).ToString(CultureInfo.InvariantCulture);

    /// <summary>Removes properties of the document whose own name repeats redacted text.</summary>
    private void ScrubInformationKeys()
    {
        if (_reader.Trailer["Info"] is not PdfReference reference || _reader.GetObject(reference.Number) is not PdfDictionary information
            || !information.Entries.Any(e => MatchesName(e.Key)))
        {
            return;
        }

        var result = new PdfDictionary();
        foreach (var (key, value) in information.Entries)
        {
            if (!MatchesName(key) || key is "Title" or "Author" or "Subject" or "Keywords" or "Creator" or "Producer" or "CreationDate" or "ModDate" or "Trapped")
            {
                result[key] = value;
            }
            else
            {
                TextsScrubbed++;
            }
        }

        Replaced[reference.Number] = result;
    }

    private bool MatchesName(string name) => PdfTextEncoding.Readings(Encoding.Latin1.GetBytes(name)).Any(_matcher!.Matches);

    /// <summary>Puts a new dictionary in the place of one that the catalog holds or refers to.</summary>
    private void Replace(PdfObject? entry, PdfDictionary value, string key)
    {
        if (entry is PdfReference reference)
        {
            Replaced[reference.Number] = value;
        }
        else if (_reader.Trailer["Root"] is PdfReference root)
        {
            var catalog = new PdfDictionary();
            foreach (var (name, old) in ((PdfDictionary)Replaced.GetValueOrDefault(root.Number, _reader.GetCatalog()!)).Entries)
            {
                catalog[name] = name == key ? value : old;
            }

            Replaced[root.Number] = catalog;
        }
    }

    private bool HoldsStreams(PdfObject? value, int depth)
    {
        _budget.Spend();
        if (depth > MaxPrivateDepth)
        {
            return true;
        }

        return _reader.Resolve(value) switch
        {
            PdfStream => true,
            PdfArray array => array.Items.Any(i => HoldsStreams(i, depth + 1)),
            PdfDictionary dictionary => dictionary.Entries.Any(e => e.Key is not ("P" or "Parent") && HoldsStreams(e.Value, depth + 1)),
            _ => false,
        };
    }
}
