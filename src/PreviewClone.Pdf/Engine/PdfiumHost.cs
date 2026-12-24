using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>How long the watchdog waits.</summary>
internal sealed record PdfiumWatchdogOptions
{
    /// <summary>Gets the time after which a single native call counts as slow.</summary>
    public TimeSpan SlowAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets the time after which it is given up. Healthy calls of a minute exist (a huge drawing, a damaged file whose objects
    /// PDFium has to find one by one), so the user can stop earlier and the size of the file counts.
    /// </summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the time after which a call of a document with changes is given up. Its changes are lost with it, so that is left to
    /// the user (Stop) for as long as it is reasonable to let the other PDFs wait.
    /// </summary>
    public TimeSpan GiveUpChangedAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets the bytes of a file that allow one more second.</summary>
    public long BytesPerExtraSecond { get; init; } = 5_000_000;

    /// <summary>
    /// Gets the memory a single call may take before it is given up at once: a quarter of the PC's, at least 2 GB. PDFium ends
    /// the process when there is no more. Only the memory of the whole app can be measured, and an image can need as much, so
    /// this counts only for a call that takes longer than <see cref="SlowAfter"/>.
    /// </summary>
    public long MaxMemoryOfOneCall { get; init; } = Math.Max(2_000_000_000, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);

    /// <summary>Gets a value indicating whether a thread that was given up is stopped. It may come back otherwise.</summary>
    public bool FreezesLostThreads { get; init; } = true;

    /// <summary>Gets the time between two looks at the thread.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the longest wait for the last thread of a library copy before a new one may use it.</summary>
    public TimeSpan HandOverPatience { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets a value indicating whether a debugger that stops the process stops the watchdog too.</summary>
    public bool WaitsForDebugger { get; init; } = true;
}

/// <summary>The document (or the file being opened) that some work on the PDFium thread belongs to.</summary>
/// <param name="fileName">The file name, for messages.</param>
/// <param name="bytes">The size of the file.</param>
internal sealed class PdfiumWorkOwner(string? fileName, long bytes = 0)
{
    private volatile PdfNotRespondingException? _failure;

    /// <summary>Gets the file name, for messages.</summary>
    public string? FileName { get; } = fileName;

    /// <summary>Gets the size of the file.</summary>
    public long Bytes { get; } = bytes;

    /// <summary>
    /// Gets or sets what runs on the PDFium thread before the next work that belongs to somebody else: a changed document
    /// saves its state there, so that it can go on when that other work never ends.
    /// </summary>
    public Action? BeforeOthers { get; set; }

    /// <summary>Gets or sets a value indicating whether the document was changed since it was opened.</summary>
    public bool HasChanges { get; set; }

    /// <summary>Gets the reason no more work of this owner is accepted.</summary>
    public PdfNotRespondingException? Failure => _failure;

    /// <summary>Notes that a call of this owner did not come back.</summary>
    /// <param name="failure">What its work fails with.</param>
    public void Fail(PdfNotRespondingException failure) => _failure = failure;
}

/// <summary>
/// The PDFium thread all <see cref="PdfiumWorker"/> objects share: starts it for the first one, stops it after the last one,
/// and replaces it when a call does not come back.
/// </summary>
/// <remarks>
/// <para>PDFium keeps its state in global variables without locks, so a second thread must not enter the library while a call
/// is stuck in it. It does not have to: the work goes on in a second copy of the file, a module with globals of its own
/// (<see cref="PdfiumLibrary"/>). Nothing native is carried over. A document is opened again from the bytes it was opened from,
/// or from the state it saved before the other document's work began (<see cref="PdfiumDocumentHandle"/>).</para>
/// <para>What this cannot do without a process of its own: the stuck thread is stopped (<see cref="StuckThread"/>) but its memory
/// is not free before the app is closed; there are two copies, so the second file that blocks PDFium ends all work with PDFs;
/// and a crash inside PDFium still ends the app.</para>
/// </remarks>
internal sealed class PdfiumHost
{
    private readonly Lock _gate = new();
    private readonly IReadOnlyList<PdfiumLibrary> _libraries;
    private PdfiumThread? _thread;
    private TaskCompletionSource _slow = NewSignal();
    private PdfWorkStatus _status = new(PdfWorkState.Responding, null);
    private PdfiumWorkOwner? _slowOwner;
    private int _references;

    /// <param name="libraries">The copies of PDFium, in the order of use.</param>
    /// <param name="options">The limits.</param>
    public PdfiumHost(IReadOnlyList<PdfiumLibrary> libraries, PdfiumWatchdogOptions? options = null)
    {
        _libraries = libraries;
        Options = options ?? new PdfiumWatchdogOptions();
    }

    /// <summary>Raised (not on the PDFium thread) when <see cref="Status"/> has changed.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Gets the host of the process.</summary>
    public static PdfiumHost Shared { get; } = new(PdfiumLibrary.Shipped());

    /// <summary>Gets the limits.</summary>
    public PdfiumWatchdogOptions Options { get; }

    /// <summary>Gets what the thread is doing.</summary>
    public PdfWorkStatus Status => Volatile.Read(ref _status);

    /// <summary>Gets what the slow call belongs to; <see langword="null"/> when no call is slow.</summary>
    public PdfiumWorkOwner? SlowOwner => Volatile.Read(ref _slowOwner);

    /// <summary>Gets a task that completes as soon as a call is slow; a new one once it is over.</summary>
    public Task WhenSlow => Volatile.Read(ref _slow).Task;

    /// <summary>Gets the thread in use.</summary>
    /// <exception cref="ObjectDisposedException">No worker is alive.</exception>
    public PdfiumThread Thread => Volatile.Read(ref _thread) ?? throw WorkerGone();

    /// <summary>Adds a reference and starts the thread for the first one.</summary>
    /// <param name="logger">The logger of a thread that is started.</param>
    public void AddReference(ILogger? logger)
    {
        lock (_gate)
        {
            _thread ??= StartThread(logger) ?? throw new InvalidOperationException("PDFs cannot be shown until Preview Clone is started again.");
            _references++;
        }
    }

    /// <summary>Drops a reference; the last one stops the thread.</summary>
    /// <returns>A task that completes when the thread has stopped (at once when it did not have to, or does not respond).</returns>
    public Task ReleaseAsync()
    {
        PdfiumThread thread;
        lock (_gate)
        {
            if (--_references > 0 || _thread is null)
            {
                return Task.CompletedTask;
            }

            thread = _thread;
            _thread = null;
        }

        return thread.IsAbandoned ? Task.CompletedTask : thread.ShutdownAsync();
    }

    /// <summary>Queues work on the thread in use; runs it at once when called from that thread.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="func">The work.</param>
    /// <param name="owner">What it belongs to.</param>
    /// <param name="ct">Cancels the work while it waits.</param>
    /// <returns>The result.</returns>
    public Task<T> InvokeAsync<T>(Func<T> func, PdfiumWorkOwner? owner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (PdfiumThread.Current is { } current && current.Host == this)
        {
            // Re-entrant call (a work item invoking the worker): queuing would deadlock.
            return PdfiumThread.RunInline(func, ct);
        }

        if (owner?.Failure is { } failure)
        {
            return Task.FromException<T>(failure);
        }

        return ct.IsCancellationRequested ? Task.FromCanceled<T>(ct) : Queue(new PdfiumThread.WorkItem<T>(func, owner, ct));
    }

    /// <summary>Queues a fire-and-forget action (finalizers).</summary>
    /// <param name="action">The action.</param>
    /// <returns><see langword="false"/> after shutdown.</returns>
    public bool TryPost(Action action)
    {
        if (Volatile.Read(ref _thread) is null)
        {
            return false;
        }

        var task = Queue(new PdfiumThread.WorkItem<bool>(
            () =>
            {
                action();
                return true;
            },
            null,
            CancellationToken.None));
        return task.Status != TaskStatus.Faulted;
    }

    /// <summary>Gives up the call that is slow right now.</summary>
    /// <returns>Whether there was one.</returns>
    public bool StopWaiting()
        => Status.State == PdfWorkState.Slow && Volatile.Read(ref _thread) is { } thread && GiveUp(thread);

    /// <summary>The thread reports that a call takes long, or that it is over.</summary>
    /// <param name="thread">The thread.</param>
    /// <param name="slowFile">The owner of the call; <see langword="null"/> when it is over.</param>
    public void Report(PdfiumThread thread, PdfiumWorkOwner? slowFile)
    {
        lock (_gate)
        {
            if (_thread != thread || thread.IsAbandoned || (slowFile is null && _status.State != PdfWorkState.Slow))
            {
                return;
            }

            Volatile.Write(ref _slowOwner, slowFile);
            SetStatus(slowFile is null ? new PdfWorkStatus(PdfWorkState.Responding, null) : new PdfWorkStatus(PdfWorkState.Slow, slowFile.FileName));
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Leaves a call behind that does not come back: its work fails, no more work of its owner is accepted, and everything
    /// that waited goes on in another copy of the library.
    /// </summary>
    /// <param name="stuck">The thread.</param>
    /// <returns><see langword="false"/> when the call has come back in the meantime, or somebody else was faster.</returns>
    public bool GiveUp(PdfiumThread stuck)
    {
        PdfNotRespondingException failure;
        PdfiumThread.IWorkItem? running;
        lock (_gate)
        {
            if (_thread != stuck || stuck.IsAbandoned || !stuck.IsInNativeCall)
            {
                return false;
            }

            var name = stuck.CurrentOwner?.FileName;
            var file = name is null ? "The PDF" : $"“{name}”";
            failure = new PdfNotRespondingException($"{file} does not respond. It may be damaged, or made to block apps that open it.", name);
            stuck.Logger?.LogError("PDFium did not return from {Function} for {File}; the thread was given up.", stuck.CurrentFunction, name);
            (running, var waiting) = stuck.Abandon(failure);
            var next = StartThread(stuck.Logger);
            if (next is null)
            {
                // No copy is left. The thread stays as a sign of that; it takes no work.
                foreach (var item in waiting)
                {
                    item.Abort(Unavailable(name));
                }
            }
            else
            {
                _thread = next;
                foreach (var item in waiting)
                {
                    if (item.Owner?.Failure is { } reason)
                    {
                        item.Abort(reason);
                    }
                    else
                    {
                        next.TryAdd(item);
                    }
                }
            }

            Volatile.Write(ref _slowOwner, null);
            SetStatus(new PdfWorkStatus(next is null ? PdfWorkState.Unavailable : PdfWorkState.Stopped, name));
        }

        if (Options.FreezesLostThreads)
        {
            _ = Task.Run(stuck.Freeze);
        }

        // Whoever waits for the work can already read the state when it fails.
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            running?.Leave(failure);
        }

        return true;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ObjectDisposedException WorkerGone() => new(nameof(PdfiumWorker), "The PDFium worker has been shut down.");

    private static PdfNotRespondingException Unavailable(string? name)
        => new($"PDFs cannot be used until Preview Clone is started again, because {(name is null ? "a PDF" : $"“{name}”")} does not respond.", name);

    private Task<T> Queue<T>(PdfiumThread.WorkItem<T> item)
    {
        if (item.IsCompleted)
        {
            return item.Task;
        }

        // Under the gate, so that nothing overtakes the work that moves to another thread.
        lock (_gate)
        {
            if (_thread is { IsAbandoned: true, Logger: var logger } && _libraries.Any(l => !l.IsBlocked) && StartThread(logger) is { } revived)
            {
                // No copy was left, and by now a call has come back after all.
                _thread = revived;
            }

            if (_thread is not { } thread)
            {
                item.Abort(WorkerGone());
            }
            else if (thread.IsAbandoned)
            {
                item.Abort(Unavailable(thread.CurrentOwner?.FileName));
            }
            else if (!thread.TryAdd(item))
            {
                item.Abort(WorkerGone());
            }
        }

        return item.Task;
    }

    /// <summary>Starts a thread with the first copy of the library that is not blocked.</summary>
    private PdfiumThread? StartThread(ILogger? logger)
    {
        PdfiumThread? failed = null;
        foreach (var library in _libraries)
        {
            if (library.IsBlocked || !library.TryTake(Options.HandOverPatience))
            {
                continue;
            }

            var thread = new PdfiumThread(this, library, logger);
            if (thread.InitializationError is null)
            {
                failed?.ShutdownAsync();
                return thread;
            }

            // A missing or broken file: the worker says so, unless another copy works.
            failed ??= thread;
        }

        return failed;
    }

    private void SetStatus(PdfWorkStatus status)
    {
        Volatile.Write(ref _status, status);
        if (status.State == PdfWorkState.Slow)
        {
            _slow.TrySetResult();
        }
        else if (_slow.Task.IsCompleted)
        {
            Volatile.Write(ref _slow, NewSignal());
        }
    }
}
