using XmpCore;
using XmpCore.Options;

namespace PreviewClone.Metadata;

/// <summary>
/// Accessibility alt text in XMP (M3 Alt-Text): the IPTC Photo Metadata property <c>Iptc4xmpCore:AltTextAccessibility</c>
/// (a language alternative, written as <c>x-default</c>), mirrored into <c>dc:description</c> only while the description
/// is empty or still holds the previous alt text (so a real caption is never overwritten). Supported containers for
/// writing are those of the lossless metadata writers (JPEG, TIFF, PNG); HEIC/AVIF would need a lossy re-encode and are
/// refused.
/// </summary>
public static class XmpAltText
{
    /// <summary>The IPTC Core namespace URI.</summary>
    public const string Namespace = "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/";

    /// <summary>The conventional namespace prefix.</summary>
    public const string Prefix = "Iptc4xmpCore";

    /// <summary>The property name.</summary>
    public const string Property = "AltTextAccessibility";

    /// <summary>The XMP language of the written value.</summary>
    public const string DefaultLanguage = "x-default";

    static XmpAltText() => XmpMetaFactory.SchemaRegistry.RegisterNamespace(Namespace, Prefix);

    /// <summary>Reads the alt text of a serialized XMP packet.</summary>
    /// <param name="packet">The packet, or <see langword="null"/>.</param>
    /// <returns>The alt text, or <see langword="null"/> when absent, blank or the packet is malformed.</returns>
    public static string? Read(byte[]? packet)
    {
        if (packet is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return Read(XmpMetaFactory.ParseFromBuffer(packet));
        }
        catch (XmpException)
        {
            return null;
        }
    }

    /// <summary>Reads the alt text of parsed XMP.</summary>
    /// <param name="meta">The XMP, or <see langword="null"/>.</param>
    /// <returns>The alt text, or <see langword="null"/>.</returns>
    public static string? Read(IXmpMeta? meta) => ReadLocalized(meta, Namespace, Property);

    /// <summary>Returns whether <c>dc:description</c> should follow the alt text: it is empty or equals the current alt text.</summary>
    /// <param name="currentAltText">The alt text currently stored (<c>AltTextAccessibility</c>), or <see langword="null"/>.</param>
    /// <param name="currentDescription">The current <c>dc:description</c>, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when writing the alt text should also write the description.</returns>
    public static bool ShouldMirrorDescription(string? currentAltText, string? currentDescription)
        => string.IsNullOrWhiteSpace(currentDescription)
           || (currentAltText is not null && string.Equals(currentAltText.Trim(), currentDescription.Trim(), StringComparison.Ordinal));

    /// <summary>Writes (or removes) the alt text in parsed XMP.</summary>
    /// <param name="meta">The XMP to change.</param>
    /// <param name="altText">The alt text, or <see langword="null"/>/empty to remove it.</param>
    /// <param name="mirrorDescription">Whether <c>dc:description</c> is set (or removed) as well.</param>
    public static void Apply(IXmpMeta meta, string? altText, bool mirrorDescription)
    {
        ArgumentNullException.ThrowIfNull(meta);
        meta.DeleteProperty(Namespace, Property);
        if (mirrorDescription)
        {
            meta.DeleteProperty(XmpConstants.NsDC, "description");
        }

        if (string.IsNullOrEmpty(altText))
        {
            return;
        }

        meta.SetLocalizedText(Namespace, Property, null, DefaultLanguage, altText);
        if (mirrorDescription)
        {
            meta.SetLocalizedText(XmpConstants.NsDC, "description", null, DefaultLanguage, altText);
        }
    }

    /// <summary>Writes (or removes) the alt text in a serialized packet.</summary>
    /// <param name="packet">The packet, or <see langword="null"/> to start a new one.</param>
    /// <param name="altText">The alt text, or <see langword="null"/> to remove it.</param>
    /// <param name="mirrorDescription">
    /// Whether <c>dc:description</c> follows, or <see langword="null"/> to decide with <see cref="ShouldMirrorDescription"/>.
    /// </param>
    /// <returns>The new packet, or <see langword="null"/> when there was no packet and nothing had to be written.</returns>
    public static byte[]? Apply(byte[]? packet, string? altText, bool? mirrorDescription = null)
    {
        var meta = packet is { Length: > 0 } ? XmpMetaFactory.ParseFromBuffer(packet) : null;
        if (meta is null && string.IsNullOrEmpty(altText))
        {
            return null;
        }

        meta ??= XmpMetaFactory.Create();
        var mirror = mirrorDescription ?? ShouldMirrorDescription(Read(meta), ReadLocalized(meta, XmpConstants.NsDC, "description"));
        Apply(meta, altText, mirror);
        return XmpMetaFactory.SerializeToBuffer(meta, new SerializeOptions { UseCompactFormat = true, Padding = 2048 });
    }

    internal static string? ReadLocalized(IXmpMeta? meta, string ns, string property)
    {
        if (meta is null)
        {
            return null;
        }

        try
        {
            var value = meta.GetLocalizedText(ns, property, null, DefaultLanguage)?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (XmpException)
        {
            return null;
        }
    }
}
