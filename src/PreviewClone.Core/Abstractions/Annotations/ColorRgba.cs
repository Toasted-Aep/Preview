using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace PreviewClone.Core.Abstractions.Annotations;

/// <summary>An 8-bit sRGB colour with straight alpha.</summary>
/// <param name="R">Red.</param>
/// <param name="G">Green.</param>
/// <param name="B">Blue.</param>
/// <param name="A">Alpha (255 = opaque).</param>
public readonly record struct ColorRgba(byte R, byte G, byte B, byte A)
{
    /// <summary>Gets opaque black.</summary>
    public static ColorRgba Black => new(0, 0, 0, 255);

    /// <summary>Gets opaque white.</summary>
    public static ColorRgba White => new(255, 255, 255, 255);

    /// <summary>Gets fully transparent black.</summary>
    public static ColorRgba Transparent => new(0, 0, 0, 0);

    /// <summary>Gets the default markup red.</summary>
    public static ColorRgba MarkupRed => new(0xFF, 0x3B, 0x30, 255);

    /// <summary>Gets the yellow highlight preset.</summary>
    public static ColorRgba HighlightYellow => new(0xFF, 0xD9, 0x2E, 255);

    /// <summary>Gets the green highlight preset.</summary>
    public static ColorRgba HighlightGreen => new(0x7C, 0xD6, 0x4B, 255);

    /// <summary>Gets the blue highlight preset.</summary>
    public static ColorRgba HighlightBlue => new(0x5A, 0xC8, 0xFA, 255);

    /// <summary>Gets the pink highlight preset.</summary>
    public static ColorRgba HighlightPink => new(0xFF, 0x6F, 0xB5, 255);

    /// <summary>Gets the purple highlight preset.</summary>
    public static ColorRgba HighlightPurple => new(0xB5, 0x8C, 0xFF, 255);

    /// <summary>Gets the five highlight presets in toolbar order (yellow, green, blue, pink, purple).</summary>
    public static IReadOnlyList<ColorRgba> HighlightPresets { get; } =
        [HighlightYellow, HighlightGreen, HighlightBlue, HighlightPink, HighlightPurple];

    /// <summary>Gets a value indicating whether the colour is fully opaque.</summary>
    public bool IsOpaque => A == 255;

    /// <summary>Returns the colour with a different alpha.</summary>
    /// <param name="alpha">The new alpha.</param>
    /// <returns>The colour.</returns>
    public ColorRgba WithAlpha(byte alpha) => this with { A = alpha };

    /// <summary>Formats the colour as <c>#RRGGBBAA</c>.</summary>
    /// <returns>The hexadecimal representation.</returns>
    public string ToHex() => string.Create(CultureInfo.InvariantCulture, $"#{R:X2}{G:X2}{B:X2}{A:X2}");

    /// <summary>Parses <c>#RGB</c>, <c>#RRGGBB</c> or <c>#RRGGBBAA</c> (the <c>#</c> is optional).</summary>
    /// <param name="text">The text.</param>
    /// <param name="color">The parsed colour.</param>
    /// <returns><see langword="true"/> when the text is a valid colour.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out ColorRgba color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim().AsSpan();
        if (s.StartsWith("#"))
        {
            s = s[1..];
        }

        if (!uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v))
        {
            return false;
        }

        switch (s.Length)
        {
            case 3:
                color = new ColorRgba((byte)(((v >> 8) & 0xF) * 17), (byte)(((v >> 4) & 0xF) * 17), (byte)((v & 0xF) * 17), 255);
                return true;
            case 6:
                color = new ColorRgba((byte)(v >> 16), (byte)(v >> 8), (byte)v, 255);
                return true;
            case 8:
                color = new ColorRgba((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Parses <c>#RGB</c>, <c>#RRGGBB</c> or <c>#RRGGBBAA</c>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The colour.</returns>
    /// <exception cref="FormatException">The text is not a valid colour.</exception>
    public static ColorRgba Parse(string text)
        => TryParse(text, out var color) ? color : throw new FormatException($"'{text}' is not a #RGB, #RRGGBB or #RRGGBBAA colour.");

    /// <inheritdoc />
    public override string ToString() => ToHex();
}
