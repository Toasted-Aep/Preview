using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering;

/// <summary>
/// The per-window Direct3D 12 canvas renderer: composites the <see cref="CanvasScene"/> (tile quads and solid rectangles
/// through the scene's view-to-screen transform, over the backdrop colour) into an offscreen linear scRGB
/// <c>R16G16B16A16_FLOAT</c> canvas, then presents it through a composition swap chain (FP16 scRGB, or BGRA8 with an
/// sRGB-encoding pass).
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> Call the members from one thread (the UI thread that owns the <c>SwapChainPanel</c>). Members are
/// internally serialised so that device-loss recovery triggered by another renderer can release resources safely.</para>
/// <para><b>Swap chain handle.</b> <see cref="SwapChainHandle"/> is a borrowed <c>IDXGISwapChain3*</c> (valid wherever an
/// <c>IDXGISwapChain1*</c> is expected). The renderer owns the reference; the pointer stays valid until
/// <see cref="SwapChainChanged"/> is raised or the renderer is disposed. <c>ISwapChainPanelNative::SetSwapChain</c> takes its
/// own reference, so the App never calls <c>AddRef</c>/<c>Release</c> on the handle; it attaches it again after every
/// <see cref="SwapChainChanged"/>. The handle is <c>0</c> until the first non-empty <see cref="Resize"/>.</para>
/// <para><b>Tiles.</b> Each <see cref="TileKey"/> is uploaded once (BGRA8 as <c>B8G8R8A8_UNORM</c> decoded from sRGB in the
/// shader; float formats as <c>R16G16B16A16_FLOAT</c>; gray as <c>R8_UNORM</c>) and kept in an LRU cache bounded by
/// <see cref="D3D12CanvasRendererOptions.TileCacheBudgetBytes"/>. A key that arrives with different dimensions or format
/// is re-uploaded; otherwise producers must bump <see cref="TileKey.Revision"/> when pixels change.</para>
/// <para><b>Colour pipeline (Milestone 2).</b> A tile with <see cref="CanvasTileLayer.GainMap"/>,
/// <see cref="CanvasTileLayer.Adjustments"/> or <see cref="CanvasTileLayer.DarkAppearance"/> is drawn through the per-tile
/// colour pipeline: sRGB decode → gain map (weight for the <em>current</em> <see cref="SetHdrState"/> headroom) → sharpen
/// → point adjustments in unbounded linear light → OKLCH dark appearance mixed with the original by
/// <see cref="CanvasTileLayer.PhotoMask"/>. The gain map and the photo mask are uploaded once and cached with their tile
/// (same LRU entry, counted against the same budget); a different buffer instance for the same key is re-uploaded.</para>
/// <para><b>Frame stages.</b> Composite (backdrop clear, then the attached <see cref="ICanvasContentSource"/> of
/// <see cref="SetContent"/> — Milestone 4 3D content — then tiles into the FP16 canvas) → post-composite pass (the Liquid Glass seam, see
/// <see cref="ICanvasPostCompositePass"/>) → present (soft-knee tone-map to the current headroom, scaled to the SDR white
/// level in scRGB; a clamp plus sRGB encoding for BGRA8).</para>
/// <para><b>Liquid Glass (Milestone 2).</b> The built-in <see cref="Internal.GlassPass"/> is the default post-composite pass: for
/// an enabled <see cref="SetGlassScene"/> scene it blurs the canvas under the toolbar band and around the capsules
/// (dual-Kawase pyramid), draws the scroll-edge band and the refracting capsules into the canvas before the present pass,
/// and reports each capsule's average luminance through <see cref="GlassLuminanceSampled"/>. Capsule rectangles are DIPs
/// scaled by the composition scale of <see cref="Resize"/>. A disabled scene costs nothing.</para>
/// </remarks>
public sealed unsafe partial class D3D12CanvasRenderer : ICanvasRenderer, ICanvasTextureSource
{
    /// <summary>The number of frames the CPU may record ahead of the GPU.</summary>
    public const int FramesInFlight = 2;

    /// <summary>The number of swap chain buffers (flip-sequential).</summary>
    public const int BackBufferCount = 3;

    /// <summary>The largest supported canvas or tile dimension (<c>D3D12_REQ_TEXTURE2D_U_OR_V_DIMENSION</c>).</summary>
    public const int MaxTextureDimension = 16384;

    /// <summary>Gets the default accent colour of accent-filled glass capsules: the Windows 11 default accent blue <c>#0078D4</c>.</summary>
    public static ColorRgba DefaultGlassAccentColor { get; } = new(0x00, 0x78, 0xD4, 0xFF);

    private const int NullSrvIndex = 0;
    private const int CanvasSrvIndex = 1;
    private const int GlassSrvBase = 2;
    private const int HighlightSrvBase = GlassSrvBase + GlassPass.DescriptorCount;
    private const int OverlaySrvBase = HighlightSrvBase + HighlightScreenPass.DescriptorCount;
    private const int ReservedSrvCount = OverlaySrvBase + OverlayPixelsPass.DescriptorCount;
    private const int CanvasRtvIndex = 0;
    private const int ProbeRtvIndex = 1 + BackBufferCount;
    private const int HighlightMaskRtvIndex = 2 + BackBufferCount;
    private const int RtvCount = 3 + BackBufferCount;

    private readonly Lock _sync = new();
    private readonly D3D12DeviceProvider _provider;
    private readonly D3D12CanvasRendererOptions _options;
    private readonly ILogger _logger;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private FramePacer? _pacer;
    private readonly TileLruCache<CachedTile> _tileCache;
    private readonly List<DeferredRelease> _deferred = [];
    private readonly HashSet<Guid> _closedSources = [];
    private readonly List<PreparedDraw> _draws = [];
    private readonly List<ResourceBarrier> _uploadBarriers = [];
    private readonly List<CachedTile> _evicted = [];
    private readonly ID3D12Resource?[] _backBuffers = new ID3D12Resource?[BackBufferCount];
    private readonly FrameContext?[] _frames = new FrameContext?[FramesInFlight];

    // Device-generation resources.
    private D3D12DeviceContext? _context;
    private ID3D12Fence? _fence;
    private ID3D12GraphicsCommandList? _commandList;
    private DescriptorAllocator? _srvHeap;
    private DescriptorAllocator? _rtvHeap;
    private CanvasPipeline? _pipeline;
    private ulong _nextFenceValue = 1;
    private ulong _lastSubmittedFenceValue;
    private int _frameIndex;

    // Size-dependent resources.
    private IDXGISwapChain3? _swapChain;
    private ID3D12Resource? _canvas;
    private ID3D12Resource? _presentProbe;
    private Format _presentFormat;
    private ulong _neutralColorConstants;

    // State.
    private int _width;
    private int _height;
    private float _compositionScaleX = 1f;
    private float _compositionScaleY = 1f;
    private CanvasScene _scene = CanvasScene.Empty;
    private ColorRgba _backdrop;
    private bool _canvasDirty = true;
    private long _frameSerial;
    private long _swapChainVersion;
    private CanvasOutputMode _outputMode;
    private string? _swapChainError;
    private bool _disposed;
    private RendererStatistics _statistics;
    private EventHandler? _canvasRecreated;
    private HdrPresentationState _hdrState = HdrPresentationState.Sdr;
    private GlassScene _glassScene = GlassScene.Disabled;
    private ICanvasPostCompositePass? _postCompositePass;
    private ICanvasContentSource? _content;
    private bool _contentFailureLogged;
    private IReadOnlyList<GlassLuminanceSample>? _pendingLuminance;
    private ColorRgba _glassAccentColor = DefaultGlassAccentColor;
    private readonly Action _waitForGpuIdle;

    /// <summary>Creates a renderer on the shared device.</summary>
    /// <param name="provider">The device provider.</param>
    /// <param name="options">The options, or <see langword="null"/> for <see cref="D3D12CanvasRendererOptions.Default"/>.</param>
    /// <param name="logger">The logger.</param>
    /// <exception cref="ShaderCompilationException">The embedded shaders failed to compile.</exception>
    public D3D12CanvasRenderer(D3D12DeviceProvider provider, D3D12CanvasRendererOptions? options = null, ILogger<D3D12CanvasRenderer>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _options = options ?? D3D12CanvasRendererOptions.Default;
        _options.Validate();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _outputMode = _options.OutputMode;
        _backdrop = _options.InitialBackdropColor;
        _tileCache = new TileLruCache<CachedTile>(_options.TileCacheBudgetBytes);
        _waitForGpuIdle = WaitForGpuIdle;
        _postCompositePass = new GlassPass(RaiseGlassLuminanceSampled);
        _provider.DeviceRemoving += OnDeviceRemoving;
        try
        {
            lock (_sync)
            {
                EnsureDeviceResources();
            }
        }
        catch
        {
            _provider.DeviceRemoving -= OnDeviceRemoving;
            lock (_sync)
            {
                ReleaseDeviceResources();
            }

            _postCompositePass?.Dispose();
            _fenceEvent.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public event EventHandler? SwapChainChanged;

    /// <inheritdoc />
    /// <remarks>
    /// Raised on the render thread by the Liquid Glass pass (installed through <see cref="PostCompositePass"/>) with 1–2 frames
    /// of latency, only when the set of capsules or a value changed (by more than 0.002). A host that renders on demand calls
    /// <see cref="PollGlassLuminance"/> after its last frame so the final values still arrive. Not raised when a custom
    /// <see cref="PostCompositePass"/> replaced the built-in glass pass and does not deliver samples.
    /// </remarks>
    public event EventHandler<IReadOnlyList<GlassLuminanceSample>>? GlassLuminanceSampled;

    /// <summary>Gets the HDR presentation state last passed to <see cref="SetHdrState"/>.</summary>
    public HdrPresentationState HdrState
    {
        get
        {
            lock (_sync)
            {
                return _hdrState;
            }
        }
    }

    /// <summary>Gets the glass scene last passed to <see cref="SetGlassScene"/>.</summary>
    public GlassScene GlassScene
    {
        get
        {
            lock (_sync)
            {
                return _glassScene;
            }
        }
    }

    /// <summary>
    /// Gets or sets the pass recorded between the canvas composite and the present pass (the Liquid Glass seam). The renderer
    /// owns the pass: replacing or clearing it, and disposing the renderer, dispose the previous pass once the GPU is idle.
    /// </summary>
    internal ICanvasPostCompositePass? PostCompositePass
    {
        get
        {
            lock (_sync)
            {
                return _postCompositePass;
            }
        }

        set
        {
            ICanvasPostCompositePass? previous;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                previous = _postCompositePass;
                if (ReferenceEquals(previous, value))
                {
                    return;
                }

                if (previous is not null)
                {
                    WaitForGpuIdle();
                }

                _postCompositePass = value;
                _canvasDirty = true;
            }

            previous?.Dispose();
        }
    }
    /// <summary>Gets a value indicating whether <see cref="SetContent"/> accepts GPU content (always <see langword="true"/>).</summary>
    public bool SupportsContent => true;

    /// <summary>Gets the attached GPU content (Milestone 4: a 3D viewport), or <see langword="null"/>.</summary>
    public ICanvasContentSource? Content
    {
        get
        {
            lock (_sync)
            {
                return _content;
            }
        }
    }

    /// <summary>
    /// Attaches GPU content drawn into the canvas every frame after the backdrop clear and before the tile layers (see
    /// <see cref="ICanvasContentSource"/>), or detaches it with <see langword="null"/>. Replacing or detaching waits until the
    /// GPU finished the frames that used the previous content, so its owner may release it afterwards. The renderer does not
    /// own the content; while content is attached, <see cref="ReadbackCanvas"/> always records a fresh frame.
    /// </summary>
    /// <param name="content">The content (an <see cref="ICanvasContentSource"/>), or <see langword="null"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="content"/> is not an <see cref="ICanvasContentSource"/>.</exception>
    /// <exception cref="ObjectDisposedException">The renderer was disposed.</exception>
    public void SetContent(ICanvasContent? content)
    {
        if (content is not null and not ICanvasContentSource)
        {
            throw new ArgumentException($"Canvas content for this renderer must implement {nameof(ICanvasContentSource)}.", nameof(content));
        }

        var source = (ICanvasContentSource?)content;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ReferenceEquals(_content, source))
            {
                return;
            }

            if (_content is not null)
            {
                try
                {
                    WaitForGpuIdle();
                }
                catch (Exception ex) when (IsDeviceLoss(ex))
                {
                    _logger.LogDebug(ex, "Device already lost while detaching canvas content.");
                }
            }

            _content = source;
            _contentFailureLogged = false;
            _canvasDirty = true;
        }
    }

    /// <inheritdoc />
    event EventHandler? ICanvasTextureSource.CanvasRecreated
    {
        add => _canvasRecreated += value;
        remove => _canvasRecreated -= value;
    }

    /// <inheritdoc />
    /// <remarks>A borrowed <c>IDXGISwapChain3*</c>; see the type remarks for the reference-counting contract.</remarks>
    public nint SwapChainHandle
    {
        get
        {
            lock (_sync)
            {
                return _swapChain?.NativePointer ?? 0;
            }
        }
    }

    /// <inheritdoc />
    public CanvasOutputMode OutputMode
    {
        get
        {
            lock (_sync)
            {
                return _outputMode;
            }
        }
    }

    /// <summary>Gets the current canvas width in physical pixels.</summary>
    public int PixelWidth => Volatile.Read(ref _width);

    /// <summary>Gets the current canvas height in physical pixels.</summary>
    public int PixelHeight => Volatile.Read(ref _height);

    /// <summary>Gets the reason the composition swap chain could not be created, or <see langword="null"/>.</summary>
    /// <remarks>Without a swap chain the renderer still renders and reads back the canvas, but does not present.</remarks>
    public string? SwapChainError
    {
        get
        {
            lock (_sync)
            {
                return _swapChainError;
            }
        }
    }

    /// <summary>Gets a snapshot of the renderer counters.</summary>
    internal RendererStatistics Statistics
    {
        get
        {
            lock (_sync)
            {
                return _statistics with
                {
                    CachedTileCount = _tileCache.Count,
                    CachedTileBytes = _tileCache.TotalBytes,
                    SwapChainVersion = _swapChainVersion,
                };
            }
        }
    }

    /// <summary>Gets the composition scale last passed to <see cref="Resize"/>.</summary>
    internal (float X, float Y) CompositionScale
    {
        get
        {
            lock (_sync)
            {
                return (_compositionScaleX, _compositionScaleY);
            }
        }
    }

    /// <summary>Gets the swap chain matrix transform (inverse composition scale), or <see langword="null"/> without a swap chain.</summary>
    internal Matrix3x2? SwapChainMatrixTransform
    {
        get
        {
            lock (_sync)
            {
                return _swapChain?.MatrixTransform;
            }
        }
    }

    /// <summary>Gets the description of the swap chain, or <see langword="null"/> without one.</summary>
    internal SwapChainDescription1? SwapChainDescription
    {
        get
        {
            lock (_sync)
            {
                return _swapChain?.Description1;
            }
        }
    }

    /// <inheritdoc />
    ID3D12Resource? ICanvasTextureSource.CanvasTexture => _canvas;

    /// <inheritdoc />
    Format ICanvasTextureSource.CanvasFormat => CanvasPipeline.CanvasFormat;

    /// <inheritdoc />
    int ICanvasTextureSource.CanvasWidth => _canvas is null ? 0 : _width;

    /// <inheritdoc />
    int ICanvasTextureSource.CanvasHeight => _canvas is null ? 0 : _height;

    /// <inheritdoc />
    ResourceStates ICanvasTextureSource.CanvasStateBetweenPasses => ResourceStates.PixelShaderResource;

    /// <inheritdoc />
    ID3D12DescriptorHeap? ICanvasTextureSource.ShaderResourceHeap => _srvHeap?.Heap;

    /// <inheritdoc />
    GpuDescriptorHandle ICanvasTextureSource.CanvasSrvGpuHandle => _srvHeap?.GetGpuHandle(CanvasSrvIndex) ?? default;

    /// <inheritdoc />
    long ICanvasTextureSource.DeviceGeneration => _context?.Generation ?? 0;

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">A size is negative or above <see cref="MaxTextureDimension"/>, or a scale is not positive and finite.</exception>
    public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(pixelHeight);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pixelWidth, MaxTextureDimension);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pixelHeight, MaxTextureDimension);
        if (!(compositionScaleX > 0) || !float.IsFinite(compositionScaleX))
        {
            throw new ArgumentOutOfRangeException(nameof(compositionScaleX), compositionScaleX, "Composition scale must be positive and finite.");
        }

        if (!(compositionScaleY > 0) || !float.IsFinite(compositionScaleY))
        {
            throw new ArgumentOutOfRangeException(nameof(compositionScaleY), compositionScaleY, "Composition scale must be positive and finite.");
        }

        RunWithDeviceRecovery(() =>
        {
            EnsureDeviceResources();
            _compositionScaleX = compositionScaleX;
            _compositionScaleY = compositionScaleY;

            if (pixelWidth == 0 || pixelHeight == 0)
            {
                // Minimised or collapsed: keep the current resources, render nothing until a real size arrives.
                Volatile.Write(ref _width, pixelWidth);
                Volatile.Write(ref _height, pixelHeight);
                return;
            }

            if (pixelWidth == _width && pixelHeight == _height && _canvas is not null)
            {
                ApplySwapChainTransform();
                return;
            }

            WaitForGpuIdle();
            RetireDeferred(ulong.MaxValue);
            ReleaseSizeDependentResources(releaseSwapChain: false);
            Volatile.Write(ref _width, pixelWidth);
            Volatile.Write(ref _height, pixelHeight);
            CreateSizeDependentResources();
            _canvasDirty = true;
        });
    }

    /// <inheritdoc />
    public void SetBackdropColor(ColorRgba color)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_backdrop != color)
            {
                _backdrop = color;
                _canvasDirty = true;
            }
        }
    }

    /// <inheritdoc />
    public void SetScene(CanvasScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _scene = scene;
            _canvasDirty = true;
            ReleaseClosedSources();
        }
    }

    /// <inheritdoc />
    public void ReleaseTiles(IEnumerable<Guid> sourceIds)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        lock (_sync)
        {
            if (!_disposed)
            {
                _closedSources.UnionWith(sourceIds);
                ReleaseClosedSources();
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The state drives the present pass in <see cref="CanvasOutputMode.ScRgbFp16"/> output (canvas 1.0 = SDR white is scaled
    /// to <see cref="HdrPresentationState.ScRgbSdrWhite"/> and highlights are soft-knee tone-mapped to the headroom; headroom
    /// 1.0 reproduces SDR exactly) and the weight of every gain-map tile. With an 8-bit swap chain the effective headroom is
    /// 1.0. Takes effect with the next <see cref="RenderFrame"/>.
    /// </remarks>
    public void SetHdrState(HdrPresentationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hdrState != state)
            {
                _hdrState = state;
                _canvasDirty = true;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Stores the scene for the post-composite (Liquid Glass) pass; it is handed to <see cref="PostCompositePass"/> every frame.
    /// The built-in glass pass draws it from the next frame on; <see cref="GlassScene.Enabled"/> = <see langword="false"/>
    /// skips the pass entirely.
    /// </remarks>
    public void SetGlassScene(GlassScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _glassScene = scene;
            _canvasDirty = true;
        }
    }

    /// <summary>
    /// Queues per-capsule luminance samples for <see cref="GlassLuminanceSampled"/> (called by the glass pass on the render thread,
    /// under the renderer lock). The event is raised on the same thread right after the lock is released, so handlers may call
    /// back into the renderer; when several sets arrive before that, only the newest is raised.
    /// </summary>
    /// <param name="samples">The samples.</param>
    internal void RaiseGlassLuminanceSampled(IReadOnlyList<GlassLuminanceSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        lock (_sync)
        {
            _pendingLuminance = samples;
        }
    }

    /// <summary>
    /// Delivers the per-capsule luminance of frames the GPU has finished since the last frame, without rendering and without
    /// waiting for the GPU, raising <see cref="GlassLuminanceSampled"/> on the calling (render) thread when values changed.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> while luminance readbacks are still in flight. A host that renders on demand calls this after
    /// <see cref="RenderFrame"/> (for example on a low-priority dispatcher tick) until it returns <see langword="false"/>, so the
    /// icon colours follow the last frame even when no further frame is rendered.
    /// </returns>
    public bool PollGlassLuminance()
    {
        var pending = false;
        RunWithDeviceRecovery(() =>
        {
            if (_postCompositePass is not null && _fence is not null)
            {
                pending = _postCompositePass.DeliverCompletedReadbacks(CompletedFrameSerial());
            }
        });

        return pending;
    }

    /// <summary>
    /// Gets or sets the sRGB colour of accent-filled glass capsules (<see cref="GlassCapsule.IsAccentFilled"/>), normally the
    /// Windows <c>SystemAccentColor</c>; defaults to <see cref="DefaultGlassAccentColor"/>. Opaque; alpha is ignored. A non-null
    /// <see cref="GlassScene.AccentColor"/> takes precedence over this value.
    /// </summary>
    public ColorRgba GlassAccentColor
    {
        get
        {
            lock (_sync)
            {
                return _glassAccentColor;
            }
        }

        set
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_glassAccentColor != value)
                {
                    _glassAccentColor = value;
                    _canvasDirty = true;
                }
            }
        }
    }

    /// <summary>Gets the built-in Liquid Glass pass when it is the installed <see cref="PostCompositePass"/> (tests and diagnostics).</summary>
    internal GlassPass? GlassPass
    {
        get
        {
            lock (_sync)
            {
                return _postCompositePass as GlassPass;
            }
        }
    }

    /// <inheritdoc />
    public bool MustWait(Action ready)
    {
        ArgumentNullException.ThrowIfNull(ready);
        lock (_sync)
        {
            return !_disposed && _pacer is { } pacer && pacer.MustWait(ready);
        }
    }

    /// <inheritdoc />
    /// <remarks>Does nothing while the renderer has no size. Without a swap chain (see <see cref="SwapChainError"/>) only the canvas is rendered.</remarks>
    public void RenderFrame()
        => RunWithDeviceRecovery(() =>
        {
            EnsureDeviceResources();
            if (_width == 0 || _height == 0 || _canvas is null)
            {
                return;
            }

            // Stage 1: composite; stage 2: post-composite hook (glass); stage 3: present.
            var frame = BeginFrame();
            RecordCanvas(frame);
            RecordPostComposite(frame);
            var presenting = _swapChain is not null;
            if (presenting)
            {
                var index = (int)_swapChain!.CurrentBackBufferIndex;
                RecordPresent(_backBuffers[index]!, _rtvHeap!.GetCpuHandle(1 + index), _presentFormat, ResourceStates.Present);
            }

            Submit();
            if (presenting)
            {
                _pacer?.BeforePresent();
                var result = _swapChain!.Present(_options.PresentSyncInterval, PresentFlags.None);
                result.CheckError();
                _statistics = _statistics with { FramesPresented = _statistics.FramesPresented + 1 };
            }

            Signal(frame);
            _canvasDirty = false;
            _statistics = _statistics with { FramesRendered = _statistics.FramesRendered + 1 };
            FlushDebugMessages();
        });

    /// <inheritdoc />
    /// <remarks>
    /// Renders the current scene first when it changed since the last frame. Returns linear scRGB, premultiplied
    /// <see cref="PixelFormatKind.Rgba16Float"/> pixels of the whole canvas.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The renderer has no size yet.</exception>
    public ImageFrameBuffer ReadbackCanvas()
    {
        ImageFrameBuffer? result = null;
        RunWithDeviceRecovery(() =>
        {
            EnsureDeviceResources();
            if (_width == 0 || _height == 0 || _canvas is null)
            {
                throw new InvalidOperationException("The canvas has no size; call Resize with a non-empty size first.");
            }

            if (_canvasDirty || _content is not null)
            {
                var renderFrame = BeginFrame();
                RecordCanvas(renderFrame);
                RecordPostComposite(renderFrame);
                Submit();
                Signal(renderFrame);
                _canvasDirty = false;
            }

            result = CopyTextureToCpu(_canvas, ResourceStates.PixelShaderResource, PixelFormatKind.Rgba16Float);
            FlushDebugMessages();
        });

        return result!;
    }

    /// <summary>
    /// Renders the full frame (composite, post-composite pass and present pass) into an offscreen texture of the present format
    /// and reads it back: <see cref="PixelFormatKind.Rgba16Float"/> scRGB for <see cref="CanvasOutputMode.ScRgbFp16"/> output,
    /// <see cref="PixelFormatKind.Bgra8Premultiplied"/> sRGB for <see cref="CanvasOutputMode.Sdr8"/>. Used by tests and
    /// diagnostics to inspect exactly what the swap chain receives.
    /// </summary>
    /// <returns>The presented pixels.</returns>
    /// <exception cref="InvalidOperationException">The renderer has no size yet.</exception>
    internal ImageFrameBuffer ReadbackPresentedFrame()
    {
        ImageFrameBuffer? result = null;
        RunWithDeviceRecovery(() =>
        {
            EnsureDeviceResources();
            if (_width == 0 || _height == 0 || _canvas is null)
            {
                throw new InvalidOperationException("The canvas has no size; call Resize with a non-empty size first.");
            }

            var format = PresentsScRgb ? CanvasPipeline.ScRgbPresentFormat : CanvasPipeline.Sdr8PresentFormat;
            var probe = EnsurePresentProbe(format);
            var frame = BeginFrame();
            RecordCanvas(frame);
            RecordPostComposite(frame);
            RecordPresent(probe, _rtvHeap!.GetCpuHandle(ProbeRtvIndex), format, ResourceStates.CopySource);
            Submit();
            Signal(frame);
            _canvasDirty = false;
            result = CopyTextureToCpu(
                probe,
                ResourceStates.CopySource,
                format == CanvasPipeline.ScRgbPresentFormat ? PixelFormatKind.Rgba16Float : PixelFormatKind.Bgra8Premultiplied);
            FlushDebugMessages();
        });

        return result!;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ICanvasPostCompositePass? pass;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _provider.DeviceRemoving -= OnDeviceRemoving;
            try
            {
                WaitForGpuIdle();
            }
            catch (Exception ex) when (IsDeviceLoss(ex))
            {
                _logger.LogDebug(ex, "Device already lost while disposing the canvas renderer.");
            }

            ReleaseDeviceResources();
            _content = null;
            pass = _postCompositePass;
            _postCompositePass = null;
        }

        pass?.Dispose();
        _fenceEvent.Dispose();
    }

    /// <summary>Waits until the GPU finished all work submitted so far (tests and shutdown).</summary>
    internal void WaitForIdle()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            WaitForGpuIdle();
            RetireDeferred(_fence?.CompletedValue ?? ulong.MaxValue);
        }
    }

    private static bool IsDeviceLoss(Exception exception) => DxgiErrors.IsDeviceLoss(exception);

    private void RunWithDeviceRecovery(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            long observedGeneration;
            long versionBefore;
            long versionAfter;
            IReadOnlyList<GlassLuminanceSample>? luminance;
            var lost = false;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                versionBefore = _swapChainVersion;
                observedGeneration = _context?.Generation ?? 0;
                try
                {
                    action();
                }
                catch (Exception ex) when (attempt == 0 && (IsDeviceLoss(ex) || IsCurrentDeviceRemoved()))
                {
                    _logger.LogWarning(ex, "Device loss detected by the canvas renderer.");
                    observedGeneration = _context?.Generation ?? observedGeneration;
                    lost = true;
                }

                versionAfter = _swapChainVersion;
                luminance = _pendingLuminance;
                _pendingLuminance = null;
            }

            if (versionAfter != versionBefore)
            {
                SwapChainChanged?.Invoke(this, EventArgs.Empty);
            }

            if (luminance is not null)
            {
                GlassLuminanceSampled?.Invoke(this, luminance);
            }

            if (!lost)
            {
                return;
            }

            // Outside our lock: recovery calls back into OnDeviceRemoving, which takes it.
            _provider.HandleDeviceRemoved(observedGeneration);
        }
    }

    private bool IsCurrentDeviceRemoved()
    {
        try
        {
            return _context is not null && _context.Device.DeviceRemovedReason.Failure;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void OnDeviceRemoving(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                ReleaseDeviceResources();
            }
        }
    }

    // ---------------------------------------------------------------- device resources

    private void EnsureDeviceResources()
    {
        var context = _provider.Context;
        if (_context is not null && ReferenceEquals(_context, context))
        {
            return;
        }

        ReleaseDeviceResources();
        var device = context.Device;
        var shaders = ShaderCompiler.GetCanvasShaders();
        try
        {
            _fence = device.CreateFence(0);
            _fence.Name = "PreviewClone canvas fence";
            _nextFenceValue = 1;
            _lastSubmittedFenceValue = 0;
            for (var i = 0; i < FramesInFlight; i++)
            {
                var allocator = device.CreateCommandAllocator(CommandListType.Direct);
                allocator.Name = $"PreviewClone canvas allocator {i}";
                _frames[i] = new FrameContext(allocator, new UploadArena(device, _options.UploadChunkBytes, $"PreviewClone canvas frame {i}"));
            }

            _commandList = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, _frames[0]!.Allocator, null);
            _commandList.Name = "PreviewClone canvas command list";
            _commandList.Close();

            _srvHeap = new DescriptorAllocator(
                device,
                DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
                _options.MaxTileDescriptors + ReservedSrvCount,
                shaderVisible: true,
                ReservedSrvCount,
                "PreviewClone canvas SRV heap");
            _rtvHeap = new DescriptorAllocator(device, DescriptorHeapType.RenderTargetView, RtvCount, shaderVisible: false, RtvCount, "PreviewClone canvas RTV heap");
            CreateNullSrv(device, NullSrvIndex);
            CreateNullSrv(device, CanvasSrvIndex);
            InitializeHighlightDescriptors(device);
            InitializeOverlayDescriptors(device);
            _pipeline = new CanvasPipeline(device, shaders);
            _context = context;
            _frameIndex = 0;
            _canvasDirty = true;
            _statistics = _statistics with { DeviceGenerationsUsed = _statistics.DeviceGenerationsUsed + 1 };

            if (_width > 0 && _height > 0)
            {
                CreateSizeDependentResources();
            }
        }
        catch
        {
            ReleaseDeviceResources();
            throw;
        }
    }

    private void CreateNullSrv(ID3D12Device device, int index)
    {
        var description = CreateSrvDescription(Format.R8G8B8A8_UNorm);
        device.CreateShaderResourceView(null, description, _srvHeap!.GetCpuHandle(index));
    }

    private static ShaderResourceViewDescription CreateSrvDescription(Format format)
        => new()
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };

    private void ReleaseDeviceResources()
    {
        ReleaseSizeDependentResources(releaseSwapChain: true);
        _highlightPass.ReleaseDeviceResources();
        _overlayPass.ReleaseDeviceResources();
        try
        {
            _postCompositePass?.ReleaseDeviceResources();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The post-composite pass failed to release its device resources.");
        }

        try
        {
            _content?.ReleaseDeviceResources();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The canvas content failed to release its device resources.");
        }

        _evicted.Clear();
        _tileCache.Clear(_evicted);
        foreach (var tile in _evicted)
        {
            tile.Texture.Dispose();
            tile.GainMap?.Texture.Dispose();
            tile.PhotoMask?.Texture.Dispose();
        }

        _evicted.Clear();
        foreach (var item in _deferred)
        {
            item.Resource?.Dispose();
        }

        _deferred.Clear();
        _draws.Clear();
        _uploadBarriers.Clear();
        for (var i = 0; i < _frames.Length; i++)
        {
            _frames[i]?.Dispose();
            _frames[i] = null;
        }

        _commandList?.Dispose();
        _commandList = null;
        _pipeline?.Dispose();
        _pipeline = null;
        _srvHeap?.Dispose();
        _srvHeap = null;
        _rtvHeap?.Dispose();
        _rtvHeap = null;
        _fence?.Dispose();
        _fence = null;
        _context = null;
    }

    // ---------------------------------------------------------------- size-dependent resources

    private void CreateSizeDependentResources()
    {
        var device = _context!.Device;
        var width = (uint)_width;
        var height = (uint)_height;

        _canvas = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(CanvasPipeline.CanvasFormat, width, height, arraySize: 1, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.PixelShaderResource);
        _canvas.Name = $"PreviewClone canvas {width}x{height} (scRGB FP16)";
        device.CreateRenderTargetView(_canvas, null, _rtvHeap!.GetCpuHandle(CanvasRtvIndex));
        device.CreateShaderResourceView(_canvas, CreateSrvDescription(CanvasPipeline.CanvasFormat), _srvHeap!.GetCpuHandle(CanvasSrvIndex));

        if (_swapChain is null)
        {
            CreateSwapChain(width, height);
        }
        else
        {
            var result = _swapChain.ResizeBuffers(BackBufferCount, width, height, Format.Unknown, SwapChainFlags.FrameLatencyWaitableObject);
            result.CheckError();
            ApplyColorSpace(_swapChain, _outputMode);
        }

        if (_swapChain is not null)
        {
            for (var i = 0; i < BackBufferCount; i++)
            {
                var buffer = _swapChain.GetBuffer<ID3D12Resource>((uint)i);
                buffer.Name = $"PreviewClone swap chain buffer {i}";
                _backBuffers[i] = buffer;
                device.CreateRenderTargetView(buffer, null, _rtvHeap.GetCpuHandle(1 + i));
            }

            ApplySwapChainTransform();
        }

        _canvasDirty = true;
        _canvasRecreated?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseSizeDependentResources(bool releaseSwapChain)
    {
        ReleaseHighlightSizeResources();
        ReleaseOverlaySizeResources();
        _presentProbe?.Dispose();
        _presentProbe = null;
        for (var i = 0; i < _backBuffers.Length; i++)
        {
            _backBuffers[i]?.Dispose();
            _backBuffers[i] = null;
        }

        if (releaseSwapChain && _swapChain is not null)
        {
            _pacer?.Dispose();
            _pacer = null;
            _swapChain.Dispose();
            _swapChain = null;
            _swapChainVersion++;
        }

        if (_canvas is not null)
        {
            _canvas.Dispose();
            _canvas = null;
            if (_srvHeap is not null && _context is not null)
            {
                CreateNullSrv(_context.Device, CanvasSrvIndex);
            }
        }
    }

    private void CreateSwapChain(uint width, uint height)
    {
        var requested = _options.OutputMode;
        var modes = requested == CanvasOutputMode.ScRgbFp16
            ? new[] { CanvasOutputMode.ScRgbFp16, CanvasOutputMode.Sdr8 }
            : new[] { CanvasOutputMode.Sdr8 };
        Exception? lastError = null;
        foreach (var mode in modes)
        {
            IDXGISwapChain3? swapChain = null;
            try
            {
                var format = mode == CanvasOutputMode.ScRgbFp16 ? CanvasPipeline.ScRgbPresentFormat : CanvasPipeline.Sdr8PresentFormat;
                var description = new SwapChainDescription1
                {
                    Width = width,
                    Height = height,
                    Format = format,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = BackBufferCount,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipSequential,
                    AlphaMode = AlphaMode.Premultiplied,
                    Flags = SwapChainFlags.FrameLatencyWaitableObject,
                };

                using (var swapChain1 = _context!.Factory.CreateSwapChainForComposition(_context.DirectQueue, description))
                {
                    swapChain = swapChain1.QueryInterface<IDXGISwapChain3>();
                }

                if (!ApplyColorSpace(swapChain, mode))
                {
                    throw new NotSupportedException($"The swap chain does not support the colour space required by {mode}.");
                }

                _swapChain = swapChain;
                _pacer = new FramePacer(swapChain);
                _presentFormat = format;
                _outputMode = mode;
                _swapChainError = null;
                _swapChainVersion++;
                if (mode != requested)
                {
                    _logger.LogWarning("FP16 scRGB composition swap chain unavailable ({Error}); presenting BGRA8 SDR.", lastError?.Message);
                }

                return;
            }
            catch (Exception ex) when (!IsDeviceLoss(ex))
            {
                swapChain?.Dispose();
                lastError = ex;
            }
        }

        // Headless: keep rendering into the canvas (readback still works) but never present.
        _swapChain = null;
        _outputMode = requested;
        _swapChainError = lastError?.Message ?? "Unknown error.";
        _logger.LogError(lastError, "Creating the composition swap chain failed; the canvas renders without presenting.");
    }

    private static bool ApplyColorSpace(IDXGISwapChain3 swapChain, CanvasOutputMode mode)
    {
        var colorSpace = mode == CanvasOutputMode.ScRgbFp16 ? ColorSpaceType.RgbFullG10NoneP709 : ColorSpaceType.RgbFullG22NoneP709;
        var support = swapChain.CheckColorSpaceSupport(colorSpace);
        if ((support & SwapChainColorSpaceSupportFlags.Present) == 0)
        {
            return false;
        }

        swapChain.SetColorSpace1(colorSpace);
        return true;
    }

    private void ApplySwapChainTransform()
    {
        if (_swapChain is not null)
        {
            // The panel scales its content by the composition scale; the inverse keeps one swap chain pixel = one physical pixel.
            _swapChain.MatrixTransform = new Matrix3x2(1f / _compositionScaleX, 0f, 0f, 1f / _compositionScaleY, 0f, 0f);
        }
    }

    // ---------------------------------------------------------------- frames and fences

    private FrameContext BeginFrame()
    {
        _frameIndex = (_frameIndex + 1) % FramesInFlight;
        var frame = _frames[_frameIndex]!;
        WaitForFence(frame.FenceValue);
        RetireDeferred(_fence!.CompletedValue);
        frame.Allocator.Reset();
        frame.Uploads.Reset();
        _commandList!.Reset(frame.Allocator, null);
        _frameSerial++;
        return frame;
    }

    private void Submit()
    {
        _commandList!.Close();
        _context!.DirectQueue.ExecuteCommandList(_commandList);
    }

    private void Signal(FrameContext frame)
    {
        var value = _nextFenceValue++;
        _context!.DirectQueue.Signal(_fence!, value).CheckError();
        frame.FenceValue = value;
        frame.Serial = _frameSerial;
        _lastSubmittedFenceValue = value;
    }

    /// <summary>The newest frame serial whose GPU work has completed (readbacks recorded in it may be mapped without waiting).</summary>
    private long CompletedFrameSerial()
    {
        var completed = _fence?.CompletedValue ?? 0;
        long serial = 0;
        foreach (var frame in _frames)
        {
            if (frame is not null && frame.FenceValue != 0 && frame.FenceValue <= completed)
            {
                serial = Math.Max(serial, frame.Serial);
            }
        }

        return serial;
    }

    private void WaitForGpuIdle()
    {
        if (_fence is null || _context is null)
        {
            return;
        }

        var value = _nextFenceValue++;
        _context.DirectQueue.Signal(_fence, value).CheckError();
        _lastSubmittedFenceValue = value;
        WaitForFence(value);
    }

    private void WaitForFence(ulong value)
    {
        if (value != 0)
        {
            FenceWait.Wait(_context!.Device, _fence!, value, _fenceEvent, slices => OnSlowFrame(value, slices));
        }
    }

    /// <summary>A frame that never ends would stop the whole App. After ten seconds the device is given up and made again.</summary>
    private void OnSlowFrame(ulong value, int slices)
    {
        _logger.LogWarning(
            "The GPU has not finished frame work after {Seconds} s: waiting for {Value}, finished {Completed}, frame {Serial}, size {Width}x{Height}.",
            slices * 2,
            value,
            _fence!.CompletedValue,
            _frameSerial,
            _width,
            _height);
        if (slices >= 5)
        {
            using var device = _context!.Device.QueryInterfaceOrNull<ID3D12Device5>();
            device?.RemoveDevice();
        }
    }

    private void RetireDeferred(ulong completedValue)
    {
        for (var i = 0; i < _deferred.Count; i++)
        {
            var item = _deferred[i];
            if (item.FenceValue > completedValue)
            {
                continue;
            }

            item.Resource?.Dispose();
            if (item.SrvIndex >= ReservedSrvCount)
            {
                _srvHeap?.Free(item.SrvIndex);
            }

            _deferred.RemoveAt(i);
            i--;
        }
    }

    /// <summary>Lets go of the tiles of closed documents that the scene does not show any more.</summary>
    private void ReleaseClosedSources()
    {
        if (_closedSources.Count == 0)
        {
            return;
        }

        var gone = _closedSources.Except(_scene.Tiles.Select(t => t.Key.SourceId)).ToHashSet();
        _closedSources.ExceptWith(gone);
        _evicted.Clear();
        _tileCache.RemoveSources(gone, _evicted);
        foreach (var tile in _evicted)
        {
            DeferRelease(tile);
        }

        _evicted.Clear();

        if (_fence is not null)
        {
            try
            {
                RetireDeferred(_fence.CompletedValue); // what the GPU still reads goes with the next frame
            }
            catch (Exception ex) when (IsDeviceLoss(ex))
            {
                _logger.LogDebug(ex, "Device lost while releasing tiles.");
            }
        }
    }

    private void DeferRelease(CachedTile tile)
    {
        _deferred.Add(new DeferredRelease(_lastSubmittedFenceValue, tile.Texture, tile.SrvIndex));
        if (tile.GainMap is not null)
        {
            DeferRelease(tile.GainMap);
            tile.GainMap = null;
        }

        if (tile.PhotoMask is not null)
        {
            DeferRelease(tile.PhotoMask);
            tile.PhotoMask = null;
        }
    }

    private void DeferRelease(AuxiliaryTexture texture)
        => _deferred.Add(new DeferredRelease(_lastSubmittedFenceValue, texture.Texture, texture.SrvIndex));

    private void FlushDebugMessages()
    {
        if (_provider.IsDebugLayerActive)
        {
            _provider.FlushDebugMessages();
        }
    }

    // ---------------------------------------------------------------- composite pass (stage 1)

    /// <summary>Gets whether the present pass writes FP16 scRGB (the swap chain's format, or the requested mode when headless).</summary>
    private bool PresentsScRgb
        => _swapChain is not null ? _presentFormat == CanvasPipeline.ScRgbPresentFormat : _outputMode == CanvasOutputMode.ScRgbFp16;

    /// <summary>Gets the headroom gain maps are weighted for: the HDR state's headroom with an scRGB output, otherwise 1.</summary>
    private double EffectiveHeadroom => PresentsScRgb ? _hdrState.Headroom : 1.0;

    private void RecordCanvas(FrameContext frame)
    {
        var commandList = _commandList!;
        var scene = _scene;
        var transform = scene.ViewToScreen;
        var width = _width;
        var height = _height;
        var headroom = EffectiveHeadroom;
        _neutralColorConstants = AllocateColorConstants(frame, default);

        _draws.Clear();
        _uploadBarriers.Clear();
        var colorDraws = 0;
        BeginHighlightCollection();
        _overlayLayers.Clear();
        foreach (var layer in scene.Layers)
        {
            var opacity = layer.Opacity;
            if (!(opacity > 0f) || !float.IsFinite(opacity))
            {
                continue;
            }

            opacity = Math.Min(opacity, 1f);
            switch (layer)
            {
                case CanvasTileLayer tile when IsVisible(transform, tile.Destination, width, height):
                    var cached = GetOrUploadTile(tile, frame);
                    if (cached is not null)
                    {
                        var draw = PrepareTileDraw(tile, cached, frame, opacity, headroom);
                        colorDraws += draw.ColorConstants != 0 ? 1 : 0;
                        _draws.Add(draw);
                    }

                    break;
                case CanvasSolidColorLayer solid when IsVisible(transform, solid.Destination, width, height):
                    _draws.Add(new PreparedDraw(
                        solid.Destination,
                        NullSrvIndex,
                        (uint)CompositeMode.Solid,
                        opacity,
                        ColorMath.ToLinearPremultiplied(solid.Color),
                        NullSrvIndex,
                        NullSrvIndex,
                        0));
                    break;
                case CanvasHighlightLayer highlight:
                    // M2 dark-aware highlights: screen-composited over everything drawn so far (see the Highlights partial).
                    CollectHighlight(highlight, transform, width, height);
                    break;
                case CanvasOverlayLayer overlay:
                    // Rasterised markup under the toolbar: composited last, before the glass (see the Overlay partial).
                    _overlayLayers.Add(overlay);
                    break;
            }
        }

        _evicted.Clear();
        var evictions = _tileCache.EvictToBudget(_frameSerial, _evicted);
        foreach (var tile in _evicted)
        {
            DeferRelease(tile);
        }

        _evicted.Clear();
        if (evictions > 0)
        {
            _statistics = _statistics with { TileEvictions = _statistics.TileEvictions + evictions };
        }

        _uploadBarriers.Add(ResourceBarrier.BarrierTransition(_canvas!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget));
        commandList.ResourceBarrier(CollectionsMarshal.AsSpan(_uploadBarriers));
        _uploadBarriers.Clear();

        var rtv = _rtvHeap!.GetCpuHandle(CanvasRtvIndex);
        var backdrop = ColorMath.ToLinearPremultiplied(_backdrop);
        commandList.OMSetRenderTargets(rtv);
        commandList.ClearRenderTargetView(rtv, new Color4(backdrop.X, backdrop.Y, backdrop.Z, backdrop.W));
        if (_content is not null)
        {
            RecordContent(rtv);
            commandList.OMSetRenderTargets(rtv);
        }

        commandList.RSSetViewport(0f, 0f, width, height);
        commandList.RSSetScissorRect(width, height);
        commandList.SetGraphicsRootSignature(_pipeline!.RootSignature);
        commandList.SetPipelineState(_pipeline.CompositePipeline);
        commandList.SetDescriptorHeaps(_srvHeap!.Heap);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);

        for (var drawIndex = 0; drawIndex < _draws.Count; drawIndex++)
        {
            var draw = _draws[drawIndex];
            if (RecordHighlightBatches(drawIndex, frame, rtv))
            {
                BindCompositeState(rtv, width, height);
            }

            var constants = BuildDrawConstants(transform, draw, width, height);
            commandList.SetGraphicsRoot32BitConstants(CanvasPipeline.RootConstantsParameter, CanvasPipeline.RootConstantCount, &constants, 0);
            commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.SourceTableParameter, _srvHeap.GetGpuHandle(draw.SrvIndex));
            commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.GainMapTableParameter, _srvHeap.GetGpuHandle(draw.GainMapSrvIndex));
            commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.PhotoMaskTableParameter, _srvHeap.GetGpuHandle(draw.PhotoMaskSrvIndex));
            commandList.SetGraphicsRootConstantBufferView(
                CanvasPipeline.ColorConstantsParameter,
                draw.ColorConstants != 0 ? draw.ColorConstants : _neutralColorConstants);
            commandList.DrawInstanced(4, 1, 0, 0);
        }

        RecordHighlightBatches(_draws.Count, frame, rtv);
        RecordOverlayLayers(frame, rtv);
        commandList.ResourceBarrierTransition(_canvas!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        _statistics = _statistics with { LastFrameDrawCount = _draws.Count, LastFrameColorPipelineDraws = colorDraws };
        _draws.Clear();
    }

    /// <summary>Builds the draw of one tile, routing it through the colour pipeline when any stage is active.</summary>
    private PreparedDraw PrepareTileDraw(CanvasTileLayer layer, CachedTile cached, FrameContext frame, float opacity, double headroom)
    {
        var buffer = layer.Buffer;
        var parameters = ColorParamsBuilder.Create(
            buffer.Width,
            buffer.Height,
            layer.Adjustments,
            layer.GainMap,
            headroom,
            layer.DarkAppearance,
            layer.PhotoMask is not null);

        SyncAuxiliaryTextures(layer, cached, frame, parameters.Has(ColorStage.GainMap), parameters.Has(ColorStage.PhotoMask));
        if (parameters.Has(ColorStage.GainMap) && cached.GainMap is null)
        {
            parameters.Stages &= ~(uint)ColorStage.GainMap;
        }

        if (parameters.Has(ColorStage.PhotoMask) && cached.PhotoMask is null)
        {
            parameters.Stages &= ~(uint)ColorStage.PhotoMask;
        }

        if (parameters.IsIdentity)
        {
            return new PreparedDraw(layer.Destination, cached.SrvIndex, (uint)cached.Mode, opacity, default, NullSrvIndex, NullSrvIndex, 0);
        }

        return new PreparedDraw(
            layer.Destination,
            cached.SrvIndex,
            (uint)cached.Mode | DrawConstants.ColorPipelineBit,
            opacity,
            default,
            parameters.Has(ColorStage.GainMap) ? cached.GainMap!.SrvIndex : NullSrvIndex,
            parameters.Has(ColorStage.PhotoMask) ? cached.PhotoMask!.SrvIndex : NullSrvIndex,
            AllocateColorConstants(frame, parameters));
    }

    private static ulong AllocateColorConstants(FrameContext frame, ColorParams parameters)
    {
        var allocation = frame.Uploads.Allocate(CanvasPipeline.ColorConstantsAllocationBytes, CanvasPipeline.ColorConstantsAllocationBytes);
        *(ColorParams*)allocation.CpuAddress = parameters;
        return allocation.Resource.GPUVirtualAddress + allocation.Offset;
    }

    private static bool IsVisible(in Matrix2D transform, RectD destination, int width, int height)
    {
        if (destination.IsEmpty)
        {
            return false;
        }

        var bounds = transform.TransformBounds(destination);
        return bounds.Width > 0 && bounds.Height > 0
               && bounds.Right > 0 && bounds.Bottom > 0
               && bounds.Left < width && bounds.Top < height;
    }

    /// <summary>
    /// Builds the quad constants: the destination rectangle's corners are mapped to screen pixels in double precision and
    /// then to NDC, so the vertex shader only evaluates <c>origin + u·axisU + v·axisV</c>.
    /// </summary>
    private static DrawConstants BuildDrawConstants(in Matrix2D transform, in PreparedDraw draw, int width, int height)
    {
        var destination = draw.Destination;
        var p0 = transform.Transform(destination.TopLeft);
        var pu = transform.Transform(destination.TopRight);
        var pv = transform.Transform(destination.BottomLeft);
        var sx = 2.0 / width;
        var sy = -2.0 / height;
        return new DrawConstants
        {
            OriginAxisU = new Vector4(
                (float)((p0.X * sx) - 1.0),
                (float)((p0.Y * sy) + 1.0),
                (float)((pu.X - p0.X) * sx),
                (float)((pu.Y - p0.Y) * sy)),
            AxisVOpacityMode = new Vector4(
                (float)((pv.X - p0.X) * sx),
                (float)((pv.Y - p0.Y) * sy),
                draw.Opacity,
                DrawConstants.ModeBits(draw.ModeBits)),
            UvRect = new Vector4(0f, 0f, 1f, 1f),
            SolidColor = draw.Color,
        };
    }

    /// <summary>Records the attached GPU content (Milestone 4 seam) into the cleared canvas.</summary>
    private void RecordContent(CpuDescriptorHandle rtv)
    {
        var content = _content!;
        try
        {
            content.RecordCanvasContent(new CanvasContentContext(
                _context!.Device,
                _context.DirectQueue,
                _commandList!,
                _canvas!,
                rtv,
                CanvasPipeline.CanvasFormat,
                _width,
                _height,
                _compositionScaleX,
                _compositionScaleY,
                _hdrState,
                PresentsScRgb,
                _frameSerial,
                CompletedFrameSerial(),
                _context.Generation,
                _waitForGpuIdle));
        }
        catch (Exception ex) when (!IsDeviceLoss(ex))
        {
            if (!_contentFailureLogged)
            {
                _contentFailureLogged = true;
                _logger.LogWarning(ex, "The canvas content failed to record; the frame continues without it.");
            }
        }
    }

    // ---------------------------------------------------------------- post-composite pass (stage 2, glass seam)

    private void RecordPostComposite(FrameContext frame)
    {
        var pass = _postCompositePass;
        if (pass is null || _canvas is null)
        {
            return;
        }

        var bandHeight = Math.Clamp(_glassScene.ToolbarBandHeightDips * _compositionScaleY, 0.0, _height);
        pass.Record(new CanvasPassContext(
            _context!.Device,
            _commandList!,
            _canvas,
            _rtvHeap!.GetCpuHandle(CanvasRtvIndex),
            _srvHeap!.GetGpuHandle(CanvasSrvIndex),
            _srvHeap,
            frame.Uploads,
            _width,
            _height,
            _compositionScaleX,
            _compositionScaleY,
            new RectD(0, 0, _width, bandHeight),
            _glassScene,
            _hdrState,
            _frameSerial,
            _context.Generation,
            GlassSrvBase,
            GlassPass.DescriptorCount,
            CompletedFrameSerial(),
            _waitForGpuIdle,
            _glassScene.AccentColor ?? _glassAccentColor));
    }

    // ---------------------------------------------------------------- tile upload and cache

    private CachedTile? GetOrUploadTile(CanvasTileLayer layer, FrameContext frame)
    {
        var buffer = layer.Buffer;
        if (_tileCache.TryGet(layer.Key, _frameSerial, out var cached))
        {
            if (cached.Width == buffer.Width && cached.Height == buffer.Height && cached.SourceFormat == buffer.Format)
            {
                _statistics = _statistics with { TileCacheHits = _statistics.TileCacheHits + 1 };
                return cached;
            }

            _tileCache.Remove(layer.Key, out _);
            DeferRelease(cached);
        }

        if (buffer.Width <= 0 || buffer.Height <= 0 || buffer.Width > MaxTextureDimension || buffer.Height > MaxTextureDimension)
        {
            _logger.LogWarning("Tile {Key} has an unsupported size {Width}x{Height}; skipped.", layer.Key, buffer.Width, buffer.Height);
            return null;
        }

        var (gpuFormat, mode, gpuBytesPerPixel) = MapTileFormat(buffer.Format);
        var key = layer.Key;
        var texture = UploadTexture(buffer, gpuFormat, $"PreviewClone tile {key.SourceId:N}/{key.PageIndex}/{key.Level}/{key.Column},{key.Row}@{key.Revision}", frame, out var srvIndex);
        if (texture is null)
        {
            _logger.LogWarning("The tile descriptor heap is full ({Capacity}); tile {Key} skipped this frame.", _options.MaxTileDescriptors, layer.Key);
            return null;
        }

        var bytes = (long)buffer.Width * buffer.Height * gpuBytesPerPixel;
        var tile = new CachedTile(texture, srvIndex, buffer.Width, buffer.Height, buffer.Format, mode, bytes);
        _tileCache.Add(layer.Key, tile, bytes, _frameSerial);
        _statistics = _statistics with { TileUploads = _statistics.TileUploads + 1, UploadedBytes = _statistics.UploadedBytes + bytes };
        return tile;
    }

    /// <summary>
    /// Keeps the tile's cached gain-map and photo-mask textures in step with the layer: a texture stays cached while the layer
    /// carries the same buffer instance (also while its stage is momentarily inactive, e.g. gain-map weight 0 during a ramp),
    /// is re-uploaded when the instance changes and is released when the layer no longer carries one. The LRU entry's byte
    /// count follows, so auxiliary textures count against the tile budget.
    /// </summary>
    private void SyncAuxiliaryTextures(CanvasTileLayer layer, CachedTile tile, FrameContext frame, bool needGainMap, bool needPhotoMask)
    {
        var before = tile.TotalBytes;
        tile.GainMap = SyncAuxiliaryTexture(tile.GainMap, layer.GainMap?.Map, needGainMap, layer.Key, "gain map", frame);
        tile.PhotoMask = SyncAuxiliaryTexture(tile.PhotoMask, layer.PhotoMask, needPhotoMask, layer.Key, "photo mask", frame);
        if (tile.TotalBytes != before && _tileCache.Remove(layer.Key, out _))
        {
            _tileCache.Add(layer.Key, tile, tile.TotalBytes, _frameSerial);
        }
    }

    private AuxiliaryTexture? SyncAuxiliaryTexture(AuxiliaryTexture? current, ImageFrameBuffer? source, bool needed, TileKey key, string role, FrameContext frame)
    {
        if (current is not null && source is not null && current.Matches(source))
        {
            return current;
        }

        if (current is not null)
        {
            DeferRelease(current);
        }

        if (source is null || !needed)
        {
            return null;
        }

        if (source.Width <= 0 || source.Height <= 0 || source.Width > MaxTextureDimension || source.Height > MaxTextureDimension)
        {
            _logger.LogWarning("The {Role} of tile {Key} has an unsupported size {Width}x{Height}; the stage is skipped.", role, key, source.Width, source.Height);
            return null;
        }

        var (gpuFormat, gpuBytesPerPixel) = MapAuxiliaryFormat(source.Format);
        var texture = UploadTexture(source, gpuFormat, $"PreviewClone tile {role} {key.SourceId:N}/{key.PageIndex}/{key.Level}/{key.Column},{key.Row}@{key.Revision}", frame, out var srvIndex);
        if (texture is null)
        {
            _logger.LogWarning("The tile descriptor heap is full ({Capacity}); the {Role} of tile {Key} is skipped this frame.", _options.MaxTileDescriptors, role, key);
            return null;
        }

        var bytes = (long)source.Width * source.Height * gpuBytesPerPixel;
        _statistics = _statistics with { AuxiliaryUploads = _statistics.AuxiliaryUploads + 1, UploadedBytes = _statistics.UploadedBytes + bytes };
        return new AuxiliaryTexture(texture, srvIndex, new WeakReference<ImageFrameBuffer>(source), source.Width, source.Height, source.Format, bytes);
    }

    /// <summary>Creates a texture, records the copy of <paramref name="buffer"/> into it and creates its SRV.</summary>
    /// <returns>The texture, or <see langword="null"/> when no descriptor is available.</returns>
    private ID3D12Resource? UploadTexture(ImageFrameBuffer buffer, Format gpuFormat, string name, FrameContext frame, out int srvIndex)
    {
        srvIndex = -1;
        if (!TryAllocateTileDescriptor(out var index))
        {
            return null;
        }

        var device = _context!.Device;
        var description = ResourceDescription.Texture2D(gpuFormat, (uint)buffer.Width, (uint)buffer.Height, arraySize: 1, mipLevels: 1);
        ID3D12Resource texture;
        try
        {
            texture = device.CreateCommittedResource(HeapType.Default, description, ResourceStates.CopyDest);
        }
        catch
        {
            _srvHeap!.Free(index);
            throw;
        }

        texture.Name = name;
        PlacedSubresourceFootPrint footprint;
        uint rowCount;
        ulong rowSize;
        device.GetCopyableFootprints(description, 0, 1, 0, &footprint, &rowCount, &rowSize, out var totalBytes);
        var allocation = frame.Uploads.Allocate(totalBytes, UploadArena.PlacementAlignment);
        footprint.Offset = allocation.Offset;
        WriteTilePixels(buffer, allocation.CpuAddress, footprint.Footprint.RowPitch, gpuFormat);

        _commandList!.CopyTextureRegion(new TextureCopyLocation(texture, 0), 0, 0, 0, new TextureCopyLocation(allocation.Resource, footprint), null);
        _uploadBarriers.Add(ResourceBarrier.BarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource));
        device.CreateShaderResourceView(texture, CreateSrvDescription(gpuFormat), _srvHeap!.GetCpuHandle(index));
        srvIndex = index;
        return texture;
    }

    private bool TryAllocateTileDescriptor(out int index)
    {
        if (_srvHeap!.TryAllocate(out index))
        {
            return true;
        }

        // Evict the least-recently-used tile not drawn this frame, then wait for the frames that may still read it.
        while (_tileCache.TryEvictOldest(_frameSerial, out _, out var victim))
        {
            DeferRelease(victim);
            _statistics = _statistics with { TileEvictions = _statistics.TileEvictions + 1 };
            WaitForFence(_lastSubmittedFenceValue);
            RetireDeferred(_fence!.CompletedValue);
            if (_srvHeap.TryAllocate(out index))
            {
                return true;
            }
        }

        index = -1;
        return false;
    }

    private static (Format Format, CompositeMode Mode, int GpuBytesPerPixel) MapTileFormat(PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Bgra8Premultiplied => (Format.B8G8R8A8_UNorm, CompositeMode.BgraPremultipliedSrgb, 4),
            PixelFormatKind.Bgra8Straight => (Format.B8G8R8A8_UNorm, CompositeMode.BgraStraightSrgb, 4),
            PixelFormatKind.Rgba16Float => (Format.R16G16B16A16_Float, CompositeMode.LinearPremultiplied, 8),
            PixelFormatKind.Rgba32Float => (Format.R16G16B16A16_Float, CompositeMode.LinearPremultiplied, 8),
            PixelFormatKind.Gray8 => (Format.R8_UNorm, CompositeMode.GraySrgb, 1),
            PixelFormatKind.Rgba16Straight => (Format.R16G16B16A16_UNorm, CompositeMode.BgraStraightSrgb, 8),
            PixelFormatKind.Gray16 => (Format.R16_UNorm, CompositeMode.GraySrgb, 2),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported tile pixel format."),
        };

    /// <summary>Gain maps keep their raw (non-decoded) values; FP32 maps stay FP32 so the gain is exact.</summary>
    private static (Format Format, int GpuBytesPerPixel) MapAuxiliaryFormat(PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Gray8 => (Format.R8_UNorm, 1),
            PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight => (Format.B8G8R8A8_UNorm, 4),
            PixelFormatKind.Rgba16Float => (Format.R16G16B16A16_Float, 8),
            PixelFormatKind.Rgba32Float => (Format.R32G32B32A32_Float, 16),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported gain-map / photo-mask pixel format."),
        };

    /// <summary>Copies tile rows into the upload footprint (row pitch is a multiple of 256), converting FP32 to FP16 when needed.</summary>
    private static void WriteTilePixels(ImageFrameBuffer buffer, byte* destination, uint rowPitch, Format gpuFormat)
    {
        var width = buffer.Width;
        for (var y = 0; y < buffer.Height; y++)
        {
            var source = buffer.GetRowReadOnly(y);
            var row = destination + ((long)y * rowPitch);
            if (buffer.Format == PixelFormatKind.Rgba32Float && gpuFormat == Format.R16G16B16A16_Float)
            {
                var floats = MemoryMarshal.Cast<byte, float>(source);
                var halves = new Span<Half>(row, width * 4);
                for (var i = 0; i < halves.Length; i++)
                {
                    halves[i] = (Half)floats[i];
                }
            }
            else
            {
                source[..buffer.RowBytes].CopyTo(new Span<byte>(row, buffer.RowBytes));
            }
        }
    }

    // ---------------------------------------------------------------- present pass (stage 3)

    /// <summary>
    /// Tone-maps the canvas into <paramref name="target"/> (a swap chain back buffer or the readback probe): soft-knee to the
    /// current headroom and scaled to the SDR white level for FP16 scRGB, clamped and sRGB-encoded for BGRA8.
    /// </summary>
    private void RecordPresent(ID3D12Resource target, CpuDescriptorHandle rtv, Format format, ResourceStates restingState)
    {
        var commandList = _commandList!;
        var scRgb = format == CanvasPipeline.ScRgbPresentFormat;
        commandList.ResourceBarrierTransition(target, restingState, ResourceStates.RenderTarget);
        commandList.OMSetRenderTargets(rtv);
        commandList.RSSetViewport(0f, 0f, _width, _height);
        commandList.RSSetScissorRect(_width, _height);
        commandList.SetGraphicsRootSignature(_pipeline!.RootSignature);
        commandList.SetPipelineState(scRgb ? _pipeline.PresentScRgbPipeline : _pipeline.PresentSdr8Pipeline);
        commandList.SetDescriptorHeaps(_srvHeap!.Heap);
        var (scale, headroom, knee) = PresentToneMap.Parameters(scRgb, _hdrState);
        var mode = scRgb ? PresentMode.ScRgb : PresentMode.EncodeSrgb;
        var constants = new DrawConstants
        {
            AxisVOpacityMode = new Vector4(0f, 0f, 1f, DrawConstants.ModeBits((uint)mode)),
            UvRect = new Vector4(scale, headroom, knee, 0f),
        };
        commandList.SetGraphicsRoot32BitConstants(CanvasPipeline.RootConstantsParameter, CanvasPipeline.RootConstantCount, &constants, 0);
        commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.SourceTableParameter, _srvHeap.GetGpuHandle(CanvasSrvIndex));
        commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.GainMapTableParameter, _srvHeap.GetGpuHandle(NullSrvIndex));
        commandList.SetGraphicsRootDescriptorTable(CanvasPipeline.PhotoMaskTableParameter, _srvHeap.GetGpuHandle(NullSrvIndex));
        commandList.SetGraphicsRootConstantBufferView(CanvasPipeline.ColorConstantsParameter, _neutralColorConstants);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commandList.DrawInstanced(3, 1, 0, 0);
        commandList.ResourceBarrierTransition(target, ResourceStates.RenderTarget, restingState);
    }

    private ID3D12Resource EnsurePresentProbe(Format format)
    {
        if (_presentProbe is not null && _presentProbe.Description.Format == format)
        {
            return _presentProbe;
        }

        if (_presentProbe is not null)
        {
            WaitForGpuIdle();
            _presentProbe.Dispose();
            _presentProbe = null;
        }

        var device = _context!.Device;
        _presentProbe = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(format, (uint)_width, (uint)_height, arraySize: 1, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.CopySource);
        _presentProbe.Name = $"PreviewClone present probe {_width}x{_height} ({format})";
        device.CreateRenderTargetView(_presentProbe, null, _rtvHeap!.GetCpuHandle(ProbeRtvIndex));
        return _presentProbe;
    }

    // ---------------------------------------------------------------- readback

    private ImageFrameBuffer CopyTextureToCpu(ID3D12Resource texture, ResourceStates restingState, PixelFormatKind kind)
    {
        var device = _context!.Device;
        var description = texture.Description;
        PlacedSubresourceFootPrint footprint;
        uint rowCount;
        ulong rowSize;
        device.GetCopyableFootprints(description, 0, 1, 0, &footprint, &rowCount, &rowSize, out var totalBytes);

        using var readback = device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(totalBytes), ResourceStates.CopyDest);
        readback.Name = "PreviewClone canvas readback";

        var frame = BeginFrame();
        var commandList = _commandList!;
        if (restingState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(texture, restingState, ResourceStates.CopySource);
        }

        commandList.CopyTextureRegion(new TextureCopyLocation(readback, footprint), 0, 0, 0, new TextureCopyLocation(texture, 0), null);
        if (restingState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(texture, ResourceStates.CopySource, restingState);
        }

        Submit();
        Signal(frame);
        WaitForFence(frame.FenceValue);

        var width = (int)description.Width;
        var height = (int)description.Height;
        var result = ImageFrameBuffer.Create(width, height, kind);
        var mapped = readback.Map<byte>(0);
        try
        {
            var rowBytes = result.RowBytes;
            for (var y = 0; y < height; y++)
            {
                new ReadOnlySpan<byte>(mapped + ((long)y * footprint.Footprint.RowPitch), rowBytes).CopyTo(result.GetRow(y));
            }
        }
        finally
        {
            readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }

        return result;
    }

    // ---------------------------------------------------------------- nested types

    private sealed class FrameContext(ID3D12CommandAllocator allocator, UploadArena uploads) : IDisposable
    {
        public ID3D12CommandAllocator Allocator { get; } = allocator;

        public UploadArena Uploads { get; } = uploads;

        public ulong FenceValue { get; set; }

        /// <summary>Gets or sets the frame serial of the work last signalled with <see cref="FenceValue"/>.</summary>
        public long Serial { get; set; }

        public void Dispose()
        {
            Uploads.Dispose();
            Allocator.Dispose();
        }
    }

    /// <summary>A cached tile texture plus the gain-map and photo-mask textures uploaded alongside it.</summary>
    private sealed class CachedTile(
        ID3D12Resource texture,
        int srvIndex,
        int width,
        int height,
        PixelFormatKind sourceFormat,
        CompositeMode mode,
        long bytes)
    {
        public ID3D12Resource Texture { get; } = texture;

        public int SrvIndex { get; } = srvIndex;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public PixelFormatKind SourceFormat { get; } = sourceFormat;

        public CompositeMode Mode { get; } = mode;

        public long Bytes { get; } = bytes;

        public AuxiliaryTexture? GainMap { get; set; }

        public AuxiliaryTexture? PhotoMask { get; set; }

        public long TotalBytes => Bytes + (GainMap?.Bytes ?? 0) + (PhotoMask?.Bytes ?? 0);
    }

    /// <summary>A gain-map or photo-mask texture, identified by the CPU buffer instance it was uploaded from.</summary>
    private sealed class AuxiliaryTexture(
        ID3D12Resource texture,
        int srvIndex,
        WeakReference<ImageFrameBuffer> source,
        int width,
        int height,
        PixelFormatKind format,
        long bytes)
    {
        public ID3D12Resource Texture { get; } = texture;

        public int SrvIndex { get; } = srvIndex;

        public long Bytes { get; } = bytes;

        public bool Matches(ImageFrameBuffer buffer)
            => source.TryGetTarget(out var target) && ReferenceEquals(target, buffer)
               && buffer.Width == width && buffer.Height == height && buffer.Format == format;
    }

    private readonly record struct DeferredRelease(ulong FenceValue, ID3D12Resource? Resource, int SrvIndex);

    private readonly record struct PreparedDraw(
        RectD Destination,
        int SrvIndex,
        uint ModeBits,
        float Opacity,
        Vector4 Color,
        int GainMapSrvIndex,
        int PhotoMaskSrvIndex,
        ulong ColorConstants);
}
