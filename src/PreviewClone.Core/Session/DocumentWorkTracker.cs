using System.Runtime.CompilerServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Session;

/// <summary>
/// Knows what is running on each document, so that closing waits for it. Work that writes or replaces the document's file (Save,
/// Save As, restoring a version, renaming) runs one at a time per document (<see cref="RunExclusiveAsync"/>); other work that
/// needs the document to stay open (an export) is only counted (<see cref="BeginWork"/>). Edits are known to the document's undo
/// stack. Call from one thread (the UI thread).
/// </summary>
public sealed class DocumentWorkTracker
{
    private readonly ConditionalWeakTable<PreviewDocument, Line> _lines = [];
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="DocumentWorkTracker"/> class.</summary>
    /// <param name="timeProvider">The clock for the limits; <see cref="TimeProvider.System"/> when omitted.</param>
    public DocumentWorkTracker(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    /// <summary>Returns whether something runs on the document or waits to run: exclusive work, an export or an edit.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> while the document is in use.</returns>
    public bool IsBusy(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return !document.IsDisposed && (document.UndoStack.IsBusy || (_lines.TryGetValue(document, out var line) && line.Running > 0));
    }

    /// <summary>Runs work that writes or replaces the document's file, after all such work requested before it has ended.</summary>
    /// <typeparam name="T">The result of the work.</typeparam>
    /// <param name="document">The document.</param>
    /// <param name="work">The work. It must not request exclusive work on the same document itself.</param>
    /// <returns>The result. An exception of the work is passed on and does not stop the work that waits behind it.</returns>
    public async Task<T> RunExclusiveAsync<T>(PreviewDocument document, Func<Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(work);
        var line = _lines.GetOrCreateValue(document);
        using (line.Enter())
        {
            await line.Gate.WaitAsync().ConfigureAwait(true);
            try
            {
                return await work().ConfigureAwait(true);
            }
            finally
            {
                line.Gate.Release();
            }
        }
    }

    /// <summary>Marks the document as in use until the returned handle is disposed.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The handle.</returns>
    public IDisposable BeginWork(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _lines.GetOrCreateValue(document).Enter();
    }

    /// <summary>Waits until nothing runs on the document any more, neither work nor an edit.</summary>
    /// <param name="document">The document.</param>
    /// <param name="limit">The longest wait.</param>
    /// <returns><see langword="false"/> when something still runs after <paramref name="limit"/>.</returns>
    public async Task<bool> WhenIdleAsync(PreviewDocument document, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!IsBusy(document))
        {
            return true;
        }

        using var timer = new CancellationTokenSource(limit, _time);
        while (IsBusy(document))
        {
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = timer.Token.Register(() => ended.TrySetResult(false));
            var line = _lines.GetOrCreateValue(document);
            if (line.Running > 0)
            {
                line.Waiting.Add(ended);
            }
            else
            {
                _ = SignalWhenEditEndsAsync(document, ended);
            }

            if (!await ended.Task.ConfigureAwait(true))
            {
                line.Waiting.Remove(ended);
                return false;
            }
        }

        return true;
    }

    private static async Task SignalWhenEditEndsAsync(PreviewDocument document, TaskCompletionSource<bool> ended)
    {
        await document.UndoStack.WhenIdleAsync().ConfigureAwait(true);
        ended.TrySetResult(true);
    }

    /// <summary>What runs on one document.</summary>
    private sealed class Line
    {
        /// <summary>Gets the lock of the exclusive work.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Gets how much work runs or waits for its turn.</summary>
        public int Running { get; private set; }

        /// <summary>Gets those who wait until nothing runs any more.</summary>
        public List<TaskCompletionSource<bool>> Waiting { get; } = [];

        /// <summary>Counts one piece of work until the handle is disposed.</summary>
        /// <returns>The handle.</returns>
        public IDisposable Enter()
        {
            Running++;
            return new Handle(this);
        }

        private void Leave()
        {
            if (--Running > 0)
            {
                return;
            }

            var waiting = Waiting.ToArray();
            Waiting.Clear();
            foreach (var one in waiting)
            {
                one.TrySetResult(true);
            }
        }

        private sealed class Handle(Line line) : IDisposable
        {
            private bool _isDisposed;

            public void Dispose()
            {
                if (!_isDisposed)
                {
                    _isDisposed = true;
                    line.Leave();
                }
            }
        }
    }
}
