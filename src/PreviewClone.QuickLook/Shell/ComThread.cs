using System.Collections.Concurrent;

namespace PreviewClone.QuickLook.Shell;

/// <summary>
/// A thread for calls into other programs. They can hang, so nobody waits for them on the thread of the keyboard hook or of a window.
/// </summary>
internal sealed class ComThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="ComThread"/> class.</summary>
    /// <param name="name">The name in a debugger.</param>
    /// <param name="isSta">Whether the thread is a single-threaded apartment.</param>
    public ComThread(string name, bool isSta)
    {
        var thread = new Thread(Run) { Name = name, IsBackground = true };
        thread.SetApartmentState(isSta ? ApartmentState.STA : ApartmentState.MTA);
        thread.Start();
    }

    /// <summary>Runs something on the thread.</summary>
    /// <param name="action">The work.</param>
    /// <returns>A task for its end.</returns>
    public Task InvokeAsync(Action action) => InvokeAsync(() =>
    {
        action();
        return true;
    });

    /// <summary>Runs something on the thread.</summary>
    /// <typeparam name="T">The type of the result.</typeparam>
    /// <param name="function">The work.</param>
    /// <returns>The result; faulted with <see cref="ObjectDisposedException"/> after <see cref="Dispose"/>.</returns>
    public Task<T> InvokeAsync<T>(Func<T> function)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _work.Add(() =>
            {
                try
                {
                    result.SetResult(function());
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result.SetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            result.SetException(new ObjectDisposedException(nameof(ComThread)));
        }

        return result.Task;
    }

    /// <summary>Ends the thread after the work it has. It does not wait: a program that hangs must not hold up the end of the App.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _work.CompleteAdding();
        }
    }

    private void Run()
    {
        foreach (var action in _work.GetConsumingEnumerable())
        {
            action();
        }

        _work.Dispose();
    }
}
