using System.Collections.Concurrent;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// The dedicated native thread of one <see cref="Scene3DEngine"/> (M4-DESIGN §0, §4): every native stage handle is
/// opened, used and closed on this thread, because <c>pv3d</c> handles are thread-affine. Work items run in FIFO order;
/// a cancelled item that has not started is skipped. Calls made from the worker thread itself run inline, so nested
/// work cannot deadlock. Results complete asynchronously (continuations never run on the worker).
/// </summary>
internal sealed class UsdWorker : IDisposable
{
    private readonly BlockingCollection<WorkItem> _queue = new(new ConcurrentQueue<WorkItem>());
    private readonly Thread _thread;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="UsdWorker"/> class and starts its thread.</summary>
    /// <param name="name">The thread name.</param>
    public UsdWorker(string name = "PreviewClone USD worker")
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    /// <summary>Gets a value indicating whether the caller runs on the worker thread.</summary>
    public bool IsWorkerThread => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>Gets a value indicating whether the worker was disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Runs a function on the worker thread.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="work">The work.</param>
    /// <param name="ct">Cancellation token (checked before the work starts; passed to the work).</param>
    /// <returns>The result.</returns>
    public Task<T> InvokeAsync<T>(Func<CancellationToken, T> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsWorkerThread)
        {
            try
            {
                return Task.FromResult(work(ct));
            }
            catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var item = new WorkItem<T>(work, ct);
        try
        {
            _queue.Add(item, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(UsdWorker));
        }

        return item.Task;
    }

    /// <summary>Runs an action on the worker thread.</summary>
    /// <param name="work">The work.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes after the work.</returns>
    public Task InvokeAsync(Action<CancellationToken> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync(
            token =>
            {
                work(token);
                return true;
            },
            ct);
    }

    /// <summary>Runs a function on the worker thread and waits for it (for synchronous callers off the worker).</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="work">The work.</param>
    /// <returns>The result.</returns>
    public T Invoke<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return IsWorkerThread ? work() : InvokeAsync(_ => work()).GetAwaiter().GetResult();
    }

    /// <summary>Stops accepting work, lets queued work finish and joins the thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.CompleteAdding();
        if (!IsWorkerThread)
        {
            _thread.Join(TimeSpan.FromSeconds(30));
        }
    }

    private void Run()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            item.Execute();
        }

        _queue.Dispose();
    }

    private abstract class WorkItem
    {
        public abstract void Execute();
    }

    private sealed class WorkItem<T> : WorkItem
    {
        private const int Queued = 0;
        private const int Running = 1;
        private const int Cancelled = 2;
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<CancellationToken, T> _work;
        private readonly CancellationToken _ct;
        private readonly CancellationTokenRegistration _registration;
        private int _state;

        public WorkItem(Func<CancellationToken, T> work, CancellationToken ct)
        {
            _work = work;
            _ct = ct;

            // A queued item is cancelled at once (the caller does not wait for the queue); once it runs, it completes
            // normally so an edit that reached the native stage is never reported as cancelled.
            if (ct.CanBeCanceled)
            {
                _registration = ct.Register(static state => ((WorkItem<T>)state!).CancelQueued(), this);
            }
        }

        public Task<T> Task => _completion.Task;

        public override void Execute()
        {
            _registration.Dispose();
            if (Interlocked.CompareExchange(ref _state, Running, Queued) != Queued)
            {
                return;
            }

            if (_ct.IsCancellationRequested)
            {
                _completion.TrySetCanceled(_ct);
                return;
            }

            try
            {
                _completion.TrySetResult(_work(_ct));
            }
            catch (OperationCanceledException oce) when (_ct.IsCancellationRequested)
            {
                _completion.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
        }

        private void CancelQueued()
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Queued) == Queued)
            {
                _completion.TrySetCanceled(_ct);
            }
        }
    }
}
