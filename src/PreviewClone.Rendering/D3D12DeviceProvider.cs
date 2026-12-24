using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Rendering.Internal;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;
using IDXGIInfoQueue = Vortice.DXGI.Debug.IDXGIInfoQueue;

namespace PreviewClone.Rendering;

/// <summary>
/// The one shared Direct3D 12 device and direct command queue of the process: the highest-performance hardware adapter
/// that supports feature level 11_0 and Shader Model 6.0, otherwise WARP (or WARP only when
/// <see cref="D3D12DeviceOptions.ForceWarp"/> is set).
/// </summary>
/// <remarks>
/// <para><b>Device loss.</b> Callers that see a device-loss HRESULT (or call <see cref="CheckDeviceStatus"/>) trigger recovery:
/// the provider reads <c>GetDeviceRemovedReason</c>, asks every renderer built on it to release its GPU objects, releases
/// its own, creates a new device and queue (a new <see cref="Generation"/>) and finally raises <see cref="DeviceLost"/>.
/// Direct3D 12 devices are per-adapter singletons, so recreation only yields a healthy device once every reference to the
/// removed one is gone; if that is not yet the case, recreation is retried on the next access.</para>
/// <para>The provider is thread-safe.</para>
/// </remarks>
public sealed class D3D12DeviceProvider : IGpuDeviceProvider
{
    private const int MaxDebugHistory = 256;

    private static readonly Lock s_creationLock = new();
#if DEBUG
    private static bool s_debugLayerAttempted;
#endif
    private static volatile bool s_debugLayerActive = false; // only Debug builds can turn the layer on

    private readonly Lock _lock = new();
    private readonly D3D12DeviceOptions _options;
    private readonly ILogger _logger;
    private readonly Queue<GpuDebugMessage> _debugHistory = new();
    private volatile D3D12DeviceContext? _context;
    private long _lastGeneration;
    private bool _disposed;

    /// <summary>Initializes the provider and creates the device.</summary>
    /// <param name="options">The options, or <see langword="null"/> for <see cref="D3D12DeviceOptions.Default"/>.</param>
    /// <param name="logger">The logger.</param>
    /// <exception cref="InvalidOperationException">No adapter (not even WARP) could create a suitable device.</exception>
    public D3D12DeviceProvider(D3D12DeviceOptions? options = null, ILogger<D3D12DeviceProvider>? logger = null)
    {
        _options = options ?? D3D12DeviceOptions.Default;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _context = CreateContext(++_lastGeneration);
    }

    /// <inheritdoc />
    public event EventHandler? DeviceLost;

    /// <summary>
    /// Raised (inside the recovery, before the new device is created) when the device was removed. Handlers must release
    /// every GPU object created from the old device synchronously so that a new device can be created (public since
    /// Milestone 4 so that <c>PreviewClone.Rendering3D</c> can release its resources).
    /// </summary>
    public event EventHandler? DeviceRemoving;

    /// <inheritdoc />
    public GpuAdapterInfo Adapter => Context.Adapter;

    /// <inheritdoc />
    public bool IsWarp => Context.IsWarp;

    /// <summary>Gets the current device generation (1 for the first device, incremented after each recovery).</summary>
    public long Generation => Context.Generation;

    /// <summary>Gets a value indicating whether the D3D12 debug layer is active in this process.</summary>
    public bool IsDebugLayerActive => s_debugLayerActive;

    /// <summary>Gets the formatted <c>GetDeviceRemovedReason</c> of the last device loss, or <see langword="null"/>.</summary>
    public string? LastDeviceRemovedReason { get; private set; }

    /// <summary>
    /// Gets the shared device objects of the current generation (Milestone 4 seam for <c>PreviewClone.Rendering3D</c>),
    /// recreating them first when a previous recovery could not complete. The COM objects are borrowed: never dispose them;
    /// they stay valid until <see cref="DeviceRemoving"/> is raised for their <see cref="D3D12SharedDevice.Generation"/> or
    /// the provider is disposed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">The device was lost and still cannot be recreated.</exception>
    public D3D12SharedDevice SharedDevice
    {
        get
        {
            var context = Context;
            return new D3D12SharedDevice(context.Device, context.DirectQueue, context.Factory, context.AdapterObject, context.Adapter, context.IsWarp, context.Generation);
        }
    }

    /// <summary>
    /// Reports that a caller saw a device-loss HRESULT while using the device of <paramref name="observedGeneration"/>: the
    /// provider recovers (see the type remarks) unless that generation was already replaced or the device is healthy.
    /// </summary>
    /// <param name="observedGeneration">The generation the caller was using.</param>
    public void ReportDeviceRemoved(long observedGeneration) => HandleDeviceRemoved(observedGeneration);

    /// <summary>Gets the live device objects, recreating them first when a previous recovery could not complete.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">The device was lost and still cannot be recreated.</exception>
    internal D3D12DeviceContext Context
    {
        get
        {
            var context = _context;
            if (context is not null)
            {
                return context;
            }

            bool recreated;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                context = _context;
                recreated = context is null;
                if (recreated)
                {
                    context = CreateContext(++_lastGeneration);
                    _context = context;
                }
            }

            if (recreated)
            {
                RaiseDeviceLost();
            }

            return context!;
        }
    }

    /// <summary>
    /// Checks <c>GetDeviceRemovedReason</c>; when the device was removed, recovers (see the type remarks) and returns
    /// <see langword="false"/>.
    /// </summary>
    /// <returns><see langword="true"/> when the device is healthy.</returns>
    public bool CheckDeviceStatus()
    {
        var context = Context;
        if (context.Device.DeviceRemovedReason.Success)
        {
            return true;
        }

        HandleDeviceRemoved(context.Generation);
        return false;
    }

    /// <summary>
    /// Recovers from the removal of the device of generation <paramref name="observedGeneration"/>. Does nothing when that
    /// generation was already replaced or the device is not actually removed.
    /// </summary>
    /// <param name="observedGeneration">The generation the caller was using when it saw the failure.</param>
    internal void HandleDeviceRemoved(long observedGeneration)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var context = _context;
            if (context is null || context.Generation != observedGeneration)
            {
                return;
            }

            var reason = context.Device.DeviceRemovedReason;
            if (reason.Success)
            {
                return;
            }

            if (GpuCrashReport.Read(context.Device) is { } report)
            {
                _logger.LogWarning("GPU report:{NewLine}{Report}", Environment.NewLine, report);
            }

            LastDeviceRemovedReason = DxgiErrors.Describe(reason);
            _logger.LogError("Direct3D 12 device removed ({Reason}) on {Adapter}; recreating.", LastDeviceRemovedReason, context.Adapter.Description);
            DrainDebugMessages(context);

            var handlers = DeviceRemoving;
            if (handlers is not null)
            {
                foreach (var handler in handlers.GetInvocationList().Cast<EventHandler>())
                {
                    try
                    {
                        handler(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "A device-removal handler failed while releasing GPU resources.");
                    }
                }
            }

            _context = null;
            context.Release();
            try
            {
                _context = CreateContext(++_lastGeneration);
            }
            catch (Exception ex)
            {
                // Leave _context null: the next access retries (references to the removed device may still be alive).
                _logger.LogError(ex, "Recreating the Direct3D 12 device failed; it will be retried on next use.");
                return;
            }
        }

        RaiseDeviceLost();
    }

    /// <summary>Removes the device on purpose (<c>ID3D12Device5::RemoveDevice</c>) to exercise recovery in tests.</summary>
    /// <returns><see langword="true"/> when the device was removed.</returns>
    internal bool RemoveDeviceForTesting()
    {
        using var device5 = Context.Device.QueryInterfaceOrNull<ID3D12Device5>();
        if (device5 is null)
        {
            return false;
        }

        device5.RemoveDevice();
        return true;
    }

    /// <summary>Moves debug-layer messages from the info queue into the log and the history (no-op without the debug layer).</summary>
    internal void FlushDebugMessages()
    {
        var context = _context;
        if (context?.InfoQueue is not null)
        {
            DrainDebugMessages(context);
        }
    }

    /// <summary>Returns the warnings and errors reported by the debug layer so far (most recent last, bounded).</summary>
    /// <returns>A snapshot of the history.</returns>
    internal IReadOnlyList<GpuDebugMessage> GetDebugMessageHistory()
    {
        FlushDebugMessages();
        lock (_debugHistory)
        {
            return [.. _debugHistory];
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        D3D12DeviceContext? context;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            context = _context;
            _context = null;
        }

        if (context is not null)
        {
            DrainDebugMessages(context);
            context.Release();
        }
    }

    private void RaiseDeviceLost()
    {
        try
        {
            DeviceLost?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A DeviceLost handler failed.");
        }
    }

    private D3D12DeviceContext CreateContext(long generation)
    {
        lock (s_creationLock)
        {
            var debug = TryEnableDebugLayerOnce();
            var factory = CreateFactory(debug);
            try
            {
                if (!_options.ForceWarp && TryCreateOnHardware(factory, generation, debug, out var hardware))
                {
                    return hardware;
                }

                return CreateOnWarp(factory, generation, debug);
            }
            catch
            {
                factory.Dispose();
                throw;
            }
        }
    }

    private bool TryEnableDebugLayerOnce()
    {
#if DEBUG
        if (!_options.EnableDebugLayer)
        {
            return s_debugLayerActive;
        }

        if (!s_debugLayerAttempted)
        {
            // Enabling the debug layer after a device exists removes that device, so this happens at most once per process,
            // before the first device is created (callers hold s_creationLock).
            s_debugLayerAttempted = true;
            if (D3D12.D3D12GetDebugInterface(out ID3D12Debug? debugInterface).Success && debugInterface is not null)
            {
                using (debugInterface)
                {
                    debugInterface.EnableDebugLayer();
                }

                s_debugLayerActive = true;
                _logger.LogInformation("Direct3D 12 debug layer enabled.");
            }
            else
            {
                _logger.LogDebug("Direct3D 12 debug layer not available (Graphics Tools optional feature not installed).");
            }
        }

        return s_debugLayerActive;
#else
        return s_debugLayerActive;
#endif
    }

    private IDXGIFactory4 CreateFactory(bool debug)
    {
        var debugFactory = false;
        if (debug && DXGI.DXGIGetDebugInterface1(out IDXGIInfoQueue? dxgiInfoQueue).Success && dxgiInfoQueue is not null)
        {
            dxgiInfoQueue.Dispose();
            debugFactory = true;
        }

        var result = DXGI.CreateDXGIFactory2(debugFactory, out IDXGIFactory4? factory);
        if (result.Failure || factory is null)
        {
            throw new InvalidOperationException($"CreateDXGIFactory2 failed: {DxgiErrors.Describe(result)}.");
        }

        return factory;
    }

    private bool TryCreateOnHardware(IDXGIFactory4 factory, long generation, bool debug, out D3D12DeviceContext context)
    {
        foreach (var adapter in EnumerateHardwareAdapters(factory))
        {
            var description = adapter.Description1;
            if ((description.Flags & AdapterFlags.Software) != 0)
            {
                adapter.Dispose();
                continue;
            }

            if (TryCreateContext(factory, adapter, isWarp: false, generation, debug, out context))
            {
                return true;
            }

            adapter.Dispose();
        }

        context = null!;
        return false;
    }

    private D3D12DeviceContext CreateOnWarp(IDXGIFactory4 factory, long generation, bool debug)
    {
        var result = factory.EnumWarpAdapter(out IDXGIAdapter1? warp);
        if (result.Failure || warp is null)
        {
            throw new InvalidOperationException($"The WARP adapter is not available: {DxgiErrors.Describe(result)}.");
        }

        if (TryCreateContext(factory, warp, isWarp: true, generation, debug, out var context))
        {
            return context;
        }

        warp.Dispose();
        throw new InvalidOperationException(
            "No Direct3D 12 device could be created, not even on WARP. If a previous device was removed, some of its objects are still alive.");
    }

    private static IEnumerable<IDXGIAdapter1> EnumerateHardwareAdapters(IDXGIFactory4 factory)
    {
        using var factory6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
        for (uint index = 0; ; index++)
        {
            IDXGIAdapter1? adapter;
            var result = factory6 is not null
                ? factory6.EnumAdapterByGpuPreference(index, GpuPreference.HighPerformance, out adapter)
                : factory.EnumAdapters1(index, out adapter);
            if (result.Failure || adapter is null)
            {
                yield break;
            }

            yield return adapter;
        }
    }

    private bool TryCreateContext(IDXGIFactory4 factory, IDXGIAdapter1 adapter, bool isWarp, long generation, bool debug, out D3D12DeviceContext context)
    {
        context = null!;
        var description = adapter.Description1;
        GpuCrashReport.EnableIfAsked();
        var result = D3D12.D3D12CreateDevice(adapter, FeatureLevel.Level_11_0, out ID3D12Device? device);
        if (result.Failure || device is null)
        {
            _logger.LogInformation("Adapter '{Adapter}' cannot create a feature level 11_0 Direct3D 12 device: {Result}.", description.Description, DxgiErrors.Describe(result));
            return false;
        }

        if (device.DeviceRemovedReason.Failure)
        {
            // A removed device is still referenced somewhere; D3D12CreateDevice returned that singleton.
            _logger.LogWarning("Adapter '{Adapter}' returned a removed device; it cannot be recreated yet.", description.Description);
            device.Dispose();
            return false;
        }

        var shaderModel = device.CheckHighestShaderModel(ShaderModel.Model6_0);
        if (shaderModel < ShaderModel.Model6_0)
        {
            _logger.LogInformation("Adapter '{Adapter}' does not support Shader Model 6.0 (highest {ShaderModel}).", description.Description, shaderModel);
            device.Dispose();
            return false;
        }

        ID3D12CommandQueue? queue = null;
        ID3D12InfoQueue? infoQueue = null;
        try
        {
            var featureLevel = device.CheckMaxSupportedFeatureLevel();
            queue = device.CreateCommandQueue(CommandListType.Direct);
            queue.Name = "PreviewClone shared direct queue";
            device.Name = "PreviewClone shared device";
            if (debug)
            {
                infoQueue = device.QueryInterfaceOrNull<ID3D12InfoQueue>();
                if (infoQueue is not null)
                {
                    infoQueue.MessageCountLimit = 4096;
                    var filter = new InfoQueueFilter
                    {
                        AllowList = new InfoQueueFilterDescription(),
                        // The canvas clears to the user-configurable backdrop colour, so a fixed optimized clear value
                        // can never match; the mismatch is a performance hint, not a correctness issue, and was
                        // logged every frame. Readback-heap buffers must be created in COPY_DEST on runtimes without
                        // the buffer-state relaxation, while newer runtimes ignore any buffer initial state and say so
                        // (CreateResourceStateIgnored) on every readback.
                        DenyList = new InfoQueueFilterDescription
                        {
                            Severities = [MessageSeverity.Info, MessageSeverity.Message],
                            Ids = [MessageId.ClearRenderTargetViewMismatchingClearValue, MessageId.CreateResourceStateIgnored],
                        },
                    };
                    infoQueue.PushStorageFilter(filter);
                }
            }

            var adapterInfo = new GpuAdapterInfo(
                description.Description,
                (long)(ulong)description.DedicatedVideoMemory,
                isWarp || (description.Flags & AdapterFlags.Software) != 0,
                FormatFeatureLevel(featureLevel))
            {
                Luid = ((long)description.Luid.HighPart << 32) | (uint)description.Luid.LowPart,
            };
            _logger.LogInformation(
                "Direct3D 12 device created on '{Adapter}' (feature level {FeatureLevel}, WARP={IsWarp}, generation {Generation}).",
                adapterInfo.Description,
                adapterInfo.FeatureLevel,
                isWarp,
                generation);

            context = new D3D12DeviceContext
            {
                Factory = factory,
                AdapterObject = adapter,
                Device = device,
                DirectQueue = queue,
                Adapter = adapterInfo,
                IsWarp = isWarp,
                Generation = generation,
                InfoQueue = infoQueue,
            };
            return true;
        }
        catch (SharpGenException ex)
        {
            _logger.LogWarning(ex, "Adapter '{Adapter}' failed during device setup.", description.Description);
            infoQueue?.Dispose();
            queue?.Dispose();
            device.Dispose();
            return false;
        }
    }

    private static string FormatFeatureLevel(FeatureLevel level)
    {
        var value = (int)level;
        return $"{(value >> 12) & 0xF}_{(value >> 8) & 0xF}";
    }

    private void DrainDebugMessages(D3D12DeviceContext context)
    {
        var infoQueue = context.InfoQueue;
        if (infoQueue is null)
        {
            return;
        }

        lock (infoQueue)
        {
            var count = infoQueue.NumStoredMessages;
            if (count == 0)
            {
                return;
            }

            for (ulong i = 0; i < count; i++)
            {
                var message = infoQueue.GetMessage(i);
                var captured = new GpuDebugMessage(message.Severity, message.Id, message.Description ?? string.Empty);
                if (captured.IsError)
                {
                    _logger.LogError("D3D12 debug layer [{Id}]: {Description}", captured.Id, captured.Description);
                }
                else
                {
                    _logger.LogWarning("D3D12 debug layer [{Id}]: {Description}", captured.Id, captured.Description);
                }

                lock (_debugHistory)
                {
                    _debugHistory.Enqueue(captured);
                    while (_debugHistory.Count > MaxDebugHistory)
                    {
                        _debugHistory.Dequeue();
                    }
                }
            }

            infoQueue.ClearStoredMessages();
        }
    }
}
