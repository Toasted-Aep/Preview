using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PreviewClone.Core.Documents;
using PreviewClone.Metadata.Inspector;
using XmpCore;

namespace PreviewClone.Metadata.Reading;

/// <summary>
/// Best-effort, read-only PDF metadata scan used by <see cref="MetadataService.ReadAsync"/>: header version,
/// uncompressed document information dictionary and the uncompressed XMP packet. The full model (page count, security,
/// labels) is produced by the PDF engine when the document is opened; this scanner never throws for malformed input.
/// </summary>
internal static partial class PdfMetadataScanner
{
    /// <summary>Files larger than this are only scanned at their head and tail.</summary>
    private const int FullScanLimit = 64 * 1024 * 1024;
    private const int PartialScanWindow = 4 * 1024 * 1024;

    private static readonly (string Key, string Label)[] InfoKeys =
    [
        ("Title", "Title"), ("Author", "Author"), ("Subject", "Subject"), ("Keywords", "Keywords"),
        ("Creator", "Content Creator"), ("Producer", "Encoding Software"), ("CreationDate", "Created"), ("ModDate", "Modified"),
    ];

    /// <summary>Returns whether the file starts with a PDF header.</summary>
    public static bool IsPdf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[1024];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return head[..read].IndexOf("%PDF-"u8) >= 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Scans a PDF.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The snapshot (never throws for malformed content).</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public static MetadataSnapshot Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The file does not exist.", path);
        }

        var metadata = new DocumentMetadata { FileSizeBytes = file.Length };
        Add(metadata, MetadataNamespace.General, "General.FileName", "Name", file.Name);
        Add(metadata, MetadataNamespace.General, "General.Kind", "Kind", "PDF document");
        Add(metadata, MetadataNamespace.General, "General.FileSize", "Size", InspectorFormat.FileSize(file.Length));

        string text;
        try
        {
            text = Latin1(LoadScanWindow(file));
        }
        catch (IOException)
        {
            return Empty(metadata);
        }
        catch (UnauthorizedAccessException)
        {
            return Empty(metadata);
        }

        var version = VersionRegex().Match(text);
        if (version.Success)
        {
            Add(metadata, MetadataNamespace.Pdf, "Pdf.Version", "Version", version.Groups[1].Value);
        }

        var encrypted = EncryptRegex().IsMatch(text);
        Add(metadata, MetadataNamespace.Pdf, "Pdf.Encrypted", "Encrypted", encrypted ? "Yes" : "No");

        var keywords = new List<string>();
        string? description = null;
        if (!encrypted)
        {
            ScanInfoDictionary(text, metadata, keywords);
            description = ScanXmp(text, metadata, keywords);
        }

        foreach (var keyword in keywords.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            metadata.Keywords.Add(keyword);
        }

        metadata.AltText = description;
        return new MetadataSnapshot(metadata, [], [], [], description, null, false, false);
    }

    private static MetadataSnapshot Empty(DocumentMetadata metadata) => new(metadata, [], [], [], null, null, false, false);

    private static byte[] LoadScanWindow(FileInfo file)
    {
        if (file.Length <= FullScanLimit)
        {
            return File.ReadAllBytes(file.FullName);
        }

        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[PartialScanWindow * 2];
        var head = stream.ReadAtLeast(buffer.AsSpan(0, PartialScanWindow), PartialScanWindow, throwOnEndOfStream: false);
        stream.Seek(-PartialScanWindow, SeekOrigin.End);
        var tail = stream.ReadAtLeast(buffer.AsSpan(head, PartialScanWindow), PartialScanWindow, throwOnEndOfStream: false);
        return buffer.AsSpan(0, head + tail).ToArray();
    }

    private static void ScanInfoDictionary(string text, DocumentMetadata metadata, List<string> keywords)
    {
        var infoRef = InfoRefRegex().Matches(text);
        if (infoRef.Count == 0)
        {
            return;
        }

        // The last trailer wins (incremental updates).
        var last = infoRef[^1];
        var objectHeader = new Regex(string.Create(CultureInfo.InvariantCulture, $@"(?<![0-9]){last.Groups[1].Value}\s+{last.Groups[2].Value}\s+obj"), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        var matches = objectHeader.Matches(text);
        if (matches.Count == 0)
        {
            return;
        }

        var start = matches[^1].Index + matches[^1].Length;
        var end = text.IndexOf("endobj", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return;
        }

        var dictionary = text[start..end];
        foreach (var (key, label) in InfoKeys)
        {
            var value = ReadPdfString(dictionary, key);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (key is "CreationDate" or "ModDate")
            {
                value = FormatPdfDate(value);
            }

            Add(metadata, MetadataNamespace.Pdf, "Pdf." + key, label, value);
            if (key == "Keywords")
            {
                keywords.AddRange(value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }
    }

    private static string? ScanXmp(string text, DocumentMetadata metadata, List<string> keywords)
    {
        var start = text.LastIndexOf("<x:xmpmeta", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var end = text.IndexOf("</x:xmpmeta>", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        try
        {
            var packet = Encoding.UTF8.GetBytes(text[start..(end + "</x:xmpmeta>".Length)]);
            var bytes = Encoding.Latin1.GetBytes(text[start..(end + "</x:xmpmeta>".Length)]);
            var meta = XmpMetaFactory.ParseFromBuffer(bytes.Length > 0 ? bytes : packet);
            AddIfMissing(metadata, "Pdf.Title", "Title", Localized(meta, XmpConstants.NsDC, "title"));
            AddIfMissing(metadata, "Pdf.Author", "Author", ArrayItem(meta, XmpConstants.NsDC, "creator"));
            AddIfMissing(metadata, "Pdf.Producer", "Encoding Software", meta.GetPropertyString(XmpConstants.NsPdf, "Producer"));
            AddIfMissing(metadata, "Pdf.Creator", "Content Creator", meta.GetPropertyString(XmpConstants.NsXmp, "CreatorTool"));
            if (meta.DoesPropertyExist(XmpConstants.NsDC, "subject"))
            {
                for (var i = 1; i <= meta.CountArrayItems(XmpConstants.NsDC, "subject"); i++)
                {
                    var item = meta.GetArrayItem(XmpConstants.NsDC, "subject", i)?.Value;
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        keywords.Add(item.Trim());
                    }
                }
            }

            return Localized(meta, XmpConstants.NsDC, "description");
        }
        catch (XmpException)
        {
            return null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? Localized(IXmpMeta meta, string ns, string name)
    {
        if (!meta.DoesPropertyExist(ns, name))
        {
            return null;
        }

        try
        {
            return meta.GetLocalizedText(ns, name, null, "x-default")?.Value;
        }
        catch (XmpException)
        {
            return meta.GetPropertyString(ns, name);
        }
    }

    private static string? ArrayItem(IXmpMeta meta, string ns, string name)
    {
        try
        {
            return meta.DoesPropertyExist(ns, name) && meta.CountArrayItems(ns, name) > 0 ? meta.GetArrayItem(ns, name, 1)?.Value : null;
        }
        catch (XmpException)
        {
            return meta.GetPropertyString(ns, name);
        }
    }

    /// <summary>Reads a literal <c>(…)</c> or hexadecimal <c>&lt;…&gt;</c> string value for <c>/Key</c>.</summary>
    internal static string? ReadPdfString(string dictionary, string key)
    {
        var match = Regex.Match(dictionary, $@"/{key}\s*([(<])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!match.Success)
        {
            return null;
        }

        var i = match.Groups[1].Index;
        return dictionary[i] == '(' ? ReadLiteral(dictionary, i) : ReadHex(dictionary, i);
    }

    private static string? ReadLiteral(string s, int open)
    {
        var bytes = new List<byte>();
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                var n = s[++i];
                switch (n)
                {
                    case 'n': bytes.Add((byte)'\n'); break;
                    case 'r': bytes.Add((byte)'\r'); break;
                    case 't': bytes.Add((byte)'\t'); break;
                    case 'b': bytes.Add(8); break;
                    case 'f': bytes.Add(12); break;
                    case >= '0' and <= '7':
                        var octal = n - '0';
                        for (var k = 0; k < 2 && i + 1 < s.Length && s[i + 1] is >= '0' and <= '7'; k++)
                        {
                            octal = (octal * 8) + (s[++i] - '0');
                        }

                        bytes.Add((byte)octal);
                        break;
                    case '\r' or '\n':
                        break; // line continuation
                    default: bytes.Add((byte)n); break;
                }

                continue;
            }

            if (c == '(')
            {
                if (depth++ > 0)
                {
                    bytes.Add((byte)c);
                }

                continue;
            }

            if (c == ')')
            {
                if (--depth == 0)
                {
                    return DecodeTextString(bytes.ToArray());
                }

                bytes.Add((byte)c);
                continue;
            }

            bytes.Add((byte)c);
        }

        return null;
    }

    private static string? ReadHex(string s, int open)
    {
        var close = s.IndexOf('>', open + 1);
        if (close < 0)
        {
            return null;
        }

        var hex = new string(s[(open + 1)..close].Where(Uri.IsHexDigit).ToArray());
        if (hex.Length % 2 == 1)
        {
            hex += "0";
        }

        return DecodeTextString(Convert.FromHexString(hex));
    }

    private static string DecodeTextString(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.Latin1.GetString(bytes); // PDFDocEncoding ≈ Latin-1 for printable characters
    }

    internal static string FormatPdfDate(string value)
    {
        // D:YYYYMMDDHHmmSSOHH'mm'
        var m = Regex.Match(value, @"D?:?(\d{4})(\d{2})?(\d{2})?(\d{2})?(\d{2})?(\d{2})?([Zz+\-])?(\d{2})?'?(\d{2})?", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!m.Success)
        {
            return value;
        }

        int Part(int g, int fallback) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : fallback;
        try
        {
            var offset = TimeSpan.Zero;
            if (m.Groups[7].Success && m.Groups[7].Value is "+" or "-")
            {
                offset = new TimeSpan(Part(8, 0), Part(9, 0), 0);
                if (m.Groups[7].Value == "-")
                {
                    offset = -offset;
                }
            }

            var date = new DateTimeOffset(Part(1, 1), Part(2, 1), Part(3, 1), Part(4, 0), Part(5, 0), Part(6, 0), offset);
            return date.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return value;
        }
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    private static void Add(DocumentMetadata metadata, MetadataNamespace ns, string key, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            metadata.Entries.Add(new MetadataEntry(ns, key, label, value.Trim(), false));
        }
    }

    private static void AddIfMissing(DocumentMetadata metadata, string key, string label, string? value)
    {
        if (metadata.Find(key) is null)
        {
            Add(metadata, MetadataNamespace.Pdf, key, label, value);
        }
    }

    [GeneratedRegex(@"%PDF-(\d\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"/Encrypt\s+\d+\s+\d+\s+R", RegexOptions.CultureInvariant)]
    private static partial Regex EncryptRegex();

    [GeneratedRegex(@"/Info\s+(\d+)\s+(\d+)\s+R", RegexOptions.CultureInvariant)]
    private static partial Regex InfoRefRegex();
}
