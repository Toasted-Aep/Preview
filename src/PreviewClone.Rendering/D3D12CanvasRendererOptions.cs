using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering;

/// <summary>Options for <see cref="D3D12CanvasRenderer"/>.</summary>
public sealed class D3D12CanvasRendererOptions
{
    /// <summary>The default tile-cache byte budget (512 MiB).</summary>
    public const long DefaultTileCacheBudgetBytes = 512L * 1024 * 1024;

    /// <summary>Gets the default options.</summary>
    public static D3D12CanvasRendererOptions Default { get; } = new();

    /// <summary>
    /// Gets the requested presentation format. <see cref="CanvasOutputMode.ScRgbFp16"/> (default) falls back to
    /// <see cref="CanvasOutputMode.Sdr8"/> when the FP16 scRGB composition swap chain cannot be created.
    /// </summary>
    public CanvasOutputMode OutputMode { get; init; } = CanvasOutputMode.ScRgbFp16;

    /// <summary>Gets the byte budget of the uploaded-tile LRU cache (tiles drawn in the current frame are never evicted).</summary>
    public long TileCacheBudgetBytes { get; init; } = DefaultTileCacheBudgetBytes;

    /// <summary>Gets the capacity of the shader-visible descriptor heap (one descriptor per cached tile, plus two reserved).</summary>
    public int MaxTileDescriptors { get; init; } = 4096;

    /// <summary>Gets the size of one upload-heap chunk in bytes (larger tiles get a dedicated chunk).</summary>
    public ulong UploadChunkBytes { get; init; } = 8UL * 1024 * 1024;

    /// <summary>Gets the <c>Present</c> sync interval (1 = vsync, 0 = present immediately; tests use 0).</summary>
    public uint PresentSyncInterval { get; init; } = 1;

    /// <summary>Gets the backdrop colour used until <see cref="D3D12CanvasRenderer.SetBackdropColor"/> is called.</summary>
    public ColorRgba InitialBackdropColor { get; init; } = ColorRgba.White;

    /// <summary>Validates the options.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    internal void Validate()
    {
        if (!Enum.IsDefined(OutputMode))
        {
            throw new ArgumentOutOfRangeException(nameof(OutputMode), OutputMode, "Unknown output mode.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(TileCacheBudgetBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTileDescriptors, 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(UploadChunkBytes, 64UL * 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PresentSyncInterval, 4u);
    }
}
