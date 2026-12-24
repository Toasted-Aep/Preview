namespace PreviewClone.Rendering.Internal;

/// <summary>Counters of one canvas renderer (diagnostics and tests).</summary>
internal readonly record struct RendererStatistics
{
    /// <summary>Gets the number of frames rendered by <c>RenderFrame</c>.</summary>
    public long FramesRendered { get; init; }

    /// <summary>Gets the number of successful <c>Present</c> calls.</summary>
    public long FramesPresented { get; init; }

    /// <summary>Gets the number of tiles uploaded to the GPU.</summary>
    public long TileUploads { get; init; }

    /// <summary>Gets the number of tile draws served from the cache.</summary>
    public long TileCacheHits { get; init; }

    /// <summary>Gets the number of tiles evicted from the cache.</summary>
    public long TileEvictions { get; init; }

    /// <summary>Gets the total number of tile bytes uploaded.</summary>
    public long UploadedBytes { get; init; }

    /// <summary>Gets the number of cached tiles.</summary>
    public int CachedTileCount { get; init; }

    /// <summary>Gets the GPU size of the cached tiles in bytes.</summary>
    public long CachedTileBytes { get; init; }

    /// <summary>Gets the number of quads drawn in the last composite pass.</summary>
    public int LastFrameDrawCount { get; init; }

    /// <summary>Gets the number of device generations the renderer built resources for.</summary>
    public int DeviceGenerationsUsed { get; init; }

    /// <summary>Gets the swap chain version (incremented whenever the swap chain object is created or released).</summary>
    public long SwapChainVersion { get; init; }

    /// <summary>Gets the number of gain-map and photo-mask textures uploaded alongside tiles.</summary>
    public long AuxiliaryUploads { get; init; }

    /// <summary>Gets the number of tiles drawn through the colour pipeline in the last composite pass.</summary>
    public int LastFrameColorPipelineDraws { get; init; }
}
