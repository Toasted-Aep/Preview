namespace PreviewClone.Core.Documents;

/// <summary>The colour space family of a colour profile.</summary>
public enum ColorSpaceKind
{
    /// <summary>sRGB IEC 61966-2.1.</summary>
    Srgb,

    /// <summary>Display P3.</summary>
    DisplayP3,

    /// <summary>Adobe RGB (1998).</summary>
    AdobeRgb,

    /// <summary>ITU-R BT.2020.</summary>
    Rec2020,

    /// <summary>Linear scRGB (BT.709 primaries, linear, extended range) — the HDR working space.</summary>
    LinearScRgb,

    /// <summary>Gray.</summary>
    Gray,

    /// <summary>CMYK.</summary>
    Cmyk,

    /// <summary>Unknown or custom.</summary>
    Unknown,
}

/// <summary>A colour profile attached to an image (source profile, soft-proof target).</summary>
/// <param name="Name">The display name (ICC profile description).</param>
/// <param name="Kind">The colour space family.</param>
/// <param name="IccProfile">The raw ICC profile bytes, when embedded.</param>
public sealed record ColorProfileInfo(string Name, ColorSpaceKind Kind, byte[]? IccProfile)
{
    /// <summary>Gets the implicit sRGB profile (no ICC bytes).</summary>
    public static ColorProfileInfo Srgb { get; } = new("sRGB IEC61966-2.1", ColorSpaceKind.Srgb, null);

    /// <summary>Gets the linear scRGB working profile.</summary>
    public static ColorProfileInfo LinearScRgb { get; } = new("Linear scRGB", ColorSpaceKind.LinearScRgb, null);

    /// <summary>Gets the implicit gray profile.</summary>
    public static ColorProfileInfo Gray { get; } = new("Generic Gray", ColorSpaceKind.Gray, null);

    /// <summary>Gets an unknown profile.</summary>
    public static ColorProfileInfo Unknown { get; } = new("Unknown", ColorSpaceKind.Unknown, null);

    /// <summary>Gets a value indicating whether ICC bytes are embedded.</summary>
    public bool HasEmbeddedProfile => IccProfile is { Length: > 0 };
}
