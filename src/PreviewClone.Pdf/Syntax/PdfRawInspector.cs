using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Inspects the raw bytes of a PDF file independently of its cross-reference data: every <c>obj … stream … endstream</c>
/// in the file is found by scanning, so orphaned (unreferenced) streams are seen too. Used to prove that redacted text is
/// gone after a sanitized save.
/// </summary>
internal static class PdfRawInspector
{
    /// <summary>Finds every stream in the file by scanning for indirect objects.</summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>The streams with their object numbers and decoded data (null when a filter is not supported).</returns>
    public static IReadOnlyList<RawPdfStream> ScanStreams(byte[] file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return EnumerateStreams(file, PdfWorkBudget.ForSearch(file.Length)).ToList();
    }

    /// <summary>
    /// Finds the streams one by one, so only one of them is held decoded at a time (small streams can decode to half a
    /// gigabyte each).
    /// </summary>
    private static IEnumerable<RawPdfStream> EnumerateStreams(byte[] file, PdfWorkBudget budget)
    {
        var position = 0;

        // The data of a stream can be full of the word "stream": the object in front of it is looked for and read once.
        var searched = 0;
        var objectKeyword = -1;
        PdfDictionary? objectDictionary = null;
        var objectNumber = -1;
        while ((position = IndexOf(file, "stream"u8, position)) >= 0)
        {
            var keyword = position;
            position += 6;
            if (keyword >= 3 && file.AsSpan(keyword - 3, 3).SequenceEqual("end"u8))
            {
                continue;
            }

            if (position < file.Length && file[position] is not (byte)'\r' and not (byte)'\n')
            {
                continue;
            }

            var dataStart = position;
            if (dataStart < file.Length && file[dataStart] == '\r')
            {
                dataStart++;
            }

            if (dataStart < file.Length && file[dataStart] == '\n')
            {
                dataStart++;
            }

            var end = IndexOf(file, "endstream"u8, dataStart);
            if (end < 0)
            {
                break;
            }

            var dataEnd = end;
            var found = file.AsSpan(searched, keyword - searched).LastIndexOf("obj"u8);
            if (found >= 0)
            {
                objectKeyword = searched + found;
                objectDictionary = ReadDictionary(file, objectKeyword + 3, keyword, budget);
                objectNumber = ReadObjectNumberBefore(file, objectKeyword);
            }

            searched = keyword;
            var dictionary = objectDictionary ?? new PdfDictionary();
            if (dictionary["Length"] is PdfNumber length && length.AsLong >= 0 && dataStart + length.AsLong <= end)
            {
                dataEnd = dataStart + (int)length.AsLong;
            }
            else
            {
                if (dataEnd > dataStart && file[dataEnd - 1] == '\n')
                {
                    dataEnd--;
                }

                if (dataEnd > dataStart && file[dataEnd - 1] == '\r')
                {
                    dataEnd--;
                }
            }

            var raw = file.AsSpan(dataStart, dataEnd - dataStart).ToArray();
            var stream = new PdfStream(dictionary, raw);
            yield return new RawPdfStream(objectNumber, dictionary, raw, PdfFilters.Decode(stream, null, budget));
            position = end + 9;
        }
    }

    /// <summary>
    /// Returns whether a text occurs anywhere in the file: in the raw bytes, in any decoded stream (as Latin-1, UTF-16BE or
    /// the hexadecimal digits of either), in a string or name of any object however it is spelled (escapes, spaced
    /// hexadecimal digits), or in the concatenated string operands of any decoded stream (so text split across <c>TJ</c>
    /// segments is found too).
    /// </summary>
    /// <param name="file">The file bytes.</param>
    /// <param name="text">The text to look for.</param>
    /// <returns>Whether it was found.</returns>
    public static bool ContainsText(byte[] file, string text)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrEmpty(text);
        var needles = Needles(text);
        if (ContainsAny(file, needles) || ContainsAny(CollectObjectText(file, default), needles))
        {
            return true;
        }

        var budget = PdfWorkBudget.ForSearch(file.Length);
        foreach (var stream in EnumerateStreams(file, budget))
        {
            if (stream.Decoded is { } decoded && (ContainsAny(decoded, needles) || ContainsAny(ConcatenateStrings(decoded, budget), needles)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Counts how many of several texts occur anywhere in the file (see <see cref="ContainsText"/>), decoding each stream once.</summary>
    /// <param name="file">The file bytes.</param>
    /// <param name="texts">The texts to look for.</param>
    /// <param name="budget">The budget of the search (<see cref="PdfWorkBudget.ForSearch"/>), or <see langword="null"/> for one of its own.</param>
    /// <returns>The number of texts found.</returns>
    /// <exception cref="NotSupportedException">Searching everything the file holds would take far more work than its size allows.</exception>
    public static int CountContained(byte[] file, IReadOnlyList<string> texts, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(texts);
        budget ??= PdfWorkBudget.ForSearch(file.Length);
        var pending = texts.Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal).Select(Needles).ToList();
        var found = pending.RemoveAll(n => Occurs(file, n));
        if (pending.Count == 0)
        {
            return found;
        }

        var objectText = CollectObjectText(file, budget.Cancellation);
        found += pending.RemoveAll(n => Occurs(objectText, n));
        if (pending.Count == 0)
        {
            return found;
        }

        foreach (var stream in EnumerateStreams(file, budget))
        {
            if (stream.Decoded is not { } decoded)
            {
                continue;
            }

            var strings = ConcatenateStrings(decoded, budget);
            found += pending.RemoveAll(n => Occurs(decoded, n) || Occurs(strings, n));
            if (pending.Count == 0)
            {
                break;
            }
        }

        return found;

        bool Occurs(byte[] haystack, List<byte[]> needles)
        {
            budget.Cancellation.ThrowIfCancellationRequested();
            return ContainsAny(haystack, needles);
        }
    }

    /// <summary>Returns the bytes of every string operand in a content stream (or any PDF syntax), concatenated.</summary>
    /// <param name="content">The decoded content.</param>
    /// <param name="budget">The budget of the search, or <see langword="null"/>.</param>
    /// <returns>The concatenated string bytes.</returns>
    public static byte[] ConcatenateStrings(byte[] content, PdfWorkBudget? budget = null)
    {
        var output = new MemoryStream();
        var lexer = new PdfLexer(content, budget: budget);
        try
        {
            while (lexer.Next() != PdfTokenKind.End)
            {
                if (lexer.Kind == PdfTokenKind.String)
                {
                    output.Write(lexer.StringBytes);
                }
                else if (lexer.Kind == PdfTokenKind.Keyword && lexer.Text == "ID")
                {
                    // Skip inline image data up to EI.
                    var ei = IndexOf(content, "EI"u8, lexer.Position);
                    lexer.Position = ei < 0 ? content.Length : ei + 2;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Binary data that is not content syntax: whatever was collected is still searched.
        }

        return output.ToArray();
    }

    /// <summary>
    /// Returns the decoded bytes of every string and name of the file's objects (object streams included), one per line. A
    /// raw search misses text whose string is written with escapes, such as <c>\(</c> or an octal code.
    /// </summary>
    private static byte[] CollectObjectText(byte[] file, CancellationToken ct)
    {
        PdfFileReader reader;
        try
        {
            reader = PdfFileReader.OpenAsStored(file, PdfWorkBudget.ForObjects(file.Length, ct));
        }
        catch (InvalidDataException)
        {
            return []; // Not a PDF with objects: the raw search is all there is.
        }

        var output = new MemoryStream();
        var pending = new Stack<PdfObject>();
        pending.Push(reader.Trailer);
        foreach (var number in reader.ObjectNumbers)
        {
            if (reader.GetObject(number) is { } value)
            {
                pending.Push(value);
            }

            while (pending.TryPop(out var item))
            {
                switch (item)
                {
                    case PdfString text:
                        output.Write(text.Bytes);
                        output.WriteByte((byte)'\n');
                        break;
                    case PdfName name:
                        WriteName(name.Value);
                        break;
                    case PdfArray array:
                        array.Items.ForEach(pending.Push);
                        break;
                    case PdfStream stream:
                        pending.Push(stream.Dictionary);
                        break;
                    case PdfDictionary dictionary:
                        foreach (var (key, entry) in dictionary.Entries)
                        {
                            WriteName(key);
                            pending.Push(entry);
                        }

                        break;
                }
            }
        }

        return output.ToArray();

        void WriteName(string name)
        {
            output.Write(Encoding.Latin1.GetBytes(name));
            output.WriteByte((byte)'\n');
        }
    }

    private static PdfDictionary? ReadDictionary(byte[] file, int start, int end, PdfWorkBudget budget)
    {
        try
        {
            return new PdfLexer(file, start, end, budget).ReadObject() as PdfDictionary;
        }
        catch (InvalidDataException)
        {
            return null; // The bytes "obj" occurred in data that is not an object.
        }
    }

    private static List<byte[]> Needles(string text)
    {
        var latin1 = Encoding.Latin1.GetBytes(text);
        var utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        return
        [
            latin1,
            utf16,
            Encoding.ASCII.GetBytes(Convert.ToHexString(latin1)),
            Encoding.ASCII.GetBytes(Convert.ToHexString(latin1).ToLowerInvariant()),
            Encoding.ASCII.GetBytes(Convert.ToHexString(utf16)),
            Encoding.ASCII.GetBytes(Convert.ToHexString(utf16).ToLowerInvariant()),
        ];
    }

    private static bool ContainsAny(byte[] haystack, List<byte[]> needles)
    {
        foreach (var needle in needles)
        {
            if (needle.Length > 0 && haystack.AsSpan().IndexOf(needle) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int ReadObjectNumberBefore(byte[] file, int objKeyword)
    {
        // "<num> <gen> obj": walk back over the generation and the number.
        var p = objKeyword - 1;
        for (var field = 0; field < 2; field++)
        {
            while (p >= 0 && PdfLexer.IsWhite(file[p]))
            {
                p--;
            }

            var end = p;
            while (p >= 0 && file[p] >= '0' && file[p] <= '9')
            {
                p--;
            }

            if (p == end)
            {
                return -1;
            }

            if (field == 1 && int.TryParse(file.AsSpan(p + 1, end - p), out var number))
            {
                return number;
            }
        }

        return -1;
    }

    private static int IndexOf(byte[] data, ReadOnlySpan<byte> needle, int start)
    {
        if (start >= data.Length)
        {
            return -1;
        }

        var index = data.AsSpan(start).IndexOf(needle);
        return index < 0 ? -1 : start + index;
    }
}

/// <summary>A stream found by scanning the raw file.</summary>
/// <param name="ObjectNumber">The object number, or −1 when it could not be read.</param>
/// <param name="Dictionary">The stream dictionary.</param>
/// <param name="RawData">The encoded data.</param>
/// <param name="Decoded">The decoded data, or <see langword="null"/> when a filter is not supported.</param>
internal sealed record RawPdfStream(int ObjectNumber, PdfDictionary Dictionary, byte[] RawData, byte[]? Decoded);
