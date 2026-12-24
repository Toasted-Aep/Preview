using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// The text of an XML document inside a PDF (XMP packets, XFA forms, rich text, attached XML files), read by a real XML parser:
/// character references, entities and CDATA sections are decoded, whatever encoding the data has. Document type definitions
/// are refused.
/// </summary>
/// <param name="Nodes">Every text, attribute value and comment, one by one.</param>
/// <param name="Names">
/// The names of elements and attributes that an author or a program made up, and not a standard: custom properties of a
/// document and the fields of a form.
/// </param>
/// <param name="Joined">
/// The text nodes in document order with only a <see cref="NodeBorder"/> between them, so a word split over several elements
/// is whole again. Text nodes that only hold white space (indentation) are left out.
/// </param>
/// <param name="Separated">The same with a space between the nodes, so words of neighbouring elements stay apart.</param>
/// <param name="HoldsPictures">Whether the document embeds pictures of the pages (XMP thumbnails).</param>
internal sealed partial record XmlText(IReadOnlyList<string> Nodes, IReadOnlyList<string> Names, string Joined, string Separated, bool HoldsPictures)
{
    /// <summary>The namespace of the pictures in an XMP packet (<c>xmpGImg</c>).</summary>
    public const string PictureNamespace = "http://ns.adobe.com/xap/1.0/g/img/";

    /// <summary>Stands between the nodes in <see cref="Joined"/>; a comparison ignores it, but a word may begin or end there.</summary>
    public const char NodeBorder = '\u001F';

    /// <summary>The namespace of custom document properties in an XMP packet (<c>pdfx</c>).</summary>
    private const string CustomPropertyNamespace = "http://ns.adobe.com/pdfx/1.3/";

    private const string NamespaceNamespace = "http://www.w3.org/2000/xmlns/";

    /// <summary>What XMP writers put in front of the code of a character that an element name cannot hold.</summary>
    private const string NameEscape = "\u2182";

    /// <summary>The words that only occur in an XMP packet, even in one that is not well-formed.</summary>
    private static readonly string[] s_packetMarks = ["<?xpacket", ":xmpmeta", ":RDF"];

    /// <summary>Reads an XML document (or a part of one with several top-level elements).</summary>
    /// <param name="data">The bytes: UTF-8, UTF-16 or UTF-32, with or without a byte order mark.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/>.</param>
    /// <returns>The text, or <see langword="null"/> when the data is not well-formed XML with at least one element.</returns>
    public static XmlText? TryRead(byte[] data, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return DecodeText(data) is { } text ? TryRead(text, budget) : null;
    }

    /// <summary>Reads an XML document (or a part of one with several top-level elements).</summary>
    /// <param name="text">The document.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/>.</param>
    /// <returns>The text, or <see langword="null"/> when it is not well-formed XML with at least one element.</returns>
    public static XmlText? TryRead(string text, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains('<', StringComparison.Ordinal))
        {
            return null;
        }

        budget?.SpendBytes(text.Length);
        var nodes = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var joined = new StringBuilder();
        var separated = new StringBuilder();
        var elements = 0;
        var pictures = false;
        try
        {
            using var reader = CreateReader(text);
            while (reader.Read())
            {
                budget?.Spend();
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        elements++;
                        AddName(reader.LocalName, isMadeUp: reader.NamespaceURI is "" or CustomPropertyNamespace);
                        pictures |= reader is { LocalName: "image", NamespaceURI: PictureNamespace };
                        while (reader.MoveToNextAttribute())
                        {
                            if (reader.NamespaceURI == NamespaceNamespace || reader.Name is "xml:lang" or "rdf:parseType")
                            {
                                continue; // Always the same few values, whatever the document says.
                            }

                            AddName(reader.LocalName, isMadeUp: reader.NamespaceURI == CustomPropertyNamespace);
                            Add(reader.Value);
                            pictures |= reader is { LocalName: "image", NamespaceURI: PictureNamespace };
                        }

                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        Add(reader.Value);
                        joined.Append(reader.Value).Append(NodeBorder);
                        separated.Append(reader.Value).Append(' ');
                        break;
                    case XmlNodeType.SignificantWhitespace:
                        // White space next to text belongs to it (xml:space="preserve").
                        joined.Append(' ');
                        separated.Append(' ');
                        break;
                    case XmlNodeType.Comment or XmlNodeType.ProcessingInstruction:
                        Add(reader.Value);
                        break;
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }

        return elements == 0 ? null : new XmlText(nodes, [.. names], joined.ToString(), separated.ToString(), pictures);

        void Add(string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                nodes.Add(value);
            }
        }

        // Custom document properties are elements whose names spell the property, for example "Case\u21820020Number" (XMP) or
        // "Case_x0020_Number" (XFA) for "Case Number".
        void AddName(string name, bool isMadeUp)
        {
            var decoded = XmlConvert.DecodeName(name.Contains(NameEscape, StringComparison.Ordinal) ? EscapedNameCharacter().Replace(name, "_x$1_") : name);
            if (isMadeUp || decoded != name)
            {
                names.Add(decoded);
            }
        }
    }

    [GeneratedRegex(NameEscape + "([0-9A-Fa-f]{4})")]
    private static partial Regex EscapedNameCharacter();

    /// <summary>Creates a parser that accepts fragments, refuses document type definitions and never opens anything else.</summary>
    /// <param name="text">The document.</param>
    /// <returns>The parser.</returns>
    public static XmlReader CreateReader(string text)
        => XmlReader.Create(
            new StringReader(text),
            new XmlReaderSettings
            {
                CheckCharacters = false,
                ConformanceLevel = ConformanceLevel.Fragment,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });

    /// <summary>
    /// Returns whether data that no parser reads still is an XMP packet: its marks can be read (a writer forgot to escape a
    /// character), so it was not garbled by a wrong decryption.
    /// </summary>
    /// <param name="data">The packet bytes.</param>
    /// <returns>Whether it is.</returns>
    public static bool HasPacketMarks(byte[] data)
        => DecodeText(data) is { } text && s_packetMarks.Any(m => text.Contains(m, StringComparison.Ordinal));

    /// <summary>Decodes the bytes of an XML document. The declared encoding does not matter: a PDF writer may have changed it.</summary>
    /// <param name="data">The bytes.</param>
    /// <returns>The text without a byte order mark and padding, or <see langword="null"/> when no encoding fits.</returns>
    public static string? DecodeText(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var (encoding, skip) = DetectEncoding(data);
        try
        {
            // A decoder that fails on wrong bytes tells text from data that was garbled by a wrong decryption.
            return encoding.GetString(data, skip, data.Length - skip).Trim('\uFEFF', '\0', ' ', '\t', '\r', '\n');
        }
        catch (DecoderFallbackException)
        {
            // Old writers use a single-byte encoding and name it in the XML declaration.
            return encoding is UTF8Encoding && DeclaresSingleByteEncoding(data) ? Encoding.Latin1.GetString(data).Trim() : null;
        }
    }

    private static bool DeclaresSingleByteEncoding(byte[] data)
    {
        var start = Encoding.Latin1.GetString(data, 0, Math.Min(data.Length, 256));
        return start.Contains("encoding=", StringComparison.OrdinalIgnoreCase)
            && (start.Contains("iso-8859", StringComparison.OrdinalIgnoreCase) || start.Contains("windows-125", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Finds the encoding from the byte order mark, or from where the zero bytes of the first characters are.</summary>
    private static (Encoding Encoding, int Skip) DetectEncoding(byte[] data)
    {
        ReadOnlySpan<byte> d = data;
        return d switch
        {
            [0x00, 0x00, 0xFE, 0xFF, ..] => (Utf32(bigEndian: true), 4),
            [0xFF, 0xFE, 0x00, 0x00, ..] => (Utf32(bigEndian: false), 4),
            [0xFE, 0xFF, ..] => (Utf16(bigEndian: true), 2),
            [0xFF, 0xFE, ..] => (Utf16(bigEndian: false), 2),
            [0xEF, 0xBB, 0xBF, ..] => (Utf8(), 3),
            [0x00, 0x00, 0x00, not 0x00, ..] => (Utf32(bigEndian: true), 0),
            [not 0x00, 0x00, 0x00, 0x00, ..] => (Utf32(bigEndian: false), 0),
            [0x00, not 0x00, 0x00, not 0x00, ..] => (Utf16(bigEndian: true), 0),
            [not 0x00, 0x00, not 0x00, 0x00, ..] => (Utf16(bigEndian: false), 0),
            _ => (Utf8(), 0),
        };

        static Encoding Utf8() => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        static Encoding Utf16(bool bigEndian) => new UnicodeEncoding(bigEndian, byteOrderMark: false, throwOnInvalidBytes: true);

        static Encoding Utf32(bool bigEndian) => new UTF32Encoding(bigEndian, byteOrderMark: false, throwOnInvalidCharacters: true);
    }
}
