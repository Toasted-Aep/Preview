using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PreviewClone.Core.Color;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>
/// Reads and writes the Adobe/Google gain-map XMP vocabulary (<c>hdrgm:</c>, namespace
/// <c>http://ns.adobe.com/hdr-gain-map/1.0/</c>) and the Google container directory that Ultra HDR primary images carry.
/// Properties may be attributes of <c>rdf:Description</c> or child elements; per-channel values are an
/// <c>rdf:Seq</c> of three <c>rdf:li</c> items.
/// </summary>
internal static class HdrgmXmp
{
    /// <summary>The <c>hdrgm:</c> namespace URI.</summary>
    public const string HdrgmNamespace = "http://ns.adobe.com/hdr-gain-map/1.0/";

    private const string RdfNamespace = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string ContainerNamespace = "http://ns.google.com/photos/1.0/container/";
    private const string ItemNamespace = "http://ns.google.com/photos/1.0/container/item/";
    private const int MaxXmpCharacters = 1 << 20;

    /// <summary>Decodes an XMP packet and parses it, or returns <see langword="null"/> when it is not well-formed XML.</summary>
    /// <param name="packet">The UTF-8 packet bytes (after the APP1 identifier).</param>
    /// <returns>The document, or <see langword="null"/>.</returns>
    public static XDocument? Load(ReadOnlySpan<byte> packet)
    {
        var text = Encoding.UTF8.GetString(packet).Trim('\0', ' ', '\r', '\n', '\t', '﻿');
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmpCharacters,
                IgnoreWhitespace = true,
            };
            using var reader = XmlReader.Create(new StringReader(text), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Returns whether the document declares <c>hdrgm:Version</c>.</summary>
    /// <param name="document">The XMP document.</param>
    /// <returns>Whether the document marks an Ultra HDR / Adobe gain-map image.</returns>
    public static bool HasVersion(XDocument document) => ReadProperties(document).ContainsKey("Version");

    /// <summary>
    /// Parses gain-map metadata. <c>Version</c>, <c>GainMapMax</c> and <c>HDRCapacityMax</c> are required; the other
    /// properties take their specification defaults (GainMapMin 0, Gamma 1, offsets 1/64, HDRCapacityMin 0,
    /// BaseRenditionIsHDR false).
    /// </summary>
    /// <param name="document">The XMP document.</param>
    /// <param name="metadata">The metadata.</param>
    /// <param name="error">Why parsing failed, or <see langword="null"/>.</param>
    /// <returns>Whether complete, valid metadata was found.</returns>
    public static bool TryParseMetadata(XDocument document, out GainMapMetadata? metadata, out string? error)
    {
        ArgumentNullException.ThrowIfNull(document);
        metadata = null;
        var properties = ReadProperties(document);
        if (!properties.ContainsKey("Version"))
        {
            error = "hdrgm:Version is missing.";
            return false;
        }

        if (!properties.ContainsKey("GainMapMax") || !properties.ContainsKey("HDRCapacityMax"))
        {
            error = "hdrgm:GainMapMax or hdrgm:HDRCapacityMax is missing.";
            return false;
        }

        try
        {
            var min = Channels(properties, "GainMapMin", 0.0);
            var max = Channels(properties, "GainMapMax", 0.0);
            var gamma = Channels(properties, "Gamma", 1.0);
            var offsetSdr = Channels(properties, "OffsetSDR", GainMapChannel.DefaultOffset);
            var offsetHdr = Channels(properties, "OffsetHDR", GainMapChannel.DefaultOffset);
            var capacityMin = Scalar(properties, "HDRCapacityMin", 0.0);
            var capacityMax = Scalar(properties, "HDRCapacityMax", 0.0);
            var baseIsHdr = properties.TryGetValue("BaseRenditionIsHDR", out var b) && ParseBool(b[0]);
            var channels = new GainMapChannel[3];
            for (var c = 0; c < 3; c++)
            {
                channels[c] = new GainMapChannel(min[c], max[c], gamma[c], offsetSdr[c], offsetHdr[c]);
            }

            metadata = new GainMapMetadata(channels[0], channels[1], channels[2], capacityMin, capacityMax, baseIsHdr);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Reads the <c>Item:Length</c> of the container item whose semantic is <c>GainMap</c>.</summary>
    /// <param name="document">The primary image XMP.</param>
    /// <returns>The gain-map length in bytes, or <see langword="null"/>.</returns>
    public static long? ReadContainerGainMapLength(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        XNamespace item = ItemNamespace;
        foreach (var element in document.Descendants())
        {
            var semantic = (string?)element.Attribute(item + "Semantic") ?? (string?)element.Element(item + "Semantic");
            if (!string.Equals(semantic?.Trim(), "GainMap", StringComparison.Ordinal))
            {
                continue;
            }

            var length = (string?)element.Attribute(item + "Length") ?? (string?)element.Element(item + "Length");
            if (long.TryParse(length?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>Builds the primary-image XMP: <c>hdrgm:Version</c> plus a container directory naming the gain map.</summary>
    /// <param name="gainMapLength">The gain-map JPEG length in bytes.</param>
    /// <returns>The UTF-8 XMP packet.</returns>
    public static byte[] BuildPrimary(long gainMapLength)
    {
        var length = gainMapLength.ToString(CultureInfo.InvariantCulture);
        var xml =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"PreviewClone\">" +
            $"<rdf:RDF xmlns:rdf=\"{RdfNamespace}\">" +
            $"<rdf:Description rdf:about=\"\" xmlns:hdrgm=\"{HdrgmNamespace}\" xmlns:Container=\"{ContainerNamespace}\" xmlns:Item=\"{ItemNamespace}\" hdrgm:Version=\"1.0\">" +
            "<Container:Directory><rdf:Seq>" +
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
            $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{length}\"/></rdf:li>" +
            "</rdf:Seq></Container:Directory>" +
            "</rdf:Description></rdf:RDF></x:xmpmeta>";
        return Encoding.UTF8.GetBytes(xml);
    }

    /// <summary>Builds the gain-map image XMP carrying every <c>hdrgm:</c> property (per-channel values as <c>rdf:Seq</c>).</summary>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The UTF-8 XMP packet.</returns>
    public static byte[] BuildSecondary(GainMapMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var attributes = new StringBuilder();
        var elements = new StringBuilder();
        void Add(string name, Func<GainMapChannel, double> select)
        {
            if (metadata.IsSingleChannel || (select(metadata.Red) == select(metadata.Green) && select(metadata.Green) == select(metadata.Blue)))
            {
                attributes.Append(CultureInfo.InvariantCulture, $" hdrgm:{name}=\"{Format(select(metadata.Red))}\"");
                return;
            }

            elements.Append(CultureInfo.InvariantCulture, $"<hdrgm:{name}><rdf:Seq>");
            for (var c = 0; c < 3; c++)
            {
                elements.Append(CultureInfo.InvariantCulture, $"<rdf:li>{Format(select(metadata.GetChannel(c)))}</rdf:li>");
            }

            elements.Append(CultureInfo.InvariantCulture, $"</rdf:Seq></hdrgm:{name}>");
        }

        Add("GainMapMin", c => c.GainMapMin);
        Add("GainMapMax", c => c.GainMapMax);
        Add("Gamma", c => c.Gamma);
        Add("OffsetSDR", c => c.OffsetSdr);
        Add("OffsetHDR", c => c.OffsetHdr);
        attributes.Append(CultureInfo.InvariantCulture, $" hdrgm:HDRCapacityMin=\"{Format(metadata.HdrCapacityMin)}\"");
        attributes.Append(CultureInfo.InvariantCulture, $" hdrgm:HDRCapacityMax=\"{Format(metadata.HdrCapacityMax)}\"");
        attributes.Append(metadata.BaseRenditionIsHdr ? " hdrgm:BaseRenditionIsHDR=\"True\"" : " hdrgm:BaseRenditionIsHDR=\"False\"");

        var xml =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"PreviewClone\">" +
            $"<rdf:RDF xmlns:rdf=\"{RdfNamespace}\">" +
            $"<rdf:Description rdf:about=\"\" xmlns:hdrgm=\"{HdrgmNamespace}\" hdrgm:Version=\"1.0\"{attributes}>" +
            elements +
            "</rdf:Description></rdf:RDF></x:xmpmeta>";
        return Encoding.UTF8.GetBytes(xml);
    }

    private static Dictionary<string, string[]> ReadProperties(XDocument document)
    {
        XNamespace hdrgm = HdrgmNamespace;
        XNamespace rdf = RdfNamespace;
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name.Namespace == hdrgm)
                {
                    result.TryAdd(attribute.Name.LocalName, [attribute.Value.Trim()]);
                }
            }

            if (element.Name.Namespace == hdrgm)
            {
                var items = element.Descendants(rdf + "li").Select(li => li.Value.Trim()).ToArray();
                result.TryAdd(element.Name.LocalName, items.Length > 0 ? items : [element.Value.Trim()]);
            }
        }

        return result;
    }

    private static double[] Channels(Dictionary<string, string[]> properties, string name, double fallback)
    {
        if (!properties.TryGetValue(name, out var values))
        {
            return [fallback, fallback, fallback];
        }

        return values.Length switch
        {
            1 => [ParseDouble(values[0]), ParseDouble(values[0]), ParseDouble(values[0])],
            3 => [ParseDouble(values[0]), ParseDouble(values[1]), ParseDouble(values[2])],
            _ => throw new FormatException($"hdrgm:{name} must have one or three values, not {values.Length}."),
        };
    }

    private static double Scalar(Dictionary<string, string[]> properties, string name, double fallback)
        => !properties.TryGetValue(name, out var values) ? fallback
            : values.Length == 1 ? ParseDouble(values[0])
            : throw new FormatException($"hdrgm:{name} must be a single value.");

    private static double ParseDouble(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw new FormatException($"'{text}' is not a finite number.");

    private static bool ParseBool(string text) => text.Trim().ToUpperInvariant() switch
    {
        "TRUE" or "1" => true,
        "FALSE" or "0" or "" => false,
        _ => throw new FormatException($"'{text}' is not a Boolean."),
    };

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
