using PreviewClone.App.Helpers;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Model;

namespace PreviewClone.App.Services;

/// <summary>Keeps PDF overlay items tied to their pages (<see cref="OverlayItem.PageId"/>) as the page order changes.</summary>
internal static class OverlayPageTracking
{
    /// <summary>
    /// Makes the document's overlay resolve page identities through the document's <em>current</em> payload (so a Revert
    /// that replaces the payload is followed) and stamps <see cref="OverlayItem.PageId"/> on items that lack one (items
    /// imported from the file at open). Idempotent and cheap; call before any structural change.
    /// </summary>
    /// <param name="document">The document.</param>
    public static void Attach(PreviewDocument document)
    {
        if (document.Overlay is not OverlaySceneGraph graph || document.Payload is not PdfDocState)
        {
            return;
        }

        graph.PageIdResolver = index => document.Payload is PdfDocState pdf && index >= 0 && index < pdf.PageOrder.Count ? pdf.PageOrder[index].Id : null;
        var resolver = graph.PageIdResolver;
        var missing = new List<OverlayItem>();
        foreach (var item in graph.Items)
        {
            if (item.PageId is null && resolver(item.PageIndex) is { } pageId)
            {
                missing.Add(item with { PageId = pageId });
            }
        }

        if (missing.Count > 0)
        {
            graph.ReplaceRange(missing);
        }
    }

    /// <summary>Re-resolves every item's page index from its page identity and removes items whose page is gone.</summary>
    /// <param name="document">The PDF document.</param>
    public static void Sync(PreviewDocument document)
    {
        if (document.Overlay is not OverlaySceneGraph graph || document.Payload is not PdfDocState pdf)
        {
            return;
        }

        var orphans = graph.SyncPageIndices(id => pdf.IndexOfPage(id) is var index and >= 0 ? index : null);
        if (orphans.Count > 0)
        {
            graph.RemoveRange(orphans);
        }
    }
}

/// <summary>
/// Wraps a page or pixel geometry command so the document's vector markup follows it in the same undo step: PDF items
/// follow their pages through reorder, insert and delete (items on deleted pages are removed); image items are mapped
/// through the same pixel transform as the raster of their own frame (rotate, flip, crop, resize). Undo restores the overlay
/// exactly.
/// </summary>
internal sealed class OverlayFollowCommand : IDocumentCommand
{
    private readonly IDocumentCommand _inner;
    private readonly PreviewDocument _document;
    private readonly Func<(int Width, int Height), (int Width, int Height), Matrix2D>? _pixelTransform;
    private readonly bool _clipToImage;
    private OverlayItem[]? _before;

    /// <summary>Initializes a new instance of the <see cref="OverlayFollowCommand"/> class.</summary>
    /// <param name="inner">The geometry command.</param>
    /// <param name="document">The document.</param>
    /// <param name="pixelTransform">For images: maps (size before, size after) to the pixel transform; <see langword="null"/> when pixels do not move.</param>
    /// <param name="clipToImage">Whether image items that end up entirely outside the new pixel bounds are removed (crop).</param>
    public OverlayFollowCommand(IDocumentCommand inner, PreviewDocument document, Func<(int Width, int Height), (int Width, int Height), Matrix2D>? pixelTransform = null, bool clipToImage = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _pixelTransform = pixelTransform;
        _clipToImage = clipToImage;
    }

    /// <inheritdoc />
    public string Description => _inner.Description;

    /// <inheritdoc />
    public CommandCategory Category => _inner.Category;

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(CancellationToken ct)
    {
        if (_document.Overlay is not OverlaySceneGraph graph)
        {
            await _inner.ExecuteAsync(ct).ConfigureAwait(true);
            return;
        }

        (int Width, int Height)[] sizesBefore = [];
        await UiThread.RunAsync(() =>
        {
            OverlayPageTracking.Attach(_document);
            _before = [.. graph.Items];
            sizesBefore = FrameSizes();
        }).ConfigureAwait(true);

        await _inner.ExecuteAsync(ct).ConfigureAwait(true);

        await UiThread.RunAsync(() =>
        {
            if (_document.Payload is PdfDocState)
            {
                OverlayPageTracking.Sync(_document);
            }
            else if (_pixelTransform is not null && graph.Count > 0 && sizesBefore.Length > 0)
            {
                // Each item follows the pixels of its own frame (per-frame markup; TIFF pages may differ in size).
                var sizesAfter = FrameSizes();
                var frames = Math.Min(sizesBefore.Length, sizesAfter.Length);
                var matrices = new Dictionary<int, Matrix2D>();
                var moved = new List<OverlayItem>();
                var outside = new List<Guid>();
                foreach (var item in graph.Items)
                {
                    var frame = item.PageIndex;
                    if (frame < 0 || frame >= frames || sizesBefore[frame].Width <= 0)
                    {
                        continue;
                    }

                    if (!matrices.TryGetValue(frame, out var matrix))
                    {
                        matrices[frame] = matrix = _pixelTransform(sizesBefore[frame], sizesAfter[frame]);
                    }

                    var transformed = item.Transform(matrix);
                    var bounds = new RectD(0, 0, sizesAfter[frame].Width, sizesAfter[frame].Height);
                    if (_clipToImage && !transformed.Bounds.Normalize().IntersectsWith(bounds))
                    {
                        outside.Add(item.Id);
                    }
                    else
                    {
                        moved.Add(transformed);
                    }
                }

                if (moved.Count > 0)
                {
                    graph.ReplaceRange(moved);
                }

                if (outside.Count > 0)
                {
                    graph.RemoveRange(outside);
                }
            }
        }).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async ValueTask UndoAsync(CancellationToken ct)
    {
        await _inner.UndoAsync(ct).ConfigureAwait(true);
        if (_before is { } before && _document.Overlay is OverlaySceneGraph graph)
        {
            // Commands undo in stack order, so the overlay is exactly as this command left it: restore the snapshot.
            await UiThread.RunAsync(() =>
            {
                graph.Load(before);
                OverlayPageTracking.Sync(_document);
            }).ConfigureAwait(true);
        }
    }

    private (int Width, int Height)[] FrameSizes()
        => _document.Payload is ImageDocState image ? image.Frames.Select(f => (f.Width, f.Height)).ToArray() : [];
}

/// <summary>Wraps a batchable action so every command it creates is an <see cref="OverlayFollowCommand"/>.</summary>
internal sealed class OverlayFollowAction : IBatchableAction
{
    private readonly IBatchableAction _inner;
    private readonly Func<(int Width, int Height), (int Width, int Height), Matrix2D>? _pixelTransform;
    private readonly bool _clipToImage;

    /// <summary>Initializes a new instance of the <see cref="OverlayFollowAction"/> class.</summary>
    /// <param name="inner">The action.</param>
    /// <param name="pixelTransform">The image pixel transform (see <see cref="OverlayFollowCommand"/>).</param>
    /// <param name="clipToImage">Whether image items outside the new bounds are removed.</param>
    public OverlayFollowAction(IBatchableAction inner, Func<(int Width, int Height), (int Width, int Height), Matrix2D>? pixelTransform = null, bool clipToImage = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _pixelTransform = pixelTransform;
        _clipToImage = clipToImage;
    }

    /// <inheritdoc />
    public string Name => _inner.Name;

    /// <inheritdoc />
    public bool AppliesTo(PreviewDocument doc) => _inner.AppliesTo(doc);

    /// <inheritdoc />
    public async ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
    {
        var command = await _inner.CreateCommandAsync(doc, pageIds, ct).ConfigureAwait(true);
        return command is null ? null : new OverlayFollowCommand(command, doc, _pixelTransform, _clipToImage);
    }
}
