using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace PreviewClone.QuickLook.Content;

/// <summary>
/// Reads the XML inside Office files. Elements are found by their names without a namespace, because the "strict" variant of the format
/// uses other namespaces for the same content.
/// </summary>
internal static class OfficeXml
{
    /// <summary>The most characters of one part: more is no document, but an attempt to fill the memory.</summary>
    public const long LongestPart = 200_000_000;

    // Parts that are kept as a tree of elements need many times the memory of their text.
    private const long LongestTree = 60_000_000;
    private const int MostNodes = 4_000_000;
    private const int DeepestElement = 256;
    private const double EmuPerDip = 9525;

    /// <summary>Gets how files are opened: read only, and parts of any claimed size are refused above the limit.</summary>
    public static OpenSettings Settings { get; } = new() { AutoSave = false, MaxCharactersInPart = LongestPart };

    /// <summary>Loads a part.</summary>
    /// <param name="part">The part.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>Its root, or <see langword="null"/> without the part.</returns>
    /// <exception cref="InvalidDataException">It is too large or nested too deeply.</exception>
    public static XElement? Load(OpenXmlPart? part, CancellationToken ct)
    {
        if (part is null)
        {
            return null;
        }

        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var reader = new LimitedXmlReader(CreateReader(stream, LongestTree), DeepestElement, MostNodes, ct);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
    }

    /// <summary>Makes a reader that opens nothing else.</summary>
    /// <param name="stream">The XML.</param>
    /// <param name="longest">The most characters.</param>
    /// <returns>The reader.</returns>
    public static XmlReader CreateReader(Stream stream, long longest = LongestPart)
        => XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = longest, IgnoreComments = true, IgnoreProcessingInstructions = true });

    /// <summary>Returns the first child with a name.</summary>
    public static XElement? El(this XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    /// <summary>Returns the element at the end of a path of names.</summary>
    public static XElement? El(this XElement? parent, string name, string next, params ReadOnlySpan<string> further)
    {
        var element = parent.El(name).El(next);
        foreach (var n in further)
        {
            element = element.El(n);
        }

        return element;
    }

    /// <summary>Returns the children with a name.</summary>
    public static IEnumerable<XElement> Els(this XElement? parent, string name) => parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    /// <summary>Returns an attribute.</summary>
    public static string? At(this XElement? element, string name) => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    /// <summary>Returns the attribute "val".</summary>
    public static string? Val(this XElement? element) => element.At("val");

    /// <summary>Returns an attribute as a number.</summary>
    public static double? Num(this XElement? element, string name = "val")
        => double.TryParse(element.At(name)?.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    /// <summary>Returns an attribute as an integer.</summary>
    public static int? Int(this XElement? element, string name = "val") => element.Num(name) is { } value && Math.Abs(value) < int.MaxValue ? (int)value : null;

    /// <summary>Returns a switch: an element that is there means on, unless it says otherwise.</summary>
    public static bool? OnOff(this XElement? element) => element is null ? null : element.Val() is not ("0" or "false" or "off" or "none");

    /// <summary>Returns a relationship id.</summary>
    public static string? RelId(this XElement? element, string name = "id")
        => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name && a.Name.NamespaceName.Contains("relationships", StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>Turns EMU into DIP.</summary>
    public static double Emu(double? value) => (value ?? 0) / EmuPerDip;

    /// <summary>Turns twentieths of a point into DIP.</summary>
    public static double Twips(double? value) => (value ?? 0) / 15;

    /// <summary>Reads a colour "RRGGBB" or "AARRGGBB".</summary>
    public static int? Hex(string? text)
        => text is { Length: 6 or 8 } && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? (int)(value & 0xFFFFFF) : null;
}

/// <summary>The pictures of one document. Each is read once, however often it is shown, and there is a limit for all of them together.</summary>
internal sealed class OfficePictures
{
    private const long Largest = 64 * 1024 * 1024;
    private const long LargestTotal = 256 * 1024 * 1024;
    private readonly Dictionary<Uri, byte[]?> _read = [];
    private long _total;

    /// <summary>Returns a picture part's bytes, when it is not too large.</summary>
    /// <param name="container">The part that shows it.</param>
    /// <param name="relationship">What that part calls it.</param>
    /// <returns>The file, or <see langword="null"/>.</returns>
    public byte[]? Read(OpenXmlPartContainer container, string? relationship)
    {
        if (relationship is null || !container.TryGetPartById(relationship, out var part) || part is not ImagePart)
        {
            return null; // also pictures that are only linked: nothing is loaded from elsewhere
        }

        if (!_read.TryGetValue(part.Uri, out var data))
        {
            _read[part.Uri] = data = Read(part, Math.Min(Largest, LargestTotal - _total));
            _total += data?.Length ?? 0;
        }

        return data;
    }

    private static byte[]? Read(OpenXmlPart part, long largest)
    {
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            copy.Write(buffer, 0, read);
            if (copy.Length > largest)
            {
                return null;
            }
        }

        return copy.ToArray();
    }
}

/// <summary>The colours of an Office theme.</summary>
internal sealed class OfficeTheme
{
    private static readonly string[] s_names = ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    private readonly Dictionary<string, int> _colors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public OfficeTheme(XElement? theme, XElement? map = null)
    {
        var elements = theme.El("themeElements");
        foreach (var color in elements.El("clrScheme")?.Elements() ?? [])
        {
            if (OfficeXml.Hex(color.El("srgbClr").Val() ?? color.El("sysClr").At("lastClr")) is { } value)
            {
                _colors[color.Name.LocalName] = value;
            }
        }

        MajorFont = Font(elements.El("fontScheme", "majorFont", "latin").At("typeface"));
        MinorFont = Font(elements.El("fontScheme", "minorFont", "latin").At("typeface"));
        _map["tx1"] = "dk1";
        _map["tx2"] = "dk2";
        _map["bg1"] = "lt1";
        _map["bg2"] = "lt2";
        foreach (var attribute in map?.Attributes() ?? [])
        {
            _map[attribute.Name.LocalName] = attribute.Value;
        }

        static string? Font(string? name) => string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public string? MajorFont { get; }

    public string? MinorFont { get; }

    /// <summary>Returns the real name of a font: "+mn-lt" means the text font of the theme.</summary>
    public string? ResolveFont(string? name) => name switch
    {
        null or "" => null,
        "+mj-lt" or "+mj-ea" or "+mj-cs" or "majorHAnsi" or "majorAscii" => MajorFont,
        "+mn-lt" or "+mn-ea" or "+mn-cs" or "minorHAnsi" or "minorAscii" => MinorFont,
        _ => name,
    };

    /// <summary>Returns a colour by its place in the theme, as spreadsheets name it.</summary>
    public int? ByIndex(int index, double tint = 0)
        => index >= 0 && index < s_names.Length && _colors.TryGetValue(s_names[index], out var color) ? Tint(color, tint) : null;

    /// <summary>Returns a colour by name.</summary>
    public int? ByName(string? name)
        => name is null ? null : _colors.TryGetValue(_map.GetValueOrDefault(name, name), out var color) ? color : null;

    /// <summary>Reads a drawing colour: any child such as srgbClr or schemeClr, with its changes.</summary>
    /// <param name="parent">The element with the colour, for example solidFill.</param>
    /// <param name="placeholder">The colour that "phClr" stands for.</param>
    public int? Read(XElement? parent, int? placeholder = null)
    {
        var element = parent?.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Clr", StringComparison.Ordinal));
        if (element is null)
        {
            return null;
        }

        var color = element.Name.LocalName switch
        {
            "srgbClr" => OfficeXml.Hex(element.Val()),
            "sysClr" => OfficeXml.Hex(element.At("lastClr")) ?? (element.Val() == "windowText" ? 0 : 0xFFFFFF),
            "schemeClr" => element.Val() == "phClr" ? placeholder : ByName(element.Val()),
            "prstClr" => Preset(element.Val()),
            "scrgbClr" => (Part(element.Num("r")) << 16) | (Part(element.Num("g")) << 8) | Part(element.Num("b")),
            "hslClr" => FromHsl((element.Num("hue") ?? 0) / 21600000, Fraction(element.Num("sat")), Fraction(element.Num("lum"))),
            _ => null,
        };
        if (color is not { } value)
        {
            return null;
        }

        foreach (var change in element.Elements())
        {
            var amount = Fraction(change.Num());
            switch (change.Name.LocalName)
            {
                case "lumMod":
                    var (h, s, l) = ToHsl(value);
                    value = FromHsl(h, s, l * amount);
                    break;
                case "lumOff":
                    (h, s, l) = ToHsl(value);
                    value = FromHsl(h, s, l + amount);
                    break;
                case "satMod":
                    (h, s, l) = ToHsl(value);
                    value = FromHsl(h, s * amount, l);
                    break;
                case "shade":
                    value = Mix(value, 0, 1 - amount);
                    break;
                case "tint":
                    value = Mix(value, 0xFFFFFF, 1 - amount);
                    break;
                case "alpha" when amount <= 0.01:
                    return null; // invisible
            }
        }

        return value;

        static int Part(double? value) => (int)Math.Clamp((value ?? 0) / 100000 * 255, 0, 255);
        static double Fraction(double? value) => (value ?? 100000) / 100000;
    }

    /// <summary>Makes a colour lighter (above 0) or darker (below).</summary>
    public static int Tint(int color, double tint)
    {
        if (tint == 0)
        {
            return color;
        }

        var (h, s, l) = ToHsl(color);
        return FromHsl(h, s, tint < 0 ? l * (1 + tint) : (l * (1 - tint)) + tint);
    }

    private static int Mix(int from, int to, double amount)
    {
        var result = 0;
        for (var shift = 16; shift >= 0; shift -= 8)
        {
            var a = (from >> shift) & 0xFF;
            var b = (to >> shift) & 0xFF;
            result |= (int)Math.Clamp(Math.Round(a + ((b - a) * amount)), 0, 255) << shift;
        }

        return result;
    }

    private static (double H, double S, double L) ToHsl(int color)
    {
        double r = ((color >> 16) & 0xFF) / 255.0, g = ((color >> 8) & 0xFF) / 255.0, b = (color & 0xFF) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        if (d == 0)
        {
            return (0, 0, l);
        }

        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        var h = max == r ? ((g - b) / d) + (g < b ? 6 : 0) : max == g ? ((b - r) / d) + 2 : ((r - g) / d) + 4;
        return (h / 6, s, l);
    }

    private static int FromHsl(double h, double s, double l)
    {
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        var q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
        var p = (2 * l) - q;
        return (Channel(h + (1.0 / 3)) << 16) | (Channel(h) << 8) | Channel(h - (1.0 / 3));

        int Channel(double t)
        {
            t -= Math.Floor(t);
            var value = t < 1.0 / 6 ? p + ((q - p) * 6 * t) : t < 0.5 ? q : t < 2.0 / 3 ? p + ((q - p) * ((2.0 / 3) - t) * 6) : p;
            return (int)Math.Clamp(Math.Round(value * 255), 0, 255);
        }
    }

    private static int? Preset(string? name) => name switch
    {
        "black" => 0,
        "white" => 0xFFFFFF,
        "red" => 0xFF0000,
        "green" => 0x008000,
        "blue" => 0x0000FF,
        "yellow" => 0xFFFF00,
        "gray" or "grey" => 0x808080,
        "orange" => 0xFFA500,
        "purple" => 0x800080,
        _ => null,
    };
}
