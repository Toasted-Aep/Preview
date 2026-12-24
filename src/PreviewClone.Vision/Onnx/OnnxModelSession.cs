using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace PreviewClone.Vision.Onnx;

/// <summary>A dense float32 tensor exchanged with an ONNX session.</summary>
/// <param name="Data">The row-major data.</param>
/// <param name="Shape">The shape.</param>
public sealed record OnnxTensor(float[] Data, long[] Shape)
{
    /// <summary>Gets the data.</summary>
    public float[] Data { get; init; } = Data is not null && Shape is not null && Data.LongLength == Shape.Aggregate(1L, (a, d) => a * d)
        ? Data
        : throw new ArgumentException("The data length does not match the shape.", nameof(Data));

    /// <summary>Gets the width (last dimension).</summary>
    public int Width => Shape.Length >= 1 ? (int)Shape[^1] : 1;

    /// <summary>Gets the height (second-to-last dimension).</summary>
    public int Height => Shape.Length >= 2 ? (int)Shape[^2] : 1;
}

/// <summary>
/// A loaded ONNX model session (thread-safe <see cref="RunAsync"/>). Runs hold a lease on the native session:
/// <see cref="Dispose"/> (from <see cref="OnnxRunner.Unload"/>, the DirectML→CPU fallback or app exit) only <i>retires</i> the
/// session — new runs are refused or sent to the CPU replacement — and the native <see cref="InferenceSession"/> is released
/// when the last run in flight returns, so it is never freed under a running inference.
/// </summary>
public sealed class OnnxModelSession : IDisposable
{
    private readonly OnnxRunner _runner;
    private readonly Func<SessionOptions, InferenceSession> _factory;
    private readonly InferenceSession _session;
    private readonly Lock _lifetime = new();
    private int _leases;
    private bool _retired;
    private bool _released;

    internal OnnxModelSession(OnnxRunner runner, string key, InferenceSession session, OnnxExecutionProvider provider, Func<SessionOptions, InferenceSession> factory)
    {
        _runner = runner;
        Key = key;
        _session = session;
        Provider = provider;
        _factory = factory;
        InputNames = [.. session.InputNames];
        OutputNames = [.. session.OutputNames];
    }

    /// <summary>Gets the cache key.</summary>
    public string Key { get; }

    /// <summary>Gets the execution provider.</summary>
    public OnnxExecutionProvider Provider { get; }

    /// <summary>Gets the input names in model order.</summary>
    public IReadOnlyList<string> InputNames { get; }

    /// <summary>Gets the output names in model order.</summary>
    public IReadOnlyList<string> OutputNames { get; }

    /// <summary>Gets the CPU session that replaced this one after a DirectML failure, or <see langword="null"/>.</summary>
    internal OnnxModelSession? Replacement { get; set; }

    /// <summary>Gets whether the native session has been released (retired and no run in flight).</summary>
    internal bool IsReleased
    {
        get
        {
            lock (_lifetime)
            {
                return _released;
            }
        }
    }

    /// <summary>Returns an input's declared shape (dynamic dimensions are -1).</summary>
    /// <param name="name">The input name.</param>
    /// <returns>The shape.</returns>
    public IReadOnlyList<long> GetInputShape(string name) => _session.InputMetadata[name].Dimensions.Select(d => (long)d).ToArray();

    /// <summary>Runs the model off the calling thread. A DirectML failure retries once on a CPU session.</summary>
    /// <param name="inputs">The named inputs.</param>
    /// <param name="ct">Cancellation token (terminates the run).</param>
    /// <returns>All outputs by name.</returns>
    public Task<IReadOnlyDictionary<string, OnnxTensor>> RunAsync(IReadOnlyDictionary<string, OnnxTensor> inputs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyDictionary<string, OnnxTensor>>(() => RunLeased(inputs, ct), ct);
    }

    /// <summary>Retires the session; the native session is released once no run is in flight.</summary>
    public void Dispose()
    {
        bool release;
        lock (_lifetime)
        {
            if (_retired)
            {
                return;
            }

            _retired = true;
            release = _leases == 0;
            _released |= release;
        }

        if (release)
        {
            _session.Dispose();
        }
    }

    /// <summary>Takes a run lease; <see langword="false"/> once the session is retired.</summary>
    internal bool TryAcquire()
    {
        lock (_lifetime)
        {
            if (_retired)
            {
                return false;
            }

            _leases++;
            return true;
        }
    }

    /// <summary>Returns a run lease, releasing the native session when it was the last one of a retired session.</summary>
    internal void ReleaseLease()
    {
        bool release;
        lock (_lifetime)
        {
            _leases--;
            release = _retired && _leases == 0 && !_released;
            _released |= release;
        }

        if (release)
        {
            _session.Dispose();
        }
    }

    private IReadOnlyDictionary<string, OnnxTensor> RunLeased(IReadOnlyDictionary<string, OnnxTensor> inputs, CancellationToken ct)
    {
        if (!TryAcquire())
        {
            // Retired: a DirectML session that failed hands over to its CPU replacement; an unloaded model is gone.
            return Replacement is { } replacement
                ? replacement.RunLeased(inputs, ct)
                : throw new ObjectDisposedException(nameof(OnnxModelSession), "The model was unloaded while it was in use.");
        }

        var fallBack = false;
        try
        {
            return Run(inputs, ct);
        }
        catch (OnnxRuntimeException) when (Provider == OnnxExecutionProvider.DirectML && !ct.IsCancellationRequested)
        {
            fallBack = true;
        }
        finally
        {
            ReleaseLease();
        }

        return fallBack ? _runner.FallBackToCpu(this, _factory).RunLeased(inputs, ct) : throw new InvalidOperationException();
    }

    /// <summary>Runs on the native session; the caller holds a lease.</summary>
    internal Dictionary<string, OnnxTensor> Run(IReadOnlyDictionary<string, OnnxTensor> inputs, CancellationToken ct)
    {
        var named = inputs.Select(kv => NamedOnnxValue.CreateFromTensor(kv.Key, new DenseTensor<float>(kv.Value.Data, kv.Value.Shape.Select(d => checked((int)d)).ToArray()))).ToList();
        using var runOptions = new RunOptions();
        using var registration = ct.Register(() => runOptions.Terminate = true);
        try
        {
            using var results = _session.Run(named, OutputNames, runOptions);
            var map = new Dictionary<string, OnnxTensor>(StringComparer.Ordinal);
            foreach (var r in results)
            {
                if (r.Value is Tensor<float> t)
                {
                    map[r.Name] = new OnnxTensor(t.ToArray(), t.Dimensions.ToArray().Select(d => (long)d).ToArray());
                }
            }

            return map;
        }
        catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
