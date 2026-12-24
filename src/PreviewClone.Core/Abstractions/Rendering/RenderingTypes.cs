using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>The adapter behind the shared D3D12 device.</summary>
/// <param name="Description">The adapter description.</param>
/// <param name="DedicatedVideoMemory">Dedicated video memory in bytes.</param>
/// <param name="IsSoftware">Whether the adapter is a software rasterizer (WARP).</param>
/// <param name="FeatureLevel">The D3D feature level (e.g. "12_1").</param>
public sealed record GpuAdapterInfo(string Description, long DedicatedVideoMemory, bool IsSoftware, string FeatureLevel)
{
    /// <summary>
    /// Gets the adapter's locally unique identifier (DXGI <c>LUID</c> packed as <c>HighPart &lt;&lt; 32 | LowPart</c>), or 0 when
    /// unknown. Other GPU consumers (the ONNX DirectML execution provider) use it to run on exactly the canvas adapter.
    /// </summary>
    public long Luid { get; init; }
}

/// <summary>The one shared Direct3D 12 device per process (hardware adapter first, WARP fallback).</summary>
public interface IGpuDeviceProvider : IDisposable
{
    /// <summary>Gets the adapter in use.</summary>
    GpuAdapterInfo Adapter { get; }

    /// <summary>Gets a value indicating whether the WARP software adapter is in use.</summary>
    bool IsWarp { get; }

    /// <summary>Raised after the device was removed and recreated; GPU resources must be rebuilt.</summary>
    event EventHandler? DeviceLost;
}

/// <summary>The presentation format of the canvas swap chain.</summary>
public enum CanvasOutputMode
{
    /// <summary>8-bit BGRA (SDR).</summary>
    Sdr8,

    /// <summary>FP16 linear scRGB (HDR-capable).</summary>
    ScRgbFp16,
}

/// <summary>A stable cache key for an uploaded canvas tile. Change <see cref="Revision"/> when the pixels change.</summary>
/// <param name="SourceId">The identifier of the content source: a document, or one page of it.</param>
/// <param name="PageIndex">The page or frame index.</param>
/// <param name="Level">The resolution level (producer-defined, e.g. a quantized zoom).</param>
/// <param name="Column">The tile column.</param>
/// <param name="Row">The tile row.</param>
/// <param name="Revision">The content revision.</param>
public readonly record struct TileKey(Guid SourceId, int PageIndex, int Level, int Column, int Row, long Revision = 0);

/// <summary>One layer of a <see cref="CanvasScene"/>, drawn in order (first = bottom).</summary>
public abstract record CanvasLayer
{
    /// <summary>Gets the layer opacity in [0, 1].</summary>
    public float Opacity { get; init; } = 1f;
}

/// <summary>A textured quad: a tile image drawn into a destination rectangle in view DIPs.</summary>
/// <param name="Key">The cache key (renderers upload each key once).</param>
/// <param name="Buffer">The tile pixels.</param>
/// <param name="Destination">The destination rectangle in view DIPs.</param>
public sealed record CanvasTileLayer(TileKey Key, ImageFrameBuffer Buffer, RectD Destination) : CanvasLayer
{
    /// <summary>
    /// Gets the PDF Dark Appearance parameters (M2), or <see langword="null"/> when the stage is off. The tile shader follows
    /// <see cref="DarkAppearanceMath.ApplyToTile"/>.
    /// </summary>
    public DarkAppearanceParameters? DarkAppearance { get; init; }

    /// <summary>
    /// Gets the Gray8 photo mask (M2; same size as <see cref="Buffer"/>, 255 = photo kept in original colours), or
    /// <see langword="null"/> to map every pixel. Only meaningful with <see cref="DarkAppearance"/>.
    /// </summary>
    /// <remarks>
    /// The renderer samples the mask in normalized tile coordinates, so a mask of a different size still renders (stretched
    /// over the tile); only a mask of the same size as the tile matches the CPU reference
    /// <see cref="DarkAppearanceMath.ApplyToTile"/> exactly.
    /// </remarks>
    /// <exception cref="ArgumentException">The mask is not <see cref="PixelFormatKind.Gray8"/>.</exception>
    public ImageFrameBuffer? PhotoMask
    {
        get;
        init => field = value is null || value.Format == PixelFormatKind.Gray8
            ? value
            : throw new ArgumentException("The photo mask must be Gray8.", nameof(PhotoMask));
    }

    /// <summary>
    /// Gets the Adjust Color stack applied in linear FP16 (M2; <see cref="AdjustmentMath"/>), or <see langword="null"/> when
    /// the stage is off.
    /// </summary>
    public GpuAdjustmentStack? Adjustments { get; init; }

    /// <summary>
    /// Gets the gain map for this tile (M2): the tile's region of the gain map plus the metadata, evaluated with
    /// <see cref="GainMapMath"/> at the current headroom; <see langword="null"/> when the stage is off.
    /// </summary>
    public GainMapImage? GainMap { get; init; }
}

/// <summary>A solid rectangle in view DIPs (page backgrounds and placeholders while tiles render).</summary>
/// <param name="Destination">The rectangle in view DIPs.</param>
/// <param name="Color">The fill colour.</param>
public sealed record CanvasSolidColorLayer(RectD Destination, ColorRgba Color) : CanvasLayer;

/// <summary>An immutable snapshot of what the canvas shows: ordered layers plus the view-to-screen transform.</summary>
public sealed class CanvasScene
{
    /// <summary>Initializes a scene.</summary>
    /// <param name="layers">The layers, bottom first.</param>
    /// <param name="viewport">The viewport; its transform is captured now.</param>
    public CanvasScene(IEnumerable<CanvasLayer> layers, ViewportTransform viewport)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(viewport);
        Layers = layers.ToArray();
        Viewport = viewport;
        ViewToScreen = viewport.ViewToScreen;
    }

    /// <summary>Gets an empty scene with an identity transform.</summary>
    public static CanvasScene Empty { get; } = new([], new ViewportTransform());

    /// <summary>Gets the layers, bottom first.</summary>
    public IReadOnlyList<CanvasLayer> Layers { get; }

    /// <summary>Gets the viewport the scene was built with (its live values may have changed since).</summary>
    public ViewportTransform Viewport { get; }

    /// <summary>Gets the view-to-screen transform captured when the scene was built.</summary>
    public Matrix2D ViewToScreen { get; }

    /// <summary>Gets the tile layers.</summary>
    public IEnumerable<CanvasTileLayer> Tiles => Layers.OfType<CanvasTileLayer>();
}

/// <summary>
/// The per-window canvas renderer: renders the scene into an offscreen <c>R16G16B16A16_FLOAT</c> texture and presents it
/// through a composition swap chain.
/// </summary>
public interface ICanvasRenderer : IDisposable
{
    /// <summary>Gets the composition swap chain (<c>IDXGISwapChain1*</c>) to attach with <c>ISwapChainPanelNative.SetSwapChain</c>.</summary>
    nint SwapChainHandle { get; }

    /// <summary>Gets the presentation format.</summary>
    CanvasOutputMode OutputMode { get; }

    /// <summary>Raised when <see cref="SwapChainHandle"/> changed (device loss); the App re-attaches the swap chain.</summary>
    event EventHandler? SwapChainChanged;

    /// <summary>Resizes the back buffers.</summary>
    /// <param name="pixelWidth">The width in physical pixels.</param>
    /// <param name="pixelHeight">The height in physical pixels.</param>
    /// <param name="compositionScaleX">The panel's composition scale X.</param>
    /// <param name="compositionScaleY">The panel's composition scale Y.</param>
    void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY);

    /// <summary>Sets the canvas backdrop colour (shows through transparent regions).</summary>
    /// <param name="color">The colour.</param>
    void SetBackdropColor(ColorRgba color);

    /// <summary>Sets the scene to draw on the next frame.</summary>
    /// <param name="scene">The scene.</param>
    void SetScene(CanvasScene scene);

    /// <summary>
    /// Says that a document was closed. Its tiles are not kept for a next time any longer; those of the current scene go with the
    /// scene. The default implementation keeps them until the memory is needed.
    /// </summary>
    /// <param name="sourceIds">Each <see cref="TileKey.SourceId"/> of its tiles.</param>
    void ReleaseTiles(IEnumerable<Guid> sourceIds)
    {
    }

    /// <summary>Renders and presents one frame.</summary>
    void RenderFrame();

    /// <summary>
    /// Returns whether <see cref="RenderFrame"/> would block now, because the desktop has not taken the frames before. The default
    /// implementation never does.
    /// </summary>
    /// <param name="ready">Called once, on any thread, when a frame can be rendered. Not called when the result is <see langword="false"/>.</param>
    /// <returns><see langword="false"/> when a frame can be rendered now.</returns>
    bool MustWait(Action ready) => false;

    /// <summary>Reads back the offscreen canvas (tests, screenshots).</summary>
    /// <returns>The canvas pixels.</returns>
    ImageFrameBuffer ReadbackCanvas();

    /// <summary>
    /// Raised on the render thread with the average luminance under each glass capsule, 1–2 frames after the frame that
    /// sampled it (M2). The default implementation never raises it; Rendering's renderer overrides it.
    /// </summary>
    event EventHandler<IReadOnlyList<GlassLuminanceSample>>? GlassLuminanceSampled
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Sets the HDR presentation state for the next frames (M2): in ScRgbFp16 output, content 1.0 is scaled to SDR white and
    /// highlights are tone-mapped to <see cref="HdrPresentationState.Headroom"/>. The default implementation ignores it;
    /// Rendering's renderer overrides it.
    /// </summary>
    /// <param name="state">The state.</param>
    void SetHdrState(HdrPresentationState state)
    {
    }

    /// <summary>
    /// Sets the Liquid Glass scene drawn after the canvas composite in the same back buffer (M2). The default implementation
    /// ignores it; Rendering's renderer overrides it.
    /// </summary>
    /// <param name="scene">The glass scene.</param>
    void SetGlassScene(GlassScene scene)
    {
    }

    /// <summary>
    /// Delivers the per-capsule glass luminance of frames the GPU has already finished, without rendering and without waiting
    /// for the GPU, raising <see cref="GlassLuminanceSampled"/> on the calling thread when values changed (M2). A host that
    /// renders on demand calls it after <see cref="RenderFrame"/> (for example on a short dispatcher tick) until it returns
    /// <see langword="false"/>, so icon colours follow the last frame even when no further frame is rendered.
    /// The default implementation has nothing in flight and returns <see langword="false"/>.
    /// </summary>
    /// <returns><see langword="true"/> while luminance readbacks are still in flight.</returns>
    bool PollGlassLuminance() => false;

    /// <summary>
    /// Gets a value indicating whether <see cref="SetContent"/> accepts GPU content (Milestone 4). The default is
    /// <see langword="false"/>; Rendering's renderer overrides it.
    /// </summary>
    bool SupportsContent => false;

    /// <summary>
    /// Gets a value indicating whether the renderer composites <see cref="CanvasHighlightLayer"/>s with the display-referred
    /// screen blend (M2 dark-aware highlights). When <see langword="false"/> (the default) highlight layers are ignored and the
    /// host must draw dark-appearance highlights itself (the overlay's source-over fallback). Rendering's renderer overrides it.
    /// </summary>
    bool SupportsHighlightLayers => false;

    /// <summary>
    /// Gets a value indicating whether the renderer composites <see cref="CanvasOverlayLayer"/>s under the Liquid Glass pass.
    /// When <see langword="false"/> (the default) the layers are ignored and the host keeps the whole overlay above the canvas.
    /// Rendering's renderer overrides it.
    /// </summary>
    bool SupportsOverlayLayers => false;

    /// <summary>
    /// Attaches GPU-drawn content (a 3D viewport, Milestone 4) drawn into the canvas every frame after the backdrop clear and
    /// before the tile layers, or detaches it with <see langword="null"/>. Detaching waits until the GPU no longer uses the
    /// content, so its owner may release its resources afterwards. The renderer does not own the content.
    /// </summary>
    /// <param name="content">The content, or <see langword="null"/>.</param>
    /// <exception cref="NotSupportedException">The renderer hosts no GPU content (the default for non-null content).</exception>
    /// <exception cref="ArgumentException">The content was made for another renderer implementation.</exception>
    void SetContent(ICanvasContent? content)
    {
        if (content is not null)
        {
            throw new NotSupportedException("This canvas renderer cannot host GPU-drawn content.");
        }
    }
}

/// <summary>Creates canvas renderers (one per window) on the shared device.</summary>
public interface ICanvasRendererFactory
{
    /// <summary>Creates a renderer.</summary>
    /// <returns>The renderer.</returns>
    ICanvasRenderer Create();
}
