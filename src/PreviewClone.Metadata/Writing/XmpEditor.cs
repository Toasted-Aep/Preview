using XmpCore;
using XmpCore.Options;

namespace PreviewClone.Metadata.Writing;

/// <summary>Applies <see cref="MetadataEdit"/>s to an XMP packet with XmpCore (used by the Magick.NET PNG path).</summary>
internal static class XmpEditor
{
    /// <summary>Applies an edit to a packet (or a new packet when <paramref name="packet"/> is null).</summary>
    /// <param name="packet">The existing serialized XMP, or <see langword="null"/>.</param>
    /// <param name="edit">The change.</param>
    /// <returns>The new packet, or <see langword="null"/> when there was no packet and nothing had to be added.</returns>
    public static byte[]? Apply(byte[]? packet, MetadataEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var meta = packet is { Length: > 0 } ? XmpMetaFactory.ParseFromBuffer(packet) : null;
        switch (edit)
        {
            case RemoveLocationEdit:
                if (meta is null)
                {
                    return null;
                }

                foreach (var name in XmpGpsProperties.Names)
                {
                    meta.DeleteProperty(XmpConstants.NsExif, name);
                }

                break;

            case SetKeywordsEdit keywords:
                if (meta is null && keywords.Keywords.Count == 0)
                {
                    return null;
                }

                meta ??= XmpMetaFactory.Create();
                meta.DeleteProperty(XmpConstants.NsDC, "subject");
                foreach (var keyword in keywords.Keywords)
                {
                    meta.AppendArrayItem(XmpConstants.NsDC, "subject", new PropertyOptions { IsArray = true }, keyword, null);
                }

                break;

            case SetAltTextEdit alt:
                if (meta is null && string.IsNullOrEmpty(alt.AltText))
                {
                    return null;
                }

                meta ??= XmpMetaFactory.Create();
                XmpAltText.Apply(meta, alt.AltText, alt.UpdateDescription);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(edit), edit, "Unknown metadata edit.");
        }

        return XmpMetaFactory.SerializeToBuffer(meta, new SerializeOptions { UseCompactFormat = true, Padding = 2048 });
    }
}
