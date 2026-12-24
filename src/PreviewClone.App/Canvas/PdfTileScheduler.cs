using Microsoft.Extensions.Logging;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.App.Canvas;

/// <summary>A PDF tile to render.</summary>
/// <param name="Id">The cache identity.</param>
/// <param name="Handle">The engine handle.</param>
/// <param name="Request">The render request.</param>
public sealed record PdfTileRequest(PdfTileId Id, IPdfDocumentHandle Handle, PdfRenderRequest Request);

/// <summary>
/// Renders wanted PDF tiles asynchronously through <see cref="IPdfDocumentHandle.RenderAsync"/>, in priority order and
/// with bounded concurrency. Each <see cref="SetWanted"/> call replaces the queue and cancels in-flight renders that are
/// no longer wanted (zoom or scroll changed). Lives on the UI thread; completions are raised there.
/// </summary>
public sealed class PdfTileScheduler : IDisposable
{
    private readonly TileCache _cache;
    private readonly ILogger _logger;
    private readonly Dictionary<PdfTileId, CancellationTokenSource> _inflight = [];
    private readonly HashSet<PdfTileId> _failed = [];
    private List<PdfTileRequest> _queue = [];
    private bool _disposed;

    /// <summary>Initializes the scheduler.</summary>
    /// <param name="cache">The cache completed tiles are added to.</param>
    /// <param name="logger">The logger.</param>
    public PdfTileScheduler(TileCache cache, ILogger logger)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Raised on the UI thread after a tile was added to the cache.</summary>
    public event EventHandler? TileCompleted;

    /// <summary>Gets or sets the number of concurrent renders.</summary>
    public int MaxConcurrency { get; set; } = 2;

    /// <summary>Gets the number of renders in flight.</summary>
    public int InFlightCount => _inflight.Count;

    /// <summary>Gets the number of queued renders.</summary>
    public int QueuedCount => _queue.Count;

    /// <summary>Replaces the wanted set (highest priority first) and cancels unwanted in-flight renders.</summary>
    /// <param name="wanted">The wanted tiles.</param>
    public void SetWanted(IReadOnlyList<PdfTileRequest> wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        if (_disposed)
        {
            return;
        }

        var wantedIds = new HashSet<PdfTileId>(wanted.Select(w => w.Id));
        foreach (var (id, cts) in _inflight.ToArray())
        {
            if (!wantedIds.Contains(id))
            {
                cts.Cancel();
                _inflight.Remove(id);
            }
        }

        _queue = wanted.Where(w => !_cache.Contains(w.Id) && !_inflight.ContainsKey(w.Id) && !_failed.Contains(w.Id)).ToList();
        Pump();
    }

    /// <summary>Forgets failures so tiles are retried (after an edit or a new handle).</summary>
    public void ResetFailures() => _failed.Clear();

    /// <summary>Cancels everything.</summary>
    public void CancelAll()
    {
        foreach (var cts in _inflight.Values)
        {
            cts.Cancel();
        }

        _inflight.Clear();
        _queue.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        CancelAll();
    }

    private void Pump()
    {
        while (!_disposed && _inflight.Count < Math.Max(1, MaxConcurrency) && _queue.Count > 0)
        {
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (_cache.Contains(next.Id) || _inflight.ContainsKey(next.Id))
            {
                continue;
            }

            var cts = new CancellationTokenSource();
            _inflight[next.Id] = cts;
            _ = RenderAsync(next, cts);
        }
    }

    private async Task RenderAsync(PdfTileRequest request, CancellationTokenSource cts)
    {
        try
        {
            var buffer = await request.Handle.RenderAsync(request.Request, cts.Token);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                _cache.Add(request.Id, FrameBufferConversions.ToRenderable(buffer));
                PreviewClone.App.Services.PdfOpenTrace.TileRendered(request.Handle);
                TileCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer zoom/scroll.
        }
        catch (ObjectDisposedException)
        {
            // The document closed while rendering.
        }
        catch (Exception ex)
        {
            if (_failed.Add(request.Id))
            {
                _logger.LogWarning(ex, "Rendering PDF page {Page} (level {Level}) failed.", request.Request.PageIndex, request.Id.Level);
            }
        }
        finally
        {
            if (_inflight.TryGetValue(request.Id, out var current) && ReferenceEquals(current, cts))
            {
                _inflight.Remove(request.Id);
            }

            cts.Dispose();
            Pump();
        }
    }
}
