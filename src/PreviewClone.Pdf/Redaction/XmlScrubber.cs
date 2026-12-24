using System.Text;
using System.Xml;
using PreviewClone.Pdf.Syntax;
using XmlText = PreviewClone.Pdf.Syntax.XmlText;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Writes an XML document of a PDF (rich text, an XFA form, an XMP packet) again without redacted text or without the pictures
/// it embeds. Everything else keeps its structure.
/// </summary>
internal static class XmlScrubber
{
    /// <summary>Removes redacted text from the text nodes, attribute values and comments of a document.</summary>
    /// <param name="xml">The document, or a part of one with several top-level elements.</param>
    /// <param name="matcher">Finds the text.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/>.</param>
    /// <returns>
    /// The document, or <see langword="null"/> when it is not well-formed or still repeats the text, for example because
    /// the text is spread over several elements.
    /// </returns>
    public static string? RemoveText(string xml, RedactedTextMatcher matcher, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentNullException.ThrowIfNull(matcher);
        var clean = Rewrite(xml, value => matcher.TryScrub(value, out var scrubbed) ? scrubbed : value, isDropped: null, budget);
        return clean is not null && XmlText.TryRead(clean, budget) is { } text && !matcher.Matches(text) ? clean : null;
    }

    /// <summary>Removes the pictures of the pages from an XMP packet (<c>xmp:Thumbnails</c>).</summary>
    /// <param name="xml">The packet.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/>.</param>
    /// <returns>The packet, or <see langword="null"/> when it is not well-formed or has pictures in other places.</returns>
    public static string? RemovePictures(string xml, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var clean = Rewrite(xml, static value => value, static reader => reader.LocalName == "Thumbnails" || reader.NamespaceURI == XmlText.PictureNamespace, budget);
        return clean is not null && XmlText.TryRead(clean, budget) is { HoldsPictures: false } ? clean : null;
    }

    private static string? Rewrite(string xml, Func<string, string> scrub, Func<XmlReader, bool>? isDropped, PdfWorkBudget? budget)
    {
        budget?.SpendBytes(xml.Length);
        var output = new StringBuilder(xml.Length);
        try
        {
            using var reader = XmlText.CreateReader(xml);
            using var writer = XmlWriter.Create(output, new XmlWriterSettings
            {
                CheckCharacters = false,
                ConformanceLevel = ConformanceLevel.Fragment,
                NewLineHandling = NewLineHandling.None,
                OmitXmlDeclaration = true,
            });
            var more = reader.Read();
            while (more)
            {
                budget?.Spend();
                if (reader.NodeType == XmlNodeType.Element && isDropped?.Invoke(reader) == true)
                {
                    reader.Skip(); // Stands on the node behind the element now.
                    more = !reader.EOF;
                    continue;
                }

                Copy(reader, writer, scrub);
                more = reader.Read();
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException)
        {
            return null; // Not well-formed, or something that a writer refuses, such as "--" in a comment.
        }

        return output.ToString();
    }

    private static void Copy(XmlReader reader, XmlWriter writer, Func<string, string> scrub)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Element:
                var isEmpty = reader.IsEmptyElement;
                writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                while (reader.MoveToNextAttribute())
                {
                    writer.WriteStartAttribute(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                    writer.WriteString(reader.NamespaceURI == "http://www.w3.org/2000/xmlns/" ? reader.Value : scrub(reader.Value));
                    writer.WriteEndAttribute();
                }

                if (isEmpty)
                {
                    writer.WriteEndElement();
                }

                break;
            case XmlNodeType.EndElement:
                writer.WriteFullEndElement();
                break;
            case XmlNodeType.Text or XmlNodeType.CDATA:
                writer.WriteString(scrub(reader.Value));
                break;
            case XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                writer.WriteWhitespace(reader.Value);
                break;
            case XmlNodeType.Comment:
                writer.WriteComment(scrub(reader.Value));
                break;
            case XmlNodeType.ProcessingInstruction:
                writer.WriteProcessingInstruction(reader.Name, scrub(reader.Value));
                break;
        }
    }
}
