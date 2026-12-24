using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vortice.WIC;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Owns the process-wide WIC imaging factory and probes which WIC codecs are installed.
/// </summary>
/// <remarks>
/// <para><b>Threading model.</b> <c>CLSID_WICImagingFactory</c> is registered with the "Both" threading model and is
/// free-threaded, so one factory instance is shared by every thread. Decoders, encoders, frames and converters created
/// from it are <i>not</i> thread-safe; the engine creates them per call, uses them on that one thread and disposes them
/// before returning. All WIC work runs on thread-pool threads (<see cref="Task.Run(Action)"/>), never on the UI thread,
/// and every entry point calls <see cref="EnsureComInitialized"/> first, which joins the multithreaded apartment once
/// per thread (a thread that is already single-threaded keeps its apartment; WIC works in both).</para>
/// <para>Codec availability (HEIF and WebP decoders and encoders come from optional Store extensions) is probed lazily
/// by trying to instantiate a decoder or encoder for a container format, and cached.</para>
/// </remarks>
internal sealed partial class WicFactory : IDisposable
{
    private const uint CoInitMultithreaded = 0x0;

    [ThreadStatic]
    private static bool t_comInitialized;

    private readonly Lazy<IWICImagingFactory?> _factory;
    private readonly ConcurrentDictionary<Guid, bool> _decoders = new();
    private readonly ConcurrentDictionary<Guid, bool> _encoders = new();
    private Exception? _creationError;
    private bool _disposed;

    /// <summary>Initializes a new instance; the COM factory is created on first use.</summary>
    public WicFactory()
    {
        _factory = new Lazy<IWICImagingFactory?>(Create, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets a value indicating whether WIC could be created on this machine.</summary>
    public bool IsAvailable => _factory.Value is not null;

    /// <summary>Gets the error that prevented WIC from being created, if any.</summary>
    public Exception? CreationError
    {
        get
        {
            _ = _factory.Value;
            return _creationError;
        }
    }

    /// <summary>Gets the shared factory.</summary>
    /// <exception cref="InvalidOperationException">WIC is not available.</exception>
    public IWICImagingFactory Factory
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _factory.Value ?? throw new InvalidOperationException("Windows Imaging Component is not available.", _creationError);
        }
    }

    /// <summary>Joins the multithreaded apartment on the calling thread if it has not initialised COM yet.</summary>
    public static void EnsureComInitialized()
    {
        if (t_comInitialized)
        {
            return;
        }

        // S_OK / S_FALSE: joined (or already in) the MTA. RPC_E_CHANGED_MODE: the thread is an STA, which WIC also
        // supports. The apartment is intentionally never left: pool threads live for the process lifetime.
        _ = CoInitializeEx(0, CoInitMultithreaded);
        t_comInitialized = true;
    }

    /// <summary>Returns whether a WIC decoder exists for <paramref name="container"/>.</summary>
    /// <param name="container">The container format GUID.</param>
    /// <returns>Whether WIC can decode the container.</returns>
    public bool HasDecoder(Guid container)
        => IsAvailable && _decoders.GetOrAdd(container, static (guid, self) => self.Probe(() => self.Factory.CreateDecoder(guid)), this);

    /// <summary>Returns whether a WIC encoder exists for <paramref name="container"/>.</summary>
    /// <param name="container">The container format GUID.</param>
    /// <returns>Whether WIC can encode the container.</returns>
    public bool HasEncoder(Guid container)
        => IsAvailable && _encoders.GetOrAdd(container, static (guid, self) => self.Probe(() => self.Factory.CreateEncoder(guid)), this);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_factory.IsValueCreated)
        {
            _factory.Value?.Dispose();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    private bool Probe(Func<IDisposable> create)
    {
        EnsureComInitialized();
        try
        {
            using var component = create();
            return true;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private IWICImagingFactory? Create()
    {
        EnsureComInitialized();
        try
        {
            return new IWICImagingFactory();
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            _creationError = ex;
            return null;
        }
    }
}
