using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Vision.Onnx;

/// <summary>The execution provider an ONNX session runs on.</summary>
public enum OnnxExecutionProvider
{
    /// <summary>The CPU execution provider.</summary>
    Cpu,

    /// <summary>The DirectML execution provider (GPU).</summary>
    DirectML,
}

/// <summary>
/// The shared ONNX Runtime host (M3-DESIGN §2): one process-wide <see cref="OrtEnv"/>, one lazily created session per model,
/// the DirectML execution provider on the adapter matching the app's D3D12 adapter (by LUID from
/// <see cref="VisionOptions.AdapterLuid"/> or <see cref="GpuAdapterInfo.Luid"/>, else by the description of <see cref="IGpuDeviceProvider.Adapter"/>, else the default
/// hardware adapter) and the CPU execution provider as fallback when DirectML is disabled, missing or fails to initialise.
/// </summary>
public sealed class OnnxRunner : IDisposable
{
    private const string DirectMLProviderName = "DmlExecutionProvider";

    private static readonly Lazy<(bool Available, string? Error, string[] Providers)> Runtime = new(ProbeRuntime, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly VisionOptions _options;
    private readonly Func<IGpuDeviceProvider?> _gpu;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OnnxModelSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<int?> _deviceId;
    private bool _directMLFailed;
    private bool _disposed;

    /// <summary>Creates a runner.</summary>
    /// <param name="options">The Vision options (DirectML switch, adapter LUID).</param>
    /// <param name="gpu">The app's shared GPU device provider, used to match the adapter by description (optional).</param>
    /// <param name="logger">The logger.</param>
    public OnnxRunner(VisionOptions options, IGpuDeviceProvider? gpu = null, ILogger<OnnxRunner>? logger = null)
        : this(options, () => gpu, logger)
    {
    }

    /// <summary>Creates a runner that resolves the app's GPU device provider lazily (only when the first DirectML session is
    /// created), so constructing the Vision Service never creates the D3D12 device.</summary>
    /// <param name="options">The Vision options.</param>
    /// <param name="gpuFactory">Returns the app's shared GPU device provider, or <see langword="null"/>.</param>
    /// <param name="logger">The logger.</param>
    public OnnxRunner(VisionOptions options, Func<IGpuDeviceProvider?> gpuFactory, ILogger<OnnxRunner>? logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _gpu = gpuFactory ?? throw new ArgumentNullException(nameof(gpuFactory));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _deviceId = new Lazy<int?>(ResolveDeviceId, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets whether the native ONNX Runtime could be loaded in this process.</summary>
    public static bool IsRuntimeAvailable => Runtime.Value.Available;

    /// <summary>Gets why the runtime is unavailable, or <see langword="null"/>.</summary>
    public static string? RuntimeError => Runtime.Value.Error;

    /// <summary>Gets the execution providers compiled into the loaded runtime.</summary>
    public static IReadOnlyList<string> AvailableProviders => Runtime.Value.Providers;

    /// <summary>Gets whether sessions will try the DirectML execution provider first.</summary>
    public bool PrefersDirectML
        => _options.EnableDirectML && !_directMLFailed && IsRuntimeAvailable
           && Runtime.Value.Providers.Contains(DirectMLProviderName, StringComparer.Ordinal) && _deviceId.Value is not null;

    /// <summary>Gets the DirectML device (DXGI adapter) index, or <see langword="null"/> when there is no hardware adapter.</summary>
    public int? DirectMLDeviceId => _deviceId.Value;

    /// <summary>Returns (creating lazily) the session for a model file.</summary>
    /// <param name="modelPath">The model file.</param>
    /// <returns>The session.</returns>
    /// <exception cref="InvalidOperationException">The ONNX Runtime is unavailable.</exception>
    /// <exception cref="OnnxRuntimeException">The model could not be loaded on any provider.</exception>
    public OnnxModelSession GetSession(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        var full = Path.GetFullPath(modelPath);
        return GetOrCreate(full, options => new InferenceSession(full, options));
    }

    /// <summary>Returns (creating lazily) a session for an in-memory model.</summary>
    /// <param name="key">The cache key.</param>
    /// <param name="model">The serialized ONNX model.</param>
    /// <returns>The session.</returns>
    public OnnxModelSession GetSession(string key, byte[] model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(model);
        return GetOrCreate("mem:" + key, options => new InferenceSession(model, options));
    }

    /// <summary>Releases the cached session of a model (e.g. after the model was deleted).</summary>
    /// <param name="modelPath">The model file.</param>
    public void Unload(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        OnnxModelSession? session;
        lock (_gate)
        {
            var key = Path.GetFullPath(modelPath);
            if (!_sessions.Remove(key, out session))
            {
                return;
            }
        }

        session.Dispose();
    }

    /// <summary>Releases all cached sessions with their models. The next use makes them again.</summary>
    public void UnloadAll()
    {
        OnnxModelSession[] sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var s in sessions)
        {
            s.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        UnloadAll();
    }

    /// <summary>Replaces a DirectML session that failed at run time with a CPU session (device removed, driver failure).</summary>
    /// <param name="session">The failed session.</param>
    /// <param name="factory">Recreates the session for given options.</param>
    /// <returns>The CPU session.</returns>
    internal OnnxModelSession FallBackToCpu(OnnxModelSession session, Func<SessionOptions, InferenceSession> factory)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _directMLFailed = true;
            if (_sessions.TryGetValue(session.Key, out var current) && current.Provider == OnnxExecutionProvider.Cpu)
            {
                return current;
            }

            var cpu = CreateCpu(session.Key, factory);
            _sessions[session.Key] = cpu;
            session.Replacement = cpu;
            session.Dispose(); // retires it: the native session goes when the other runs still on it return
            return cpu;
        }
    }

    private OnnxModelSession GetOrCreate(string key, Func<SessionOptions, InferenceSession> factory)
    {
        if (!IsRuntimeAvailable)
        {
            throw new InvalidOperationException("The ONNX Runtime is not available: " + RuntimeError);
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(key, out var existing))
            {
                return existing;
            }

            OnnxModelSession? session = null;
            if (PrefersDirectML)
            {
                try
                {
                    using var options = CreateOptions();
                    options.EnableMemoryPattern = false;
                    options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                    options.AppendExecutionProvider_DML(_deviceId.Value!.Value);
                    session = new OnnxModelSession(this, key, factory(options), OnnxExecutionProvider.DirectML, factory);
                }
                catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException or SEHException)
                {
                    _directMLFailed = true;
                    _logger.LogWarning(ex, "DirectML execution provider failed to initialise; using the CPU execution provider.");
                }
            }

            session ??= CreateCpu(key, factory);
            _sessions[key] = session;
            return session;
        }
    }

    private OnnxModelSession CreateCpu(string key, Func<SessionOptions, InferenceSession> factory)
    {
        using var options = CreateOptions();
        options.AppendExecutionProvider_CPU(1);
        return new OnnxModelSession(this, key, factory(options), OnnxExecutionProvider.Cpu, factory);
    }

    private static SessionOptions CreateOptions() => new()
    {
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
    };

    private int? ResolveDeviceId()
    {
        try
        {
            var adapters = DxgiAdapterLocator.Enumerate();
            string? description = null;
            long? luid = _options.AdapterLuid;
            try
            {
                if (_gpu() is { IsWarp: false } gpu)
                {
                    description = gpu.Adapter.Description;
                    luid ??= gpu.Adapter.Luid != 0 ? gpu.Adapter.Luid : null;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                description = null;
            }

            return DxgiAdapterLocator.SelectIndex(adapters, luid, description);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "DXGI adapter enumeration failed.");
            return null;
        }
    }

    private static (bool, string?, string[]) ProbeRuntime()
    {
        try
        {
            var providers = OrtEnv.Instance().GetAvailableProviders();
            return (true, null, providers);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException or OnnxRuntimeException or BadImageFormatException)
        {
            return (false, ex.GetBaseException().Message, []);
        }
    }
}
