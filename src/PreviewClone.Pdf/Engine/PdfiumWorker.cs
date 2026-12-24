using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// The single gateway to PDFium. PDFium is not thread-safe, so every PDFium call in the process runs on one dedicated
/// background thread: <c>FPDF_InitLibraryWithConfig</c> runs once when the thread starts and <c>FPDF_DestroyLibrary</c>
/// when the last worker is disposed. Work is queued in FIFO order; a cancelled token removes a queued item before it
/// starts (a running PDFium call cannot be interrupted).
/// </summary>
/// <remarks>
/// All instances share the same process-wide thread (reference counted), so several DI containers or test fixtures can
/// coexist without ever calling PDFium concurrently. Task continuations never run on the worker thread. When a call does not
/// come back, the thread is replaced (<see cref="PdfiumHost"/>, <see cref="IPdfWorkMonitor"/>).
/// </remarks>
public sealed class PdfiumWorker : IPdfWorkMonitor, IAsyncDisposable, IDisposable
{
    private readonly PdfiumHost _host;
    private int _disposed;

    /// <summary>Initializes a worker (starts and initializes the shared PDFium thread if needed).</summary>
    public PdfiumWorker()
        : this(PdfiumHost.Shared, null)
    {
    }

    /// <summary>Initializes a worker (starts and initializes the shared PDFium thread if needed).</summary>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    public PdfiumWorker(ILogger<PdfiumWorker>? logger)
        : this(PdfiumHost.Shared, logger)
    {
    }

    /// <param name="host">The owner of the thread (tests use one of their own).</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    internal PdfiumWorker(PdfiumHost host, ILogger? logger)
    {
        _host = host;
        host.AddReference(logger);
        host.StatusChanged += OnStatusChanged;
    }

    /// <inheritdoc />
    public event EventHandler? StatusChanged;

    /// <summary>Gets a value indicating whether PDFium loaded and initialized successfully.</summary>
    public bool IsAvailable => _host.Thread.InitializationError is null;

    /// <summary>Gets the reason PDFium is unavailable (native library missing or wrong architecture), or <see langword="null"/>.</summary>
    public string? UnavailableReason => _host.Thread.InitializationError is { } error
        ? error.Message + (error.InnerException is { } inner ? " " + inner.Message : string.Empty)
        : null;

    /// <summary>Gets a value indicating whether the calling thread is the PDFium worker thread.</summary>
    public bool IsWorkerThread => PdfiumThread.Current?.Host == _host;

    /// <summary>Gets the managed thread id of the PDFium worker thread (diagnostics and tests).</summary>
    public int WorkerThreadId => _host.Thread.ManagedThreadId;

    /// <inheritdoc />
    public PdfWorkStatus Status => _host.Status;

    internal PdfiumThread Thread => _host.Thread;

    /// <inheritdoc />
    public bool StopWaiting() => _host.StopWaiting();

    /// <summary>Runs <paramref name="func"/> on the PDFium thread.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="func">The work; it may call PDFium.</param>
    /// <param name="ct">Cancels the work if it has not started yet.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ObjectDisposedException">The worker has been disposed.</exception>
    /// <exception cref="PdfNotRespondingException">PDFium did not return from this work.</exception>
    public Task<T> InvokeAsync<T>(Func<T> func, CancellationToken ct = default) => InvokeAsync(func, null, ct);

    /// <summary>Runs <paramref name="action"/> on the PDFium thread.</summary>
    /// <param name="action">The work; it may call PDFium.</param>
    /// <param name="ct">Cancels the work if it has not started yet.</param>
    /// <returns>A task that completes when the work has run.</returns>
    /// <exception cref="ObjectDisposedException">The worker has been disposed.</exception>
    /// <exception cref="PdfNotRespondingException">PDFium did not return from this work.</exception>
    public Task InvokeAsync(Action action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(
            () =>
            {
                action();
                return true;
            },
            null,
            ct);
    }

    /// <summary>Releases this reference; the last reference shuts the PDFium thread down and destroys the library.</summary>
    /// <returns>A task that completes when the thread has stopped (or immediately when other references remain).</returns>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _host.StatusChanged -= OnStatusChanged;
        return new ValueTask(_host.ReleaseAsync());
    }

    /// <summary>Synchronous <see cref="DisposeAsync"/> (DI containers disposed synchronously).</summary>
    /// <exception cref="InvalidOperationException">Called on the PDFium worker thread itself.</exception>
    public void Dispose()
    {
        if (IsWorkerThread)
        {
            throw new InvalidOperationException("The PDFium worker cannot be disposed from its own thread.");
        }

        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Runs work that belongs to a document on the PDFium thread.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="func">The work.</param>
    /// <param name="owner">What it belongs to; the watchdog names it and leaves the others alone.</param>
    /// <param name="ct">Cancels the work if it has not started yet.</param>
    /// <returns>The result.</returns>
    internal Task<T> InvokeAsync<T>(Func<T> func, PdfiumWorkOwner? owner, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _host.InvokeAsync(func, owner, ct);
    }

    /// <summary>Returns whether the call that is slow right now belongs to <paramref name="owner"/>.</summary>
    /// <param name="owner">The owner.</param>
    /// <returns><see langword="false"/> also when no call is slow.</returns>
    internal bool IsSlow(PdfiumWorkOwner owner) => _host.SlowOwner == owner;

    /// <summary>Waits for work whose result nobody needs, but not for a call that is slow.</summary>
    /// <param name="work">The work.</param>
    /// <returns>A task that completes when the work is done or a call is slow.</returns>
    internal async Task WaitUnlessSlowAsync(Task work)
    {
        if (await Task.WhenAny(work, _host.WhenSlow).ConfigureAwait(false) == work)
        {
            await work.ConfigureAwait(false);
        }
    }

    /// <summary>Queues fire-and-forget work (finalizers); fails only once the shared thread has stopped.</summary>
    internal bool TryPost(Action action) => _host.TryPost(action);

    private void OnStatusChanged(object? sender, EventArgs e) => StatusChanged?.Invoke(this, EventArgs.Empty);
}
