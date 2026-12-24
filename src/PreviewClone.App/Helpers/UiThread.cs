using Microsoft.UI.Dispatching;

namespace PreviewClone.App.Helpers;

/// <summary>Marshals work onto the UI thread (the main <see cref="DispatcherQueue"/> of the process).</summary>
internal static class UiThread
{
    private static DispatcherQueue? _queue;

    /// <summary>Gets a value indicating whether the caller runs on the UI thread.</summary>
    public static bool HasAccess => _queue?.HasThreadAccess ?? false;

    /// <summary>Gets the UI dispatcher queue.</summary>
    public static DispatcherQueue Queue => _queue ?? throw new InvalidOperationException("The UI thread has not been initialised.");

    /// <summary>Captures the UI dispatcher queue (called once at startup on the UI thread).</summary>
    /// <param name="queue">The queue.</param>
    public static void Initialize(DispatcherQueue queue) => _queue = queue ?? throw new ArgumentNullException(nameof(queue));

    /// <summary>Runs <paramref name="action"/> on the UI thread (inline when already there).</summary>
    /// <param name="action">The action.</param>
    /// <returns>A task completing when the action ran.</returns>
    public static Task RunAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_queue is null || _queue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("The UI thread is shutting down."));
        }

        return tcs.Task;
    }

    /// <summary>Evaluates <paramref name="func"/> on the UI thread.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="func">The function.</param>
    /// <returns>The result.</returns>
    public static Task<T> RunAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (_queue is null || _queue.HasThreadAccess)
        {
            return Task.FromResult(func());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(() =>
            {
                try
                {
                    tcs.SetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("The UI thread is shutting down."));
        }

        return tcs.Task;
    }

    /// <summary>Queues <paramref name="action"/> on the UI thread without waiting.</summary>
    /// <param name="action">The action.</param>
    /// <param name="priority">The dispatcher priority.</param>
    public static void Post(Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal)
        => _queue?.TryEnqueue(priority, () => Guard(action));

    /// <summary>
    /// Makes a timer that does not keep its owner. Windows holds the callback of a timer as long as the timer exists: with a callback
    /// that knows its owner, and an owner that knows its timer, neither ever goes away, and a view with a timer leaks when it closes.
    /// </summary>
    /// <typeparam name="T">The type of the owner.</typeparam>
    /// <param name="owner">What the timer is for; it has to keep the timer.</param>
    /// <param name="interval">The time between two calls.</param>
    /// <param name="isRepeating">Whether it goes on after the first call.</param>
    /// <param name="tick">What to do, on the UI thread. It must not capture the owner: make it a <see langword="static"/> lambda.</param>
    /// <returns>The timer, not started.</returns>
    public static DispatcherQueueTimer CreateTimer<T>(T owner, TimeSpan interval, bool isRepeating, Action<T> tick)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(tick);
        var known = new WeakReference<T>(owner);
        var timer = Queue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = isRepeating;
        timer.Tick += (sender, _) =>
        {
            if (known.TryGetTarget(out var target))
            {
                Guard(() => tick(target));
            }
            else
            {
                sender.Stop();
            }
        };
        return timer;
    }

    /// <summary>Gets or sets the sink for exceptions thrown by queued callbacks (they would otherwise crash the process).</summary>
    public static Action<Exception>? UnhandledCallbackException { get; set; }

    /// <summary>Runs work that nobody waits for, reporting its exception.</summary>
    /// <param name="work">The work.</param>
    public static async void Run(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            await work().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The user went on to something else.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UnhandledCallbackException?.Invoke(ex);
        }
    }

    /// <summary>Runs <paramref name="action"/>, reporting (not propagating) its exception: an exception escaping a
    /// DispatcherQueue callback is a stowed exception that terminates the process.</summary>
    /// <param name="action">The action.</param>
    public static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UnhandledCallbackException?.Invoke(ex);
        }
    }
}
