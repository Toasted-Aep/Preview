using Microsoft.Graphics.Canvas.Text;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Finds fonts for drawing with DirectWrite, which takes one name and no list of them.</summary>
internal static class Fonts
{
    private static readonly Dictionary<string, bool> s_known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the font for source code.</summary>
    public static string Code { get; } = First("Cascadia Mono", "Consolas");

    /// <summary>Gets the font of spreadsheets.</summary>
    public static string Sheet { get; } = First("Calibri", "Carlito", "Segoe UI");

    /// <summary>Gets the font of the user interface.</summary>
    public static string Text { get; } = First("Segoe UI Variable Text", "Segoe UI");

    /// <summary>Returns the first font that is installed.</summary>
    /// <param name="names">The names; the last one is taken when none is there.</param>
    /// <returns>The name.</returns>
    public static string First(params string[] names)
    {
        lock (s_known)
        {
            foreach (var name in names)
            {
                if (!s_known.TryGetValue(name, out var isKnown))
                {
                    using var fonts = CanvasFontSet.GetSystemFontSet();
                    s_known[name] = isKnown = fonts.CountFontsMatchingProperty(new CanvasFontProperty { Identifier = CanvasFontPropertyIdentifier.FamilyName, Value = name }) > 0;
                }

                if (isKnown)
                {
                    return name;
                }
            }
        }

        return names[^1];
    }
}
