using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Codecs;

/// <summary>Helpers over <see cref="IImageCodecRegistry"/>.</summary>
public static class ImageCodecRegistryExtensions
{
    /// <summary>
    /// Returns the exact size in bytes that encoding <paramref name="frames"/> with <paramref name="options"/> produces,
    /// by running the real encoder into a <see cref="CountingStream"/> (nothing is buffered). Used for the live
    /// "Resulting Size" in Adjust Size and the Export dialog.
    /// </summary>
    /// <param name="registry">The registry.</param>
    /// <param name="frames">The frames to encode.</param>
    /// <param name="options">The encode options.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The encoded size in bytes.</returns>
    public static async Task<long> EstimateEncodedSizeAsync(this IImageCodecRegistry registry, IReadOnlyList<ImageFrameBuffer> frames, ImageEncodeOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        await using var counter = new CountingStream();
        await registry.EncodeAsync(frames, counter, options, ct).ConfigureAwait(false);
        return counter.Length;
    }
}
