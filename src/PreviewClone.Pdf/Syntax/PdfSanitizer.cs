using System.Text;
using PreviewClone.Pdf.Redaction;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// The garbage-collecting rewrite behind <c>PdfSaveOptions.Sanitize</c> (M2-DESIGN §4): reads any PDF (classic xref
/// tables, xref streams, hybrid files, object streams, incremental updates, or a damaged file via a full scan) and writes
/// a single-revision file with a classic xref table that contains <b>only</b> the objects reachable from the trailer.
/// Old content streams orphaned by redaction, superseded revisions and unreferenced objects are dropped.
/// </summary>
/// <remarks>
/// <para>
/// Redaction cooperates with the rewrite: every annotation the redactor removes is stamped with
/// <see cref="RedactedMarkerKey"/> before it leaves the page. Such dictionaries are <em>deleted</em> here even when other
/// objects still reference them (AcroForm <c>/Fields</c> and field <c>/Kids</c>, structure-tree <c>OBJR</c> entries and
/// <c>/ParentTree</c> number trees, <c>/IRT</c>, <c>/Popup</c>): references to them are removed from arrays (number- and
/// name-tree pairs as a whole), structure <c>OBJR</c> dictionaries pointing at them disappear, dictionary entries become
/// absent, and form fields left without any kid are deleted too. Page thumbnails (<c>/Thumb</c>) are always dropped, and
/// with <see cref="PdfSanitizeOptions.RedactedText"/> every text string that repeats redacted text (outline titles,
/// document information, structure <c>/Alt</c> / <c>/ActualText</c>, annotation contents ...) is scrubbed, an XMP
/// metadata stream that repeats it is removed (see <see cref="DocumentScrubber"/>), and a form field or annotation whose
/// value was scrubbed loses its stored appearance, which still shows the old value (viewers draw it again from the new one).
/// </para>
/// <para>
/// Objects are renumbered densely (generation 0) and every object stream is expanded into top-level objects.
/// An encrypted file is unlocked with <see cref="PdfSanitizeOptions.Password"/>, scrubbed like a plain one and written
/// encrypted again with the same key, <c>/Encrypt</c> dictionary and <c>/ID</c>, so both passwords and all permissions
/// stay as they were; <see cref="PdfSanitizeOptions.Protection"/> does the same for a plain input that was decrypted in
/// memory before.
/// </para>
/// <para>
/// Only when the key cannot be derived is an encrypted file rewritten without decryption: object numbers and generations
/// stay (the keys of strings and streams are derived from them), and its strings cannot be scrubbed
/// (<see cref="PdfSanitizeStatistics.TextScanSkipped"/>).
/// </para>
/// </remarks>
internal static class PdfSanitizer
{
    /// <summary>The private key the redactor writes into every annotation dictionary it removes.</summary>
    public const string RedactedMarkerKey = "PreviewCloneRedacted";

    private static readonly HashSet<string> s_trailerKeysToDrop =
        ["Size", "Prev", "XRefStm", "Type", "W", "Index", "Filter", "DecodeParms", "DP", "Length", "N", "First", "Extends"];

    /// <summary>The most values of one form field that are searched for redacted text (a choice field may hold several).</summary>
    private const int MaxFieldValues = 100_000;

    /// <summary>Array keys that hold key/value pairs (number and name trees).</summary>
    private static readonly HashSet<string> s_pairArrayKeys = ["Nums", "Names"];

    /// <summary>Rewrites a PDF keeping only reachable objects.</summary>
    /// <param name="input">The file bytes.</param>
    /// <param name="statistics">What the rewrite kept and dropped.</param>
    /// <returns>The sanitized file bytes.</returns>
    /// <exception cref="InvalidDataException">The input is not a readable PDF file.</exception>
    /// <exception cref="NotSupportedException">An encrypted file that cannot be unlocked stores reachable objects inside object streams.</exception>
    public static byte[] Rewrite(byte[] input, out PdfSanitizeStatistics statistics)
        => Rewrite(input, PdfSanitizeOptions.Default, out statistics);

    /// <summary>Rewrites a PDF keeping only reachable objects, deleting redacted annotations and scrubbing redacted text.</summary>
    /// <param name="input">The file bytes.</param>
    /// <param name="options">What else to remove.</param>
    /// <param name="statistics">What the rewrite kept and dropped.</param>
    /// <returns>The sanitized file bytes.</returns>
    /// <exception cref="InvalidDataException">The input is not a readable PDF file.</exception>
    /// <exception cref="NotSupportedException">
    /// An encrypted file that cannot be unlocked stores reachable objects inside object streams, or reading the file takes far
    /// more work than its size allows.
    /// </exception>
    public static byte[] Rewrite(byte[] input, PdfSanitizeOptions options, out PdfSanitizeStatistics statistics)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        var ct = options.Cancellation;
        var reader = PdfFileReader.Open(input, options.Password, PdfWorkBudget.ForObjects(input.Length, ct));
        var opaque = !reader.IsReadable;
        if (opaque && options.Protection is not null)
        {
            throw new InvalidDataException("The PDF is encrypted with a key that is not known, so it cannot be protected again.");
        }

        var protection = opaque ? null : options.Protection ?? reader.Protection;
        var matcher = opaque ? null : RedactedTextMatcher.Create(options.RedactedText);
        var counters = new Counters { TextScanSkipped = opaque, Cancellation = ct };
        var scrubber = new DocumentScrubber(reader, matcher, options.IsRedaction && !opaque);
        scrubber.Prepare();
        var deleted = FindDeleted(reader, scrubber, counters);
        var stale = FindStaleAppearances(reader, matcher is null ? null : scrubber, counters);
        var filtered = new Dictionary<int, PdfObject?>();

        // The catalog and the form as they are written: the scrubber may have replaced them.
        var catalog = reader.Trailer["Root"] is PdfReference rootReference ? scrubber.Replaced.GetValueOrDefault(rootReference.Number) ?? reader.GetCatalog() : null;
        var form = (catalog as PdfDictionary)?["AcroForm"] is PdfReference formReference
            ? scrubber.Replaced.GetValueOrDefault(formReference.Number) ?? reader.ResolveDictionary(formReference)
            : null;

        PdfObject? Filtered(int number)
        {
            if (!filtered.TryGetValue(number, out var value))
            {
                ct.ThrowIfCancellationRequested();
                value = deleted.Contains(number) || (scrubber.Replaced.GetValueOrDefault(number) ?? reader.GetObject(number)) is not { } original
                    ? null
                    : Filter(DropStaleAppearance(original), null, null, deleted, scrubber, options, counters);
                filtered[number] = value;
            }

            return value;
        }

        PdfObject DropStaleAppearance(PdfObject value)
        {
            if (value is not PdfDictionary dictionary || stale.Count == 0)
            {
                return value;
            }

            return stale.Contains(dictionary) ? Without(dictionary, "AP")
                : ReferenceEquals(dictionary, form) ? With(dictionary, "NeedAppearances", PdfBoolean.True)
                : ReferenceEquals(dictionary, catalog) && dictionary["AcroForm"] is PdfDictionary direct ? With(dictionary, "AcroForm", With(direct, "NeedAppearances", PdfBoolean.True))
                : value;
        }

        // Mark: breadth-first traversal from every reference in the trailer, through the filtered objects.
        var reachable = new SortedSet<int>();
        var queue = new Queue<int>();
        foreach (var (key, value) in reader.Trailer.Entries)
        {
            if (!s_trailerKeysToDrop.Contains(key) && !(key == "Encrypt" && !opaque))
            {
                Enqueue(value);
            }
        }

        while (queue.Count > 0)
        {
            var number = queue.Dequeue();
            switch (Filtered(number))
            {
                case PdfStream stream:
                    foreach (var (key, value) in stream.Dictionary.Entries)
                    {
                        if (key != "Length")
                        {
                            Enqueue(value);
                        }
                    }

                    break;
                case { } value:
                    Enqueue(value);
                    break;
            }
        }

        // Objects that cannot be written (missing, deleted, or cross-reference / object stream containers) are dropped and
        // every reference to them becomes null.
        var written = reachable.Where(n => Filtered(n) is { } o && !PdfFileReader.IsContainer(o)).ToList();
        if (opaque && written.Any(reader.IsCompressed))
        {
            throw new NotSupportedException("The encrypted PDF stores objects in object streams and cannot be sanitized without its key.");
        }

        var map = new Dictionary<int, (int Number, int Generation)>(written.Count);
        for (var i = 0; i < written.Count; i++)
        {
            map[written[i]] = opaque ? (written[i], reader.GetGeneration(written[i])) : (i + 1, 0);
        }

        (int Number, int Generation)? MapReference(PdfReference reference)
            => map.TryGetValue(reference.Number, out var target) ? target : null;

        var writer = new PdfFileWriter(options.HeaderVersion ?? reader.HeaderVersion, MapReference, input.Length, protection);
        var root = Resolve(reader.Trailer["Root"]) as PdfDictionary;
        var documentMetadata = root?["Metadata"] is PdfReference metadata ? metadata.Number : 0;
        foreach (var number in written)
        {
            ct.ThrowIfCancellationRequested();
            var target = map[number];
            writer.WriteObject(target.Number, target.Generation, Filtered(number)!, isDocumentMetadata: number == documentMetadata, reader.Resolve);
        }

        var trailer = new PdfDictionary();
        foreach (var (key, value) in reader.Trailer.Entries)
        {
            if (s_trailerKeysToDrop.Contains(key) || (key == "Encrypt" && !opaque))
            {
                continue;
            }

            // A direct /Info dictionary is scrubbed like an indirect one; references and /ID are copied.
            if (value is PdfDictionary direct && Filter(direct, key, null, deleted, scrubber, options, counters) is { } kept)
            {
                trailer[key] = kept;
            }
            else
            {
                trailer[key] = value;
            }
        }

        var output = writer.Finish(trailer);

        statistics = new PdfSanitizeStatistics(reader.ObjectNumbers.Count(), written.Count, reader.UsedRecovery)
        {
            RedactedObjectsDeleted = counters.MarkedDeleted,
            FieldsPruned = counters.FieldsPruned,
            StringsScrubbed = scrubber.TextsScrubbed,
            MetadataStreamsRemoved = scrubber.MetadataRemoved,
            ThumbnailsRemoved = counters.ThumbnailsRemoved,
            AppearancesDropped = counters.AppearancesDropped,
            TextScanSkipped = counters.TextScanSkipped,
            IsProtected = protection is not null,
            Notes = scrubber.Notes,
        };
        return output;

        PdfObject? Resolve(PdfObject? value) => value is PdfReference reference ? Filtered(reference.Number) : value;

        void Enqueue(PdfObject? value)
        {
            switch (value)
            {
                case PdfReference reference:
                    if (reachable.Add(reference.Number))
                    {
                        queue.Enqueue(reference.Number);
                    }

                    break;
                case PdfArray array:
                    foreach (var item in array.Items)
                    {
                        Enqueue(item);
                    }

                    break;
                case PdfDictionary dictionary:
                    foreach (var entry in dictionary.Entries)
                    {
                        Enqueue(entry.Value);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Finds the objects to delete: dictionaries carrying <see cref="RedactedMarkerKey"/>, form fields left without kids,
    /// indirect structure <c>OBJR</c> dictionaries pointing at deleted objects, and what the scrubber removes.
    /// </summary>
    private static HashSet<int> FindDeleted(PdfFileReader reader, DocumentScrubber scrubber, Counters counters)
    {
        var deleted = new HashSet<int>(scrubber.Removed);
        var objectReferences = new List<(int Number, int Target)>();
        foreach (var number in reader.ObjectNumbers)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            PdfObject? value;
            try
            {
                value = reader.GetObject(number);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            var dictionary = value switch
            {
                PdfDictionary d => d,
                PdfStream s => s.Dictionary,
                _ => null,
            };
            if (dictionary is null)
            {
                continue;
            }

            if (dictionary.ContainsKey(RedactedMarkerKey))
            {
                deleted.Add(number);
                counters.MarkedDeleted++;
            }
            else if (dictionary.GetName("Type") == "OBJR" && dictionary["Obj"] is PdfReference target)
            {
                objectReferences.Add((number, target.Number));
            }
        }

        if (deleted.Count == 0)
        {
            return deleted;
        }

        // A field whose every kid was redacted goes too (its /V is the redacted widget's value); repeat up the hierarchy.
        // A field is asked again after each of its kids, so the search goes on at the first kid that was still there.
        var firstKept = new Dictionary<int, int>();
        var pending = new Queue<int>(deleted);
        while (pending.Count > 0)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var number = pending.Dequeue();
            if (reader.ResolveDictionary(reader.GetObject(number)) is not { } dictionary
                || dictionary["Parent"] is not PdfReference parentReference
                || deleted.Contains(parentReference.Number)
                || reader.ResolveDictionary(parentReference) is not { } parent
                || reader.Resolve(parent["Kids"]) is not PdfArray kids
                || parent.GetName("Type") is "Pages" or "Annot")
            {
                continue;
            }

            var kid = firstKept.GetValueOrDefault(parentReference.Number);
            while (kid < kids.Count && kids[kid] is PdfReference r && deleted.Contains(r.Number))
            {
                kid++;
            }

            firstKept[parentReference.Number] = kid;
            if (kid == kids.Count)
            {
                deleted.Add(parentReference.Number);
                counters.FieldsPruned++;
                pending.Enqueue(parentReference.Number);
            }
        }

        foreach (var (number, target) in objectReferences)
        {
            if (deleted.Contains(target))
            {
                deleted.Add(number);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Finds the text boxes and form widgets whose stored appearance (<c>/AP</c>) shows text that is scrubbed from their
    /// contents, from the value or the choices of their field, or from their caption.
    /// </summary>
    private static HashSet<PdfDictionary> FindStaleAppearances(PdfFileReader reader, DocumentScrubber? scrubber, Counters counters)
    {
        var stale = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        if (scrubber is null)
        {
            return stale;
        }

        // Many widgets can share one value, so each value is searched once.
        var results = new Dictionary<PdfObject, bool>(ReferenceEqualityComparer.Instance);

        foreach (var number in reader.ObjectNumbers)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            PdfDictionary? dictionary;
            try
            {
                dictionary = reader.GetObject(number) as PdfDictionary;
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (dictionary is not null && dictionary.ContainsKey("AP") && !dictionary.ContainsKey(RedactedMarkerKey) && ShowsScrubbedText(dictionary))
            {
                stale.Add(dictionary);
                counters.AppearancesDropped++;
            }
        }

        return stale;

        bool ShowsScrubbedText(PdfDictionary annotation)
        {
            // Only these draw their text; a stamp or an ink drawing keeps its appearance whatever its note says.
            var subtype = annotation.GetName("Subtype");
            if (subtype == "FreeText" || (subtype == "Line" && reader.Resolve(annotation["Cap"]) is PdfBoolean { Value: true }))
            {
                return Matches(reader.Resolve(annotation["Contents"]), "Contents") || Matches(reader.Resolve(annotation["RC"]), "RC");
            }

            if (subtype != "Widget")
            {
                return false;
            }

            if (reader.ResolveDictionary(annotation["MK"]) is { } look
                && (Matches(reader.Resolve(look["CA"]), "CA") || Matches(reader.Resolve(look["RC"]), "RC") || Matches(reader.Resolve(look["AC"]), "AC")))
            {
                return true;
            }

            return Matches(Inherited(annotation, "V"), "V") || Matches(Inherited(annotation, "Opt"), "Opt");
        }

        PdfObject? Inherited(PdfDictionary? field, string key)
        {
            for (var depth = 0; field is not null && depth < 32; depth++)
            {
                if (reader.Resolve(field[key]) is { } value && value is not PdfNull)
                {
                    return value;
                }

                field = reader.ResolveDictionary(field["Parent"]);
            }

            return null;
        }

        // Long values are streams.
        bool Matches(PdfObject? value, string key)
        {
            if (value is PdfStream stream)
            {
                return scrubber.Matches(stream);
            }

            if (value is not (PdfString or PdfArray))
            {
                return false;
            }

            if (!results.TryGetValue(value, out var result))
            {
                result = value is PdfString text ? scrubber.Matches(text, key) : MatchesAny((PdfArray)value, key);
                results[value] = result;
            }

            return result;
        }

        // The value of a choice field is an array of strings. An array may hold itself, directly or through others.
        bool MatchesAny(PdfArray value, string key)
        {
            var visited = new HashSet<PdfArray>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<PdfArray>([value]);
            var count = 0;
            while (pending.TryPop(out var array))
            {
                if (!visited.Add(array))
                {
                    continue;
                }

                foreach (var item in array.Items)
                {
                    reader.Cancellation.ThrowIfCancellationRequested();
                    if (++count > MaxFieldValues)
                    {
                        return true; // Too much to search: the appearance goes, and viewers draw it again.
                    }

                    switch (reader.Resolve(item))
                    {
                        case PdfString text when Matches(text, key):
                            return true;
                        case PdfArray inner:
                            pending.Push(inner);
                            break;
                    }
                }
            }

            return false;
        }
    }

    private static PdfDictionary Without(PdfDictionary dictionary, string key)
    {
        var copy = new PdfDictionary();
        foreach (var (name, value) in dictionary.Entries)
        {
            if (name != key)
            {
                copy[name] = value;
            }
        }

        return copy;
    }

    private static PdfDictionary With(PdfDictionary dictionary, string key, PdfObject value)
    {
        var copy = Without(dictionary, key);
        copy[key] = value;
        return copy;
    }

    /// <summary>Returns a filtered copy of a value, or <see langword="null"/> when the value itself is removed.</summary>
    private static PdfObject? Filter(PdfObject value, string? key, PdfDictionary? owner, HashSet<int> deleted, DocumentScrubber scrubber, PdfSanitizeOptions options, Counters counters)
    {
        switch (value)
        {
            case PdfReference reference:
                return deleted.Contains(reference.Number) ? null : reference;
            case PdfString text:
                counters.Cancellation.ThrowIfCancellationRequested();
                return scrubber.Scrub(text, key, owner);
            case PdfName name:
                return scrubber.Rename(name, key, owner);
            case PdfArray array when DocumentScrubber.IsColourTable(array):
                return array;
            case PdfArray array:
            {
                var items = new List<PdfObject>(array.Count);
                if (key is not null && s_pairArrayKeys.Contains(key) && array.Count % 2 == 0)
                {
                    for (var i = 0; i < array.Count; i += 2)
                    {
                        if (Filter(array[i + 1], null, null, deleted, scrubber, options, counters) is { } item)
                        {
                            items.Add(array[i]);
                            items.Add(item);
                        }
                    }
                }
                else
                {
                    foreach (var element in array.Items)
                    {
                        if (Filter(element, null, null, deleted, scrubber, options, counters) is { } item)
                        {
                            items.Add(item);
                        }
                    }
                }

                return new PdfArray(items);
            }

            case PdfDictionary dictionary:
                if (dictionary.GetName("Type") == "OBJR" && dictionary["Obj"] is PdfReference target && deleted.Contains(target.Number))
                {
                    return null;
                }

                return FilterDictionary(dictionary, deleted, scrubber, options, counters);
            case PdfStream stream:
                return new PdfStream(FilterDictionary(stream.Dictionary, deleted, scrubber, options, counters, isStream: true), stream.RawData);
            default:
                return value;
        }
    }

    private static PdfDictionary FilterDictionary(PdfDictionary dictionary, HashSet<int> deleted, DocumentScrubber scrubber, PdfSanitizeOptions options, Counters counters, bool isStream = false)
    {
        var result = new PdfDictionary();
        foreach (var (key, entry) in dictionary.Entries)
        {
            if (key == RedactedMarkerKey)
            {
                continue;
            }

            if (key == "Thumb" && options.DropThumbnails)
            {
                counters.ThumbnailsRemoved++;
                continue;
            }

            if (key == "PieceInfo" && scrubber.IsPrivateCopy(entry))
            {
                continue;
            }

            // The names a tree node says it holds are not text of their own (a tree with a changed name has no such nodes).
            if (key == "Limits")
            {
                result[key] = entry;
                continue;
            }

            // Stream dictionaries keep their filter parameters and lengths verbatim (the data is copied as is).
            if (isStream && key is "Length" or "Filter" or "DecodeParms" or "DP")
            {
                result[key] = entry;
                continue;
            }

            if (Filter(entry, key, dictionary, deleted, scrubber, options, counters) is { } kept)
            {
                result[key] = kept;
            }
        }

        return result;
    }

    private sealed class Counters
    {
        public int MarkedDeleted { get; set; }

        public int FieldsPruned { get; set; }

        public int ThumbnailsRemoved { get; set; }

        public int AppearancesDropped { get; set; }

        public bool TextScanSkipped { get; init; }

        public CancellationToken Cancellation { get; init; }
    }
}

/// <summary>What a sanitized rewrite removes beyond unreachable objects.</summary>
internal sealed record PdfSanitizeOptions
{
    /// <summary>Gets the default options (thumbnails dropped, no text scrubbing).</summary>
    public static PdfSanitizeOptions Default { get; } = new();

    /// <summary>Gets the text removed by redaction; text strings and XMP packets repeating it are scrubbed.</summary>
    public IReadOnlyList<string> RedactedText { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether content was redacted: pictures of pages in the metadata and private data of other
    /// programs, which may show the page as it was, are dropped, even when no text was removed.
    /// </summary>
    public bool IsRedaction { get; init; }

    /// <summary>Gets a value indicating whether page thumbnails (<c>/Thumb</c>) are dropped (they show the old page).</summary>
    public bool DropThumbnails { get; init; } = true;

    /// <summary>Gets the password an encrypted input was opened with (<see langword="null"/>: it opens without one).</summary>
    public string? Password { get; init; }

    /// <summary>
    /// Gets the protection to write the file with when the input is a copy of an encrypted document that was decrypted in
    /// memory (<see cref="PdfPlainCopy"/>). An encrypted input keeps its own protection without this.
    /// </summary>
    public PdfProtection? Protection { get; init; }

    /// <summary>Gets the token that stops the rewrite.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Gets the version for the file header, or <see langword="null"/> to keep the input's.</summary>
    public string? HeaderVersion { get; init; }
}

/// <summary>What a sanitized rewrite kept.</summary>
/// <param name="ObjectsRead">The number of in-use objects in the input's cross-reference data.</param>
/// <param name="ObjectsWritten">The number of reachable objects written.</param>
/// <param name="UsedRecovery">Whether the input's cross-reference data had to be rebuilt by scanning.</param>
internal sealed record PdfSanitizeStatistics(int ObjectsRead, int ObjectsWritten, bool UsedRecovery)
{
    /// <summary>Gets the number of objects dropped.</summary>
    public int ObjectsDropped => Math.Max(0, ObjectsRead - ObjectsWritten);

    /// <summary>Gets the number of redacted annotation dictionaries deleted although other objects referenced them.</summary>
    public int RedactedObjectsDeleted { get; init; }

    /// <summary>Gets the number of form fields deleted because every kid was redacted.</summary>
    public int FieldsPruned { get; init; }

    /// <summary>Gets the number of text strings rewritten because they repeated redacted text.</summary>
    public int StringsScrubbed { get; init; }

    /// <summary>Gets the number of XMP metadata streams removed because they repeated redacted text.</summary>
    public int MetadataStreamsRemoved { get; init; }

    /// <summary>Gets the number of page thumbnails dropped.</summary>
    public int ThumbnailsRemoved { get; init; }

    /// <summary>Gets the number of stored appearances dropped because they showed a scrubbed value.</summary>
    public int AppearancesDropped { get; init; }

    /// <summary>Gets a value indicating whether strings and streams could not be inspected or scrubbed (the file is encrypted and its key is not known).</summary>
    public bool TextScanSkipped { get; init; }

    /// <summary>Gets what the user has to know about things that were removed although they may have been harmless.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Gets a value indicating whether the file was written encrypted with the original document's key.</summary>
    public bool IsProtected { get; init; }
}
