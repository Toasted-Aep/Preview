using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;
using PreviewClone.Pdf.Commands;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.App.Services;

/// <summary>The well-known <see cref="IBatchableAction.Name"/>s the shell routes (engines register actions under them).</summary>
internal static class BatchActionNames
{
    public const string RotateLeft = "RotateLeft";
    public const string RotateRight = "RotateRight";
    public const string FlipHorizontal = "FlipHorizontal";
    public const string FlipVertical = "FlipVertical";
    public const string DeletePages = "DeletePages";
    public const string Crop = "Crop";
    public const string Resize = "Resize";
}

/// <summary>
/// Resolves batchable actions by name: engine-registered <see cref="IBatchableAction"/>s (DI) win; otherwise the
/// shell's built-in actions over Core ports (<see cref="IPdfStructureEditor"/>, <see cref="IImageTransformService"/>)
/// are used, so the commands light up as soon as either is available.
/// </summary>
internal sealed class BatchActionCatalog
{
    private readonly EngineServices _engines;
    private readonly AppPaths _paths;

    public BatchActionCatalog(EngineServices engines, AppPaths paths)
    {
        _engines = engines;
        _paths = paths;
    }

    /// <summary>Finds an action by name.</summary>
    /// <param name="name">The action name.</param>
    /// <returns>The action, or <see langword="null"/>.</returns>
    public IBatchableAction? Find(string name)
    {
        IBatchableAction? builtIn = name switch
        {
            BatchActionNames.RotateLeft => new RotateAction(_engines, -1),
            BatchActionNames.RotateRight => new RotateAction(_engines, 1),
            BatchActionNames.FlipHorizontal => new FlipAction(_engines, FlipAxis.Horizontal),
            BatchActionNames.FlipVertical => new FlipAction(_engines, FlipAxis.Vertical),
            BatchActionNames.DeletePages => new DeletePagesAction(_engines),
            _ => null,
        };

        // Engine actions use display names ("Rotate Left"); match them space- and case-insensitively. Several engines can
        // register the same action (PDF and image rotate), so each document is routed to the first engine action that
        // applies to it, falling back to the App's built-in implementation.
        var key = NormalizeName(name);
        var registered = _engines.BatchableActions.Where(a => NormalizeName(a.Name) == key).ToArray();
        var action = registered.Length == 0 ? builtIn : new DispatchingAction(registered[0].Name, registered, builtIn);
        if (action is null)
        {
            return null;
        }

        // Markup follows the edit in the same undo step: PDF items follow their pages, image items the pixels.
        Func<(int Width, int Height), (int Width, int Height), Matrix2D>? pixels = key switch
        {
            "ROTATELEFT" => (before, _) => ImagePixelTransforms.Rotate(-1, before.Width, before.Height),
            "ROTATERIGHT" => (before, _) => ImagePixelTransforms.Rotate(1, before.Width, before.Height),
            "FLIPHORIZONTAL" => (before, _) => ImagePixelTransforms.Flip(FlipAxis.Horizontal, before.Width, before.Height),
            "FLIPVERTICAL" => (before, _) => ImagePixelTransforms.Flip(FlipAxis.Vertical, before.Width, before.Height),
            _ => null,
        };
        return new OverlayFollowAction(action, pixels);
    }

    /// <summary>Gets the engine-registered actions that <see cref="Find"/> can route to (diagnostics and tests).</summary>
    /// <param name="name">The action name.</param>
    /// <returns>The registered actions whose names match.</returns>
    public IReadOnlyList<IBatchableAction> FindRegistered(string name)
    {
        var key = NormalizeName(name);
        return _engines.BatchableActions.Where(a => NormalizeName(a.Name) == key).ToArray();
    }

    private static string NormalizeName(string name)
        => string.Concat(name.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_')).ToUpperInvariant();

    /// <summary>Creates a crop action for a selection (PDF: CropBox in user-space points; image: pixel rectangle).</summary>
    /// <param name="bounds">The selection bounds in document coordinates.</param>
    /// <returns>The action.</returns>
    public IBatchableAction CreateCrop(RectD bounds)
        => new OverlayFollowAction(
            new CropAction(_engines, bounds),
            (before, _) => ImagePixelTransforms.Crop(CropAction.ImageCropRect(bounds, before.Width, before.Height)),
            clipToImage: true);

    /// <summary>Creates a resize action from an Adjust Size result computed for a reference image.</summary>
    /// <param name="result">The calculator result.</param>
    /// <param name="resample">Whether pixels are resampled (false only changes DPI).</param>
    /// <param name="referenceWidth">The pixel width of the image the result was computed for.</param>
    /// <param name="referenceHeight">The pixel height of the image the result was computed for.</param>
    /// <returns>The action (other images of a batch are scaled by the same factors, keeping their own aspect).</returns>
    public IBatchableAction CreateResize(AdjustSizeResult result, bool resample, int referenceWidth, int referenceHeight)
        => new OverlayFollowAction(
            new ResizeAction(_engines, result, resample, Math.Max(1, referenceWidth), Math.Max(1, referenceHeight)),
            (before, after) => ImagePixelTransforms.Resize(before.Width, before.Height, after.Width, after.Height));

    /// <summary>Creates a command that reorders PDF pages to <paramref name="newOrder"/> (page ids in the new order).</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="newOrder">Every page id, in the new order.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreatePdfReorder(PreviewDocument document, IReadOnlyList<Guid> newOrder)
    {
        var (editor, handle, pdf) = PdfParts(_engines, document);
        var before = pdf.PageOrder.Select(p => p.Id).ToArray();
        var after = newOrder.ToArray();
        return new OverlayFollowCommand(
            new DelegateCommand(
                "Move Pages",
                CommandCategory.Structural,
                ct => ApplyOrderAsync(after, ct),
                ct => ApplyOrderAsync(before, ct)),
            document);

        async ValueTask ApplyOrderAsync(IReadOnlyList<Guid> order, CancellationToken ct)
        {
            var current = await UiThread.RunAsync(() => pdf.PageOrder.ToArray()).ConfigureAwait(false);
            var indexOf = current.Select((p, i) => (p.Id, i)).ToDictionary(t => t.Id, t => t.i);
            var permutation = order.Select(id => indexOf[id]).ToArray();
            await editor.ReorderPagesAsync(handle, permutation, ct).ConfigureAwait(false);
            await UiThread.RunAsync(() =>
            {
                for (var target = 0; target < order.Count; target++)
                {
                    var from = pdf.IndexOfPage(order[target]);
                    if (from != target)
                    {
                        pdf.PageOrder.Move(from, target);
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Creates a command inserting pages of another PDF at <paramref name="index"/>.</summary>
    /// <param name="document">The target PDF.</param>
    /// <param name="index">The insertion index.</param>
    /// <param name="sourcePath">The PDF file to insert.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreatePdfInsertFile(PreviewDocument document, int index, string sourcePath)
    {
        var (editor, handle, pdf) = PdfParts(_engines, document);
        var inserted = new List<PdfPageRef>();
        return new OverlayFollowCommand(new DelegateCommand(
            $"Insert {Path.GetFileName(sourcePath)}",
            CommandCategory.Structural,
            async ct =>
            {
                var count = await editor.InsertPagesFromFileAsync(handle, index, sourcePath, null, null, ct).ConfigureAwait(false);
                var refs = new List<PdfPageRef>(count);
                var annotations = new List<(int Page, IReadOnlyList<AnnotationRecord> Records)>(count);
                for (var i = 0; i < count; i++)
                {
                    var geometry = await handle.GetPageGeometryAsync(index + i, ct).ConfigureAwait(false);
                    refs.Add(PdfPageRef.Create(i, geometry, null, sourcePath));
                    annotations.Add((i, await handle.GetAnnotationsAsync(index + i, ct).ConfigureAwait(false)));
                }

                await UiThread.RunAsync(() =>
                {
                    inserted.Clear();
                    for (var i = 0; i < refs.Count; i++)
                    {
                        pdf.PageOrder.Insert(Math.Min(index + i, pdf.PageOrder.Count), refs[i]);
                        inserted.Add(refs[i]);
                    }

                    // The inserted pages' own markup joins the overlay (otherwise the next save would drop it).
                    ImportAnnotations(document, annotations.Select(a => (refs[a.Page], index + a.Page, a.Records)));
                }).ConfigureAwait(false);
            },
            async ct =>
            {
                var indices = await UiThread.RunAsync(() => pdf.GetPageIndices(inserted.Select(p => p.Id))).ConfigureAwait(false);
                await editor.DeletePagesAsync(handle, indices, ct).ConfigureAwait(false);
                await UiThread.RunAsync(() =>
                {
                    foreach (var page in inserted)
                    {
                        pdf.PageOrder.Remove(page);
                    }
                }).ConfigureAwait(false);
            }),
            document);
    }

    /// <summary>Adds annotation records read from newly inserted pages to the document's overlay.</summary>
    private static void ImportAnnotations(PreviewDocument document, IEnumerable<(PdfPageRef Page, int Index, IReadOnlyList<AnnotationRecord> Records)> pages)
    {
        if (document.Overlay is not OverlaySceneGraph graph)
        {
            return;
        }

        var items = new List<(OverlayItem Item, int? Index)>();
        var ids = new HashSet<Guid>();
        foreach (var (page, index, records) in pages)
        {
            foreach (var record in records)
            {
                var item = AnnotationRecordConverter.Default.FromRecord(record with { PageIndex = index }) with { PageId = page.Id };
                if (graph.Contains(item.Id) || !ids.Add(item.Id))
                {
                    item = item.WithNewIdentity();
                    ids.Add(item.Id);
                }

                items.Add((item, null));
            }
        }

        if (items.Count > 0)
        {
            graph.InsertRange(items);
        }
    }

    /// <summary>Creates a command inserting a blank page (the size of the neighbouring page) at <paramref name="index"/>.</summary>
    /// <param name="document">The target PDF.</param>
    /// <param name="index">The insertion index.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreatePdfInsertBlank(PreviewDocument document, int index)
    {
        var (editor, handle, pdf) = PdfParts(_engines, document);
        var neighbour = pdf.PageOrder.Count == 0 ? null : pdf.PageOrder[Math.Clamp(index - 1, 0, pdf.PageOrder.Count - 1)];
        var size = neighbour is null ? PdfPageGeometry.Letter.UnrotatedSizePoints : pdf.GetEffectiveGeometry(neighbour).UnrotatedSizePoints;
        var page = PdfPageRef.Create(-1, PdfPageGeometry.FromSize(size));
        return new OverlayFollowCommand(new DelegateCommand(
            "Insert Blank Page",
            CommandCategory.Structural,
            async ct =>
            {
                await editor.InsertBlankPageAsync(handle, index, size, ct).ConfigureAwait(false);
                await UiThread.RunAsync(() => pdf.PageOrder.Insert(Math.Min(index, pdf.PageOrder.Count), page)).ConfigureAwait(false);
            },
            async ct =>
            {
                var at = await UiThread.RunAsync(() => pdf.IndexOfPage(page.Id)).ConfigureAwait(false);
                if (at >= 0)
                {
                    await editor.DeletePagesAsync(handle, [at], ct).ConfigureAwait(false);
                    await UiThread.RunAsync(() => pdf.PageOrder.Remove(page)).ConfigureAwait(false);
                }
            }),
            document);
    }

    internal static (IPdfStructureEditor Editor, IPdfDocumentHandle Handle, PdfDocState Pdf) PdfParts(EngineServices engines, PreviewDocument document)
    {
        var editor = engines.PdfStructureEditor ?? throw new NotSupportedException("Editing PDF pages requires the PDF engine.");
        var handle = engines.GetPdfHandle(document) ?? throw new NotSupportedException("The PDF has no engine handle.");
        return (editor, handle, document.GetPayload<PdfDocState>());
    }

    internal static IImageTransformService Transforms(EngineServices engines)
        => engines.ImageTransforms ?? throw new NotSupportedException("Editing images requires the image engine.");

    internal static IReadOnlyList<Guid> PagesOrAll(PdfDocState pdf, IReadOnlyList<Guid> pageIds)
        => pageIds.Count > 0 ? pageIds : pdf.PageOrder.Select(p => p.Id).ToArray();

    /// <summary>Replaces every frame of an image document (undoable through the returned command).</summary>
    internal static IDocumentCommand ReplaceFrames(string description, PreviewDocument document, Func<ImageFrameBuffer, ImageFrameBuffer> transform, (double X, double Y)? dpi = null)
    {
        var image = document.GetPayload<ImageDocState>();
        var before = image.Frames.ToArray();
        var beforeDpi = (image.DpiX, image.DpiY);
        ImageFrameBuffer[]? after = null;
        return new DelegateCommand(
            description,
            CommandCategory.Raster,
            async ct =>
            {
                after ??= await Task.Run(() => before.Select(transform).ToArray(), ct).ConfigureAwait(false);
                await UiThread.RunAsync(() => Apply(after, dpi ?? beforeDpi)).ConfigureAwait(false);
            },
            async _ => await UiThread.RunAsync(() => Apply(before, beforeDpi)).ConfigureAwait(false));

        void Apply(IReadOnlyList<ImageFrameBuffer> frames, (double X, double Y) resolution)
        {
            image.Frames.Clear();
            foreach (var frame in frames)
            {
                image.Frames.Add(frame);
            }

            image.DpiX = resolution.X;
            image.DpiY = resolution.Y;
        }
    }

    /// <summary>Replaces the geometry of the given PDF pages (undo restores the old geometry).</summary>
    internal static ValueTask SetGeometriesAsync(PdfDocState pdf, IReadOnlyDictionary<Guid, PdfPageGeometry> geometries)
        => new(UiThread.RunAsync(() =>
        {
            foreach (var (id, geometry) in geometries)
            {
                var index = pdf.IndexOfPage(id);
                if (index >= 0)
                {
                    pdf.PageOrder[index] = pdf.PageOrder[index] with { Geometry = geometry };
                    if (geometry.CropBox is { } crop)
                    {
                        pdf.CropBoxes[id] = crop;
                    }
                    else
                    {
                        pdf.CropBoxes.Remove(id);
                    }
                }
            }
        }));

    private sealed class RotateAction(EngineServices engines, int quarterTurns) : IBatchableAction
    {
        public string Name => quarterTurns < 0 ? BatchActionNames.RotateLeft : BatchActionNames.RotateRight;

        public bool AppliesTo(PreviewDocument doc) => doc.Kind is DocumentKind.Pdf or DocumentKind.Image && !doc.IsReadOnly;

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            var description = quarterTurns < 0 ? "Rotate Left" : "Rotate Right";
            if (doc.Payload is ImageDocState)
            {
                var transforms = Transforms(engines);
                return new(ReplaceFrames(description, doc, f => transforms.Rotate90(f, quarterTurns)));
            }

            var (editor, handle, pdf) = PdfParts(engines, doc);
            var ids = PagesOrAll(pdf, pageIds);
            return new(new DelegateCommand(description, CommandCategory.Structural, c => RotateAsync(quarterTurns, c), c => RotateAsync(-quarterTurns, c)));

            async ValueTask RotateAsync(int turns, CancellationToken c)
            {
                var indices = await UiThread.RunAsync(() => pdf.GetPageIndices(ids)).ConfigureAwait(false);
                await editor.RotatePagesAsync(handle, indices, turns, c).ConfigureAwait(false);
                var geometries = await UiThread.RunAsync(() => indices.ToDictionary(i => pdf.PageOrder[i].Id, i => pdf.PageOrder[i].Geometry.RotatedBy(turns))).ConfigureAwait(false);
                await SetGeometriesAsync(pdf, geometries).ConfigureAwait(false);
            }
        }
    }

    private sealed class FlipAction(EngineServices engines, FlipAxis axis) : IBatchableAction
    {
        public string Name => axis == FlipAxis.Horizontal ? BatchActionNames.FlipHorizontal : BatchActionNames.FlipVertical;

        public bool AppliesTo(PreviewDocument doc) => doc.Kind == DocumentKind.Image && !doc.IsReadOnly;

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            var transforms = Transforms(engines);
            return new(ReplaceFrames(axis == FlipAxis.Horizontal ? "Flip Horizontal" : "Flip Vertical", doc, f => transforms.Flip(f, axis)));
        }
    }

    /// <summary>
    /// Deletes PDF pages with the engine's snapshot-undo command: undo restores the original page objects, so outline
    /// entries, internal links and form fields that point at them keep working, and no copy of the deleted pages is
    /// ever written to disk.
    /// </summary>
    private sealed class DeletePagesAction(EngineServices engines) : IBatchableAction
    {
        public string Name => BatchActionNames.DeletePages;

        public bool AppliesTo(PreviewDocument doc) => doc.Kind == DocumentKind.Pdf && !doc.IsReadOnly && doc.EngineHandle is PdfiumDocumentHandle;

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            var (editor, _, pdf) = PdfParts(engines, doc);
            if (pageIds.Count == 0 || pageIds.Count >= pdf.PageCount)
            {
                return new((IDocumentCommand?)null); // A PDF keeps at least one page.
            }

            return new(new PdfDeletePagesCommand(doc, editor, pageIds, pageIds.Count == 1 ? "Delete Page" : "Delete Pages"));
        }
    }

    /// <summary>Routes each document to the first engine action that applies to it, then to the built-in fallback.</summary>
    private sealed class DispatchingAction(string name, IReadOnlyList<IBatchableAction> candidates, IBatchableAction? fallback) : IBatchableAction
    {
        public string Name => name;

        public bool AppliesTo(PreviewDocument doc) => Pick(doc) is not null;

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
            => Pick(doc) is { } action ? action.CreateCommandAsync(doc, pageIds, ct) : new((IDocumentCommand?)null);

        private IBatchableAction? Pick(PreviewDocument doc)
            => candidates.FirstOrDefault(a => a.AppliesTo(doc)) ?? (fallback is not null && fallback.AppliesTo(doc) ? fallback : null);
    }

    private sealed class CropAction(EngineServices engines, RectD bounds) : IBatchableAction
    {
        public string Name => BatchActionNames.Crop;

        public bool AppliesTo(PreviewDocument doc) => doc.Kind is DocumentKind.Pdf or DocumentKind.Image && !doc.IsReadOnly;

        /// <summary>Returns the pixel rectangle an image crop keeps (the selection rounded and clipped to the image).</summary>
        public static PixelRect ImageCropRect(RectD selection, int width, int height)
            => PixelRect.FromRectRounded(selection.Normalize()).Intersect(new PixelRect(0, 0, width, height));

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            if (doc.Payload is ImageDocState image)
            {
                var transforms = Transforms(engines);
                var rect = ImageCropRect(bounds, image.PixelWidth, image.PixelHeight);
                if (rect.Width <= 0 || rect.Height <= 0)
                {
                    return new((IDocumentCommand?)null);
                }

                return new(ReplaceFrames("Crop", doc, f => transforms.Crop(f, rect)));
            }

            var (editor, handle, pdf) = PdfParts(engines, doc);
            var ids = PagesOrAll(pdf, pageIds);
            var before = ids.Select(pdf.FindPage).OfType<PdfPageRef>().ToDictionary(p => p.Id, pdf.GetEffectiveGeometry);
            var crop = bounds.Normalize();
            var after = before.ToDictionary(p => p.Key, p => p.Value.WithCropBox(crop.Intersect(p.Value.MediaBox)));
            return new(new DelegateCommand("Crop", CommandCategory.Structural, c => ApplyAsync(after, c), c => ApplyAsync(before, c)));

            async ValueTask ApplyAsync(IReadOnlyDictionary<Guid, PdfPageGeometry> geometries, CancellationToken c)
            {
                foreach (var (id, geometry) in geometries)
                {
                    var index = await UiThread.RunAsync(() => pdf.IndexOfPage(id)).ConfigureAwait(false);
                    if (index >= 0)
                    {
                        await editor.SetCropBoxAsync(handle, [index], geometry.CropBox, c).ConfigureAwait(false);
                    }
                }

                await SetGeometriesAsync(pdf, geometries).ConfigureAwait(false);
            }
        }
    }

    private sealed class ResizeAction(EngineServices engines, AdjustSizeResult result, bool resample, int referenceWidth, int referenceHeight) : IBatchableAction
    {
        public string Name => BatchActionNames.Resize;

        public bool AppliesTo(PreviewDocument doc) => doc.Kind == DocumentKind.Image && !doc.IsReadOnly;

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            if (result.IsNoOp)
            {
                return new((IDocumentCommand?)null);
            }

            var image = doc.GetPayload<ImageDocState>();
            var dpi = (result.DpiX, result.DpiY);
            if (!resample || !result.ChangesPixels)
            {
                return new(ReplaceFrames("Change Resolution", doc, f => new ImageFrameBuffer(f.Width, f.Height, f.Stride, f.Format, f.Pixels, dpi.DpiX, dpi.DpiY, f.FrameDelay), dpi));
            }

            // In a batch every image keeps its own aspect: scale by the factors computed for the reference image.
            var (targetWidth, targetHeight) = AdjustSizeCalculator.ScaleLikeReference(result, referenceWidth, referenceHeight, Math.Max(1, image.PixelWidth), Math.Max(1, image.PixelHeight));
            var sx = (double)targetWidth / Math.Max(1, image.PixelWidth);
            var sy = (double)targetHeight / Math.Max(1, image.PixelHeight);
            var transforms = Transforms(engines);
            return new(ReplaceFrames(
                "Adjust Size",
                doc,
                f =>
                {
                    var resized = transforms.Resize(f, Math.Max(1, (int)Math.Round(f.Width * sx)), Math.Max(1, (int)Math.Round(f.Height * sy)), ResampleFilter.Lanczos);
                    return new ImageFrameBuffer(resized.Width, resized.Height, resized.Stride, resized.Format, resized.Pixels, dpi.DpiX, dpi.DpiY, f.FrameDelay);
                },
                dpi));
        }
    }
}
