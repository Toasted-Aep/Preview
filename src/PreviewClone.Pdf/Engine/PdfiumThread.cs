using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>A native object owned by the PDFium thread that must be released before <c>FPDF_DestroyLibrary</c>.</summary>
internal interface IPdfiumResource
{
    /// <summary>Releases the native object. Called on the PDFium thread only.</summary>
    void ReleaseOnWorker();
}

/// <summary>
/// The dedicated thread that makes every PDFium call (PDFium is not thread-safe). It initializes a copy of the library when it
/// starts, runs queued work items in FIFO order, releases leaked native objects and calls <c>FPDF_DestroyLibrary</c> when it is
/// shut down. A watchdog looks at it from outside; see <see cref="PdfiumHost"/> for what happens to a thread that is stuck.
/// </summary>
internal sealed unsafe class PdfiumThread
{
    /// <summary>
    /// The stack reserved for the worker. PDFium recurses on nested content (forms, patterns, malformed files); a large
    /// stack avoids stack overflows that would terminate the process.
    /// </summary>
    private const int StackSizeBytes = 16 * 1024 * 1024;

    [ThreadStatic]
    private static PdfiumThread? t_current;

    private readonly BlockingCollection<IWorkItem> _queue = new(new ConcurrentQueue<IWorkItem>());
    private readonly HashSet<IPdfiumResource> _resources = new(ReferenceEqualityComparer.Instance);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _started = new(false);
    private readonly PdfiumLibrary _library;
    private readonly Thread _thread;
    private readonly Timer _watchdog;
    private PdfiumCalls* _calls;
    private uint _nativeId;
    private Exception? _initializationError;

    // Written by the PDFium thread, read by the watchdog.
    private IWorkItem? _item;
    private PdfiumWorkOwner? _owner;
    private volatile bool _isAbandoned;
    private int _isWatched;

    // The watchdog's own notes.
    private (long Started, long Callbacks) _seen;
    private long _seenAt;
    private TimeSpan _waited;
    private long _memoryBefore;
    private bool _isSlow;
    private int _isChecking;

    /// <param name="host">What the watchdog reports to.</param>
    /// <param name="library">A copy of PDFium that nobody else uses.</param>
    /// <param name="logger">The logger.</param>
    public PdfiumThread(PdfiumHost host, PdfiumLibrary library, ILogger? logger)
    {
        Host = host;
        Logger = logger;
        _library = library;
        _watchdog = new Timer(static state => ((PdfiumThread)state!).Check(), this, Timeout.Infinite, Timeout.Infinite);
        _thread = new Thread(ThreadMain, StackSizeBytes)
        {
            IsBackground = true,
            Name = "PDFium worker",
        };
        _thread.Start();
        _started.Wait();
        _started.Dispose();
    }

    /// <summary>A piece of queued work.</summary>
    internal interface IWorkItem
    {
        /// <summary>Gets what the work belongs to.</summary>
        PdfiumWorkOwner? Owner { get; }

        /// <summary>Runs the work, unless it was cancelled.</summary>
        void Run();

        /// <summary>Lets work fail that has not started.</summary>
        void Abort(Exception error);

        /// <summary>Gets a value indicating whether <see cref="Run"/> has begun.</summary>
        bool HasStarted { get; }

        /// <summary>Lets work fail whose call does not come back.</summary>
        void Leave(Exception error);
    }

    /// <summary>Gets the PDFium thread the caller runs on, or <see langword="null"/>.</summary>
    public static PdfiumThread? Current => t_current;

    /// <summary>Gets the host.</summary>
    public PdfiumHost Host { get; }

    /// <summary>Gets the logger.</summary>
    public ILogger? Logger { get; }

    /// <summary>Gets the error raised while loading/initializing PDFium, or <see langword="null"/> when it is ready.</summary>
    public Exception? InitializationError => _initializationError;

    /// <summary>Gets a value indicating whether the calling thread is this worker.</summary>
    public bool IsCurrentThread => ReferenceEquals(t_current, this);

    /// <summary>Gets the managed thread id of the worker.</summary>
    public int ManagedThreadId => _thread.ManagedThreadId;

    /// <summary>Gets a value indicating whether the thread was given up. Native objects made by it must never be used again.</summary>
    public bool IsAbandoned => _isAbandoned;

    /// <summary>Gets what the running work belongs to.</summary>
    public PdfiumWorkOwner? CurrentOwner => Volatile.Read(ref _owner);

    /// <summary>Gets a value indicating whether a native call is running.</summary>
    public bool IsInNativeCall => _calls != null && Volatile.Read(ref _calls->Finished) != Volatile.Read(ref _calls->Started);

    /// <summary>Gets the name of the PDFium function that was called last, for the log.</summary>
    public string? CurrentFunction => _calls == null ? null : PdfiumNative.FunctionNames[Volatile.Read(ref _calls->Function)];

    /// <summary>Runs work of a work item at once (a work item that uses the worker itself).</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="func">The work.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A completed task.</returns>
    public static Task<T> RunInline<T>(Func<T> func, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        try
        {
            return Task.FromResult(func());
        }
        catch (OperationCanceledException oce)
        {
            return Task.FromCanceled<T>(oce.CancellationToken.IsCancellationRequested ? oce.CancellationToken : new CancellationToken(true));
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <summary>Stops a thread that was given up (it takes some milliseconds).</summary>
    public void Freeze()
    {
        if (!_library.Freeze(_nativeId))
        {
            Logger?.LogWarning("The thread that does not respond could not be stopped.");
        }
    }

    /// <summary>Queues work.</summary>
    /// <param name="item">The work.</param>
    /// <returns><see langword="false"/> after shutdown.</returns>
    public bool TryAdd(IWorkItem item)
    {
        try
        {
            _queue.Add(item, CancellationToken.None);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Tracks a native object so it is released before the library is destroyed. Worker thread only.</summary>
    public void Register(IPdfiumResource resource)
    {
        EnsureOnWorker();
        _resources.Add(resource);
    }

    /// <summary>Stops tracking a native object. Worker thread only.</summary>
    public void Unregister(IPdfiumResource resource)
    {
        EnsureOnWorker();
        _resources.Remove(resource);
    }

    /// <summary>Drains the queue, releases leaked resources, destroys the library and stops the thread.</summary>
    public Task ShutdownAsync()
    {
        try
        {
            _queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }

        return _stopped.Task;
    }

    /// <summary>
    /// Gives the thread up: it ends without touching the library again if the call ever comes back. Called by the host under
    /// its lock.
    /// </summary>
    /// <param name="failure">What all work of the owner of the running work fails with from now on.</param>
    /// <returns>The running work, which the host lets fail, and the work that has not started, in its order.</returns>
    public (IWorkItem? Running, IReadOnlyList<IWorkItem> Waiting) Abandon(PdfNotRespondingException failure)
    {
        _isAbandoned = true;
        _library.Block();
        _watchdog.Dispose();
        CurrentOwner?.Fail(failure);
        var waiting = new List<IWorkItem>();
        var running = Volatile.Read(ref _item);
        if (running is not null)
        {
            // The thread can be stuck in what it does before the work itself (see BeforeOthers); then this has not started.
            waiting.Add(running);
        }

        _queue.CompleteAdding();
        while (_queue.TryTake(out var next))
        {
            waiting.Add(next);
        }

        try
        {
            _thread.Priority = ThreadPriority.Lowest;
        }
        catch (ThreadStateException)
        {
            // It has just come back.
        }

        return (running is { HasStarted: true } ? running : null, waiting);
    }

    private void EnsureOnWorker()
    {
        if (!IsCurrentThread)
        {
            throw new InvalidOperationException("PDFium objects may only be used on the PDFium worker thread.");
        }
    }

    private void ThreadMain()
    {
        t_current = this;
        _nativeId = StuckThread.CurrentId();
        try
        {
            _calls = _library.AttachToThisThread();
            var config = default(FpdfLibraryConfig);
            config.Version = 2;
            PdfiumNative.FPDF_InitLibraryWithConfig(&config);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _initializationError = new InvalidOperationException(
                "The PDFium native library (pdfium.dll from the bblanchon.PDFium.Win32 package) could not be loaded for this process architecture.",
                ex);
            Logger?.LogError(ex, "PDFium could not be initialized.");
        }
        finally
        {
            _started.Set();
        }

        foreach (var item in _queue.GetConsumingEnumerable())
        {
            if (_initializationError is { } error)
            {
                item.Abort(error);
                continue;
            }

            Watch();
            ProtectLastOwner(item);
            if (_isAbandoned)
            {
                break;
            }

            Volatile.Write(ref _owner, item.Owner);
            item.Run();
            Volatile.Write(ref _item, null);
            if (_isAbandoned)
            {
                break;
            }
        }

        _watchdog.Dispose();
        if (_initializationError is null && !_isAbandoned)
        {
            foreach (var resource in _resources.ToArray())
            {
                try
                {
                    resource.ReleaseOnWorker();
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning(ex, "Releasing a leaked PDFium object failed.");
                }
            }

            _resources.Clear();
            PdfiumNative.FPDF_DestroyLibrary();
        }

        // A thread that was given up leaves its documents open: they stay consistent, and nobody knows them any more.
        PdfiumNative.UseOnThisThread(null);
        _library.Leave();
        t_current = null;
        _stopped.TrySetResult();
    }

    /// <summary>Lets the document that was worked on last save its state before the work of another one starts.</summary>
    private void ProtectLastOwner(IWorkItem next)
    {
        // From here on the work is what waits if this never ends; the owner is still the last one.
        Volatile.Write(ref _item, next);
        if (_owner is { BeforeOthers: { } protect } last && last != next.Owner)
        {
            try
            {
                protect();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "The state of a changed PDF could not be kept.");
            }
        }
    }

    /// <summary>Starts the watchdog when it sleeps (it does while there is nothing to do).</summary>
    private void Watch()
    {
        if (Interlocked.Exchange(ref _isWatched, 1) == 0)
        {
            ChangeWatchdog(Host.Options.Interval);
        }
    }

    private void ChangeWatchdog(TimeSpan interval)
    {
        try
        {
            _watchdog.Change(interval, interval);
        }
        catch (ObjectDisposedException)
        {
            // Given up or shut down.
        }
    }

    /// <summary>Looks whether the thread still makes progress (timer thread).</summary>
    private void Check()
    {
        if (_isAbandoned || Interlocked.Exchange(ref _isChecking, 1) != 0)
        {
            return;
        }

        try
        {
            var options = Host.Options;
            var now = Stopwatch.GetTimestamp();
            var passed = Stopwatch.GetElapsedTime(_seenAt, now);
            _seenAt = now;
            var state = (Volatile.Read(ref _calls->Started), Volatile.Read(ref _calls->Callbacks));
            if (!IsInNativeCall || state != _seen)
            {
                _seen = state;
                _waited = TimeSpan.Zero;
                _memoryBefore = StuckThread.PrivateBytes();
                if (_isSlow)
                {
                    _isSlow = false;
                    Host.Report(this, null);
                }

                if (Volatile.Read(ref _item) is null)
                {
                    // Nothing to do: no timer needs to wake the processor up.
                    ChangeWatchdog(Timeout.InfiniteTimeSpan);
                    Volatile.Write(ref _isWatched, 0);
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref _item) is not null)
                    {
                        Watch();
                    }
                }

                return;
            }

            if (options.WaitsForDebugger && Debugger.IsAttached)
            {
                return;
            }

            // The time the PC slept does not count, nor time in which this process did not get to run.
            _waited += passed < 2 * options.Interval ? passed : 2 * options.Interval;
            var owner = CurrentOwner;
            var patience = owner is { HasChanges: true } && options.GiveUpChangedAfter > options.GiveUpAfter ? options.GiveUpChangedAfter : options.GiveUpAfter;
            if (_waited >= patience + TimeSpan.FromSeconds((double)(owner?.Bytes ?? 0) / options.BytesPerExtraSecond)
                || (_isSlow && StuckThread.PrivateBytes() - _memoryBefore > options.MaxMemoryOfOneCall))
            {
                Host.GiveUp(this);
            }
            else if (_waited >= options.SlowAfter && !_isSlow)
            {
                _isSlow = true;
                Host.Report(this, owner ?? new PdfiumWorkOwner(null));
            }
        }
        finally
        {
            Volatile.Write(ref _isChecking, 0);
        }
    }

    /// <summary>Work with a result.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    internal sealed class WorkItem<T> : IWorkItem
    {
        private const int Pending = 0;
        private const int Started = 1;
        private const int Cancelled = 2;

        private readonly Func<T> _func;
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;
        private int _state;

        /// <param name="func">The work.</param>
        /// <param name="owner">What it belongs to.</param>
        /// <param name="ct">Cancels it while it waits.</param>
        public WorkItem(Func<T> func, PdfiumWorkOwner? owner, CancellationToken ct)
        {
            _func = func;
            Owner = owner;
            if (ct.CanBeCanceled)
            {
                _registration = ct.UnsafeRegister(static (state, token) => ((WorkItem<T>)state!).TryCancel(token), this);
            }
        }

        /// <summary>Gets the task of the result.</summary>
        public Task<T> Task => _tcs.Task;

        /// <summary>Gets a value indicating whether the work is done, or was cancelled.</summary>
        public bool IsCompleted => _tcs.Task.IsCompleted;

        /// <inheritdoc />
        public PdfiumWorkOwner? Owner { get; }

        /// <inheritdoc />
        public void Run()
        {
            if (Interlocked.CompareExchange(ref _state, Started, Pending) != Pending)
            {
                return;
            }

            _registration.Unregister();
            try
            {
                _tcs.TrySetResult(_func());
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        /// <inheritdoc />
        public void Abort(Exception error)
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Pending) == Pending)
            {
                _registration.Unregister();
                _tcs.TrySetException(error);
            }
        }

        /// <inheritdoc />
        public bool HasStarted => Volatile.Read(ref _state) == Started;

        /// <inheritdoc />
        public void Leave(Exception error) => _tcs.TrySetException(error);

        private void TryCancel(CancellationToken token)
        {
            // Only items that have not started yet are cancelled; a running PDFium call cannot be interrupted.
            if (Interlocked.CompareExchange(ref _state, Cancelled, Pending) == Pending)
            {
                _tcs.TrySetCanceled(token);
            }
        }
    }
}
