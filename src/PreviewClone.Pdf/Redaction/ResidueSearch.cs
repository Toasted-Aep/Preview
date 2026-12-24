using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>What <see cref="ResidueSearch"/> found in a written file.</summary>
/// <param name="Pieces">How many pieces of the removed text still occur.</param>
/// <param name="Pages">The numbers of the pages that show some of them.</param>
/// <param name="HiddenPlaces">The other places that hold some of them, in words for the user.</param>
/// <param name="Unsearched">The places that could not be searched, in words for the user.</param>
internal sealed record ResidueReport(int Pieces, IReadOnlyList<int> Pages, IReadOnlyList<string> HiddenPlaces, IReadOnlyList<string> Unsearched);

/// <summary>
/// Searches a written file for text that a redaction removed, in everything it holds: what the pages show, text strings,
/// names, metadata, forms, scripts, attached files and all other data. It uses the same comparison as the scrubber
/// (<see cref="RedactedTextMatcher"/>) but no other part of it, and it names the places it cannot look into.
/// </summary>
internal sealed partial class ResidueSearch
{
    /// <summary>How much a run has to say to be found in a name, in bits: six letters.</summary>
    private const double MinNameInformation = 25;

    /// <summary>The most places of one kind that are named.</summary>
    private const int MaxNamedPlaces = 5;

    /// <summary>Entries with a dictionary whose keys an author or a program chose.</summary>
    private static readonly HashSet<string> s_namedEntries = ["Dests", "XObject", "Font", "ExtGState", "ColorSpace", "Pattern", "Shading", "Properties", "Colorants", "N", "R", "D"];

    private readonly PdfFileReader _reader;
    private readonly RedactedTextMatcher? _matcher;
    private readonly PdfWorkBudget _budget;
    private readonly HashSet<int> _found = [];
    private readonly HashSet<int> _shown = [];
    private readonly HashSet<string> _places = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsearched = new(StringComparer.Ordinal);

    // What the streams of the file are, by object number.
    private readonly Dictionary<int, string> _attachments = [];
    private readonly HashSet<int> _packets = [];
    private readonly HashSet<int> _scripts = [];
    private readonly HashSet<int> _texts = [];
    private readonly HashSet<int> _formParts = [];
    private readonly HashSet<int> _syntax = [];
    private readonly double _chanceLimit;

    private ResidueSearch(PdfFileReader reader, RedactedTextMatcher? matcher, PdfWorkBudget budget)
    {
        _reader = reader;
        _matcher = matcher;
        _budget = budget;
        _chanceLimit = matcher?.GetChanceLimit(reader.Data.Length) ?? 0;
    }

    /// <summary>Searches a file.</summary>
    /// <param name="reader">The file, readable.</param>
    /// <param name="matcher">
    /// Finds the removed runs (<see cref="RedactedTextMatcher.CreateForRuns"/>), or <see langword="null"/> when no text was
    /// removed: then only the attachments that nobody can look into are reported.
    /// </param>
    /// <param name="pages">What the pages show (<see langword="null"/> for a page that could not be read).</param>
    /// <param name="budget">The budget of the search.</param>
    /// <returns>The result.</returns>
    /// <exception cref="NotSupportedException">Searching everything the file holds would take far more work than its size allows.</exception>
    public static ResidueReport Run(PdfFileReader reader, RedactedTextMatcher? matcher, IReadOnlyList<string?> pages, PdfWorkBudget budget)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(budget);
        var search = new ResidueSearch(reader, matcher, budget);
        var shownOn = matcher is null ? [] : search.SearchPages(pages);
        search.Classify();
        search.SearchObjects();
        return new ResidueReport(
            search._found.Count,
            shownOn,
            search._places.Order(StringComparer.Ordinal).ToList(),
            search._unsearched.Order(StringComparer.Ordinal).ToList());
    }

    /// <summary>Puts places into one sentence part, such as "the attachment “a.zip”, the attachment “b.zip” and 3 more".</summary>
    /// <param name="places">The places.</param>
    /// <returns>The text.</returns>
    public static string Describe(IReadOnlyList<string> places)
    {
        ArgumentNullException.ThrowIfNull(places);
        var text = string.Join(", ", places.Take(MaxNamedPlaces));
        return places.Count <= MaxNamedPlaces ? text : string.Create(CultureInfo.InvariantCulture, $"{text} and {places.Count - MaxNamedPlaces} more");
    }

    private List<int> SearchPages(IReadOnlyList<string?> pages)
    {
        var shownOn = new List<int>();
        for (var i = 0; i < pages.Count; i++)
        {
            _budget.SpendBytes(pages[i]?.Length ?? 0);
            if (pages[i] is not { } text)
            {
                _unsearched.Add(string.Create(CultureInfo.InvariantCulture, $"page {i + 1}"));
            }
            else if (_matcher!.Find(text, _shown))
            {
                shownOn.Add(i + 1);
            }
        }

        _found.UnionWith(_shown);
        return shownOn;
    }

    /// <summary>Finds out what the streams are, from the entries that refer to them.</summary>
    private void Classify()
    {
        foreach (var dictionary in Dictionaries())
        {
            if (_reader.ResolveDictionary(dictionary["EF"]) is { } files)
            {
                var name = (_reader.Resolve(dictionary["UF"]) as PdfString ?? _reader.Resolve(dictionary["F"]) as PdfString)?.ToText();
                foreach (var file in files.Entries.Select(e => e.Value).OfType<PdfReference>())
                {
                    _attachments[file.Number] = string.IsNullOrWhiteSpace(name) ? "an attachment without a name" : $"the attachment \u201C{Path.GetFileName(name)}\u201D";
                }
            }

            foreach (var (key, value) in dictionary.Entries)
            {
                if (value is PdfReference reference)
                {
                    (key switch
                    {
                        "Metadata" => _packets,
                        "JS" => _scripts,
                        "V" or "DV" or "RC" or "RV" => _texts,
                        "Contents" or "ToUnicode" or "FontFile" or "FontFile2" or "FontFile3" => _syntax,
                        _ => null,
                    })?.Add(reference.Number);
                }

                if (key is "Contents" or "CharProcs")
                {
                    var parts = _reader.Resolve(value) switch
                    {
                        PdfArray array => array.Items,
                        PdfDictionary procedures => procedures.Entries.Select(e => e.Value),
                        _ => [],
                    };
                    _syntax.UnionWith(parts.OfType<PdfReference>().Select(r => r.Number));
                }
            }
        }

        if (_reader.ResolveDictionary(_reader.GetCatalog()?["AcroForm"])?["XFA"] is { } xfa)
        {
            var parts = _reader.Resolve(xfa) is PdfArray array ? array.Items : [xfa];
            _formParts.UnionWith(parts.OfType<PdfReference>().Select(r => r.Number));
        }
    }

    private IEnumerable<PdfDictionary> Dictionaries()
        => Objects().SelectMany(o => Contents(o.Value)).Select(v => v is PdfStream s ? s.Dictionary : v as PdfDictionary).OfType<PdfDictionary>();

    private IEnumerable<(int Number, PdfObject Value)> Objects()
    {
        yield return (0, _reader.Trailer);
        foreach (var number in _reader.ObjectNumbers)
        {
            _budget.Spend();
            if (_reader.GetObject(number) is { } value)
            {
                yield return (number, value);
            }
        }
    }

    /// <summary>Returns a value and everything directly inside it.</summary>
    private IEnumerable<PdfObject> Contents(PdfObject value)
    {
        var pending = new Stack<PdfObject>([value]);
        while (pending.TryPop(out var item))
        {
            _budget.Spend();
            yield return item;
            switch (item)
            {
                case PdfArray array:
                    array.Items.ForEach(pending.Push);
                    break;
                case PdfDictionary or PdfStream:
                    foreach (var entry in ((item as PdfDictionary) ?? ((PdfStream)item).Dictionary).Entries)
                    {
                        pending.Push(entry.Value);
                    }

                    break;
            }
        }
    }

    private void SearchObjects()
    {
        var form = new List<PdfStream>();
        foreach (var (number, value) in Objects())
        {
            if (_matcher is not null)
            {
                foreach (var item in Contents(value))
                {
                    SearchTexts(item);
                }
            }

            if (value is not PdfStream stream)
            {
                continue;
            }

            if (_attachments.TryGetValue(number, out var attachment) || (attachment = MediaName(stream)) is not null)
            {
                SearchAttachment(attachment, stream);
            }
            else if (_formParts.Contains(number))
            {
                form.Add(stream);
            }
            else if (_matcher is not null)
            {
                SearchStream(number, stream);
            }
        }

        if (_matcher is not null && form.Count > 0)
        {
            SearchForm();
        }
    }

    /// <summary>Returns what a stream with data for another program is, or <see langword="null"/> for ordinary PDF data.</summary>
    private static string? MediaName(PdfStream stream) => stream.Dictionary.GetName("Type") switch
    {
        "EmbeddedFile" => "an attachment without a name",
        "3D" => "a 3D model",
        "Sound" => "a sound",
        _ => null,
    };

    private void SearchTexts(PdfObject item)
    {
        switch (item)
        {
            case PdfDictionary or PdfStream:
                var dictionary = item as PdfDictionary ?? ((PdfStream)item).Dictionary;
                foreach (var (key, value) in dictionary.Entries)
                {
                    if (value is PdfString text && DocumentScrubber.IsText(key, text))
                    {
                        SearchString(text, key, () => Describe(dictionary, key));
                    }
                    else if (key == "ID" && value is PdfString identifier && dictionary.ContainsKey("S"))
                    {
                        SearchString(identifier, key, () => "the structure of the document");
                    }
                    else if (value is PdfName name && key is "AS" or "Dest" or "D" or "V" or "DV")
                    {
                        SearchName(name.Value);
                    }
                    else if (s_namedEntries.Contains(key) && _reader.Resolve(value) is PdfDictionary named)
                    {
                        named.Entries.ToList().ForEach(e => SearchName(e.Key));
                    }
                }

                break;
            case PdfArray { Count: >= 2 } array when array[0] is PdfName { Value: "Separation" or "DeviceN" }:
                var colours = _reader.Resolve(array[1]) is PdfArray several ? several.Items : [array[1]];
                colours.OfType<PdfName>().ToList().ForEach(n => SearchName(n.Value));
                break;
            case PdfArray array when !DocumentScrubber.IsColourTable(array):
                array.Items.OfType<PdfString>().ToList().ForEach(s => SearchString(s, null, () => "a list of texts"));
                break;
        }
    }

    private void SearchString(PdfString text, string? key, Func<string> place)
    {
        _budget.SpendBytes(text.Bytes.Length);
        foreach (var reading in PdfTextEncoding.Readings(text.Bytes))
        {
            if (Find(reading) | (key is "RC" or "RV" && XmlText.TryRead(reading, _budget) is { } xml && Find(xml)))
            {
                _places.Add(place());
                return;
            }
        }
    }

    private void SearchName(string name)
    {
        foreach (var reading in PdfTextEncoding.Readings(Encoding.Latin1.GetBytes(name)))
        {
            if (Find(reading, MinNameInformation))
            {
                _places.Add("a name that the file uses internally, for example for a colour or the state of a button");
                return;
            }
        }
    }

    private static string Describe(PdfDictionary owner, string key) => key switch
    {
        "JS" => "a script",
        "URI" or "F" or "UF" => "a link or a file name",
        "Title" when owner.ContainsKey("Parent") => "a bookmark",
        "Title" or "Author" or "Subject" or "Keywords" => "the document properties",
        "Alt" or "ActualText" or "E" => "a description for screen readers",
        _ when owner.ContainsKey("FT") || owner.GetName("Subtype") == "Widget" => "a form field",
        _ when owner.ContainsKey("Rect") => "an annotation",
        _ => $"a hidden entry (/{key})",
    };

    private void SearchStream(int number, PdfStream stream)
    {
        var data = PdfFilters.Decode(stream, _reader.Resolve, _budget);
        if (stream.Dictionary.GetName("Subtype") == "Image" || PdfFileReader.IsContainer(stream))
        {
            // The text around the pixels: a photo may carry a title and a description.
            if (data is null && _matcher!.FindLiteral(stream.RawData, _found))
            {
                _places.Add("the description inside an image");
            }

            return;
        }

        if (data is null)
        {
            _unsearched.Add(string.Create(CultureInfo.InvariantCulture, $"data in an unknown format (object {number})"));
            return;
        }

        _budget.SpendBytes(data.Length);
        if (_packets.Contains(number) || stream.Dictionary.GetName("Type") == "Metadata")
        {
            if (XmlText.TryRead(data, _budget) is { } packet)
            {
                Note(Find(packet), "the metadata");
            }
            else if (data.AsSpan().IndexOfAnyExcept(" \n\r\0"u8) >= 0)
            {
                _unsearched.Add("the metadata");
            }
        }
        else if (_scripts.Contains(number) || _texts.Contains(number))
        {
            foreach (var reading in PdfTextEncoding.Readings(data))
            {
                Note(Find(reading) | (XmlText.TryRead(reading, _budget) is { } xml && Find(xml)), _scripts.Contains(number) ? "a script" : "a form field or an annotation");
            }
        }
        else
        {
            // Page content that no page shows, and data of every other kind. What a page shows was found there already.
            var found = new HashSet<int>();
            _matcher!.FindLiteral(data, found, IsSyntax(number, stream.Dictionary));
            _matcher.Find(ReadStrings(data), found, _chanceLimit);
            found.ExceptWith(_shown);
            _found.UnionWith(found);
            Note(found.Count > 0, "content that the pages do not show as text");
        }
    }

    /// <summary>Returns whether a stream is page content, a character map, a function or a font.</summary>
    private bool IsSyntax(int number, PdfDictionary dictionary)
        => _syntax.Contains(number) || dictionary.GetName("Subtype") == "Form" || dictionary.GetName("Type") is "CMap" or "Pattern" or "ObjStm" or "XRef"
            || dictionary.ContainsKey("PatternType") || dictionary.ContainsKey("FunctionType") || dictionary.ContainsKey("ShadingType");

    private void Note(bool isFound, string place)
    {
        if (isFound)
        {
            _places.Add(place);
        }
    }

    private void SearchForm()
    {
        var parts = _reader.Resolve(_reader.ResolveDictionary(_reader.GetCatalog()!["AcroForm"])!["XFA"]) is PdfArray array
            ? array.Items.Select(_reader.Resolve).OfType<PdfStream>().ToList()
            : [.. _formParts.Select(_reader.GetObject).OfType<PdfStream>()];
        var texts = parts.Select(p => PdfFilters.Decode(p, _reader.Resolve, _budget) is { } data ? XmlText.DecodeText(data) : null).ToList();
        if (!texts.Contains(null) && XmlText.TryRead(string.Concat(texts), _budget) is { } xml)
        {
            Note(Find(xml), "the XFA description of the form");
        }
        else
        {
            _unsearched.Add("the XFA description of the form");
        }
    }

    /// <summary>Searches a file inside the PDF when it is text of any kind; everything else cannot be looked into.</summary>
    private void SearchAttachment(string name, PdfStream stream)
    {
        var data = PdfFilters.Decode(stream, _reader.Resolve, _budget);
        if (data is { Length: 0 })
        {
            return;
        }

        if (data is null || ReadPlainText(data) is not { } text)
        {
            _unsearched.Add(name);
            return;
        }

        _budget.SpendBytes(data.Length);
        if (EncodedData().IsMatch(text))
        {
            _unsearched.Add(name); // Text around a picture or a document.
        }

        if (_matcher is not null && (XmlText.TryRead(data, _budget) is { } xml ? Find(xml) : Find(text)))
        {
            _places.Add(name);
        }
    }

    /// <summary>Decodes a text file, or returns <see langword="null"/> for data that is not (only) readable text.</summary>
    private static string? ReadPlainText(byte[] data)
    {
        var text = XmlText.DecodeText(data) ?? PdfTextEncoding.Readings(data)[^1];
        var isText = text.AsSpan().IndexOfAnyInRange('\0', '\u0008') < 0 && text.AsSpan().IndexOfAnyInRange('\u000E', '\u001F') < 0;

        // These are written with ordinary letters, but their text is in codes.
        return isText && !text.StartsWith("{\\rtf", StringComparison.Ordinal) && !text.StartsWith("%PDF", StringComparison.Ordinal)
            && !text.StartsWith("%!PS", StringComparison.Ordinal) && !text.Contains("Content-Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
            ? text
            : null;
    }

    /// <summary>A long line, or several lines, of base64 or hexadecimal digits.</summary>
    [GeneratedRegex(@"[A-Za-z0-9+/]{256}|(?:[A-Za-z0-9+/]{60,}\r?\n[ \t]*){4}")]
    private static partial Regex EncodedData();

    private bool Find(string text, double minInformation = 0) => _matcher!.Find(text, _found, minInformation);

    private bool Find(XmlText xml)
        => Find(xml.Joined) | Find(xml.Separated) | xml.Nodes.Concat(xml.Names).Aggregate(false, (any, node) => Find(node) | any);

    /// <summary>
    /// Returns all strings of a content stream in one piece: text is drawn in parts to adjust the space between its letters.
    /// </summary>
    private string ReadStrings(byte[] content)
    {
        var output = new StringBuilder();
        var lexer = new PdfLexer(content, budget: _budget);
        try
        {
            while (lexer.Next() != PdfTokenKind.End)
            {
                if (lexer.Kind == PdfTokenKind.String)
                {
                    // Replacement text of marked content has a byte order mark.
                    output.Append(lexer.StringBytes is [0xFE, 0xFF, ..] or [0xEF, 0xBB, 0xBF, ..] ? PdfTextEncoding.Decode(lexer.StringBytes) : Encoding.Latin1.GetString(lexer.StringBytes));
                }
                else if (lexer.Kind == PdfTokenKind.Keyword && lexer.Text == "ID")
                {
                    // The data of an inline image.
                    var end = content.AsSpan(lexer.Position).IndexOf("EI"u8);
                    lexer.Position = end < 0 ? content.Length : lexer.Position + end + 2;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Data that is not page content: whatever was collected is still searched.
        }

        return output.ToString();
    }
}
