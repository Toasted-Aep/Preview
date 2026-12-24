using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Hosting;

/// <summary>
/// The single place where the shell looks up engine ports that may not be registered yet (engines are wired by the
/// integrator). Every getter resolves lazily from DI and returns <see langword="null"/> (or an empty list) when the
/// port is absent, so UI entry points can dim themselves instead of failing.
/// </summary>
public sealed class EngineServices
{
    private readonly IServiceProvider _services;

    /// <summary>Initializes the facade.</summary>
    /// <param name="services">The root service provider.</param>
    public EngineServices(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>Gets the canvas renderer factory (Rendering), or <see langword="null"/>.</summary>
    public ICanvasRendererFactory? CanvasRendererFactory => _services.GetService<ICanvasRendererFactory>();

    /// <summary>Gets the shared GPU device provider (Rendering), or <see langword="null"/>.</summary>
    public IGpuDeviceProvider? GpuDeviceProvider => _services.GetService<IGpuDeviceProvider>();

    /// <summary>Gets the engine registry (always registered by the App).</summary>
    public IDocumentEngineRegistry EngineRegistry => _services.GetRequiredService<IDocumentEngineRegistry>();

    /// <summary>Gets the PDF page-tree editor (Pdf), or <see langword="null"/>.</summary>
    public IPdfStructureEditor? PdfStructureEditor => _services.GetService<IPdfStructureEditor>();

    /// <summary>Gets the PDF security service (Pdf), or <see langword="null"/>.</summary>
    public IPdfSecurityService? PdfSecurityService => _services.GetService<IPdfSecurityService>();

    /// <summary>Gets what tells whether the PDF engine responds (Pdf), or <see langword="null"/>.</summary>
    public IPdfWorkMonitor? PdfWorkMonitor => _services.GetService<IPdfWorkMonitor>();

    /// <summary>Gets the PDF document factory (Pdf), or <see langword="null"/>.</summary>
    public IPdfDocumentFactory? PdfDocumentFactory => _services.GetService<IPdfDocumentFactory>();

    /// <summary>Gets the image codec registry (Imaging), or <see langword="null"/>.</summary>
    public IImageCodecRegistry? CodecRegistry => _services.GetService<IImageCodecRegistry>();

    /// <summary>Gets the image transform service (Imaging), or <see langword="null"/>.</summary>
    public IImageTransformService? ImageTransforms => _services.GetService<IImageTransformService>();

    /// <summary>Gets the image engine's edit service (erase selection with the alpha guardrail, convert to PNG), when installed.</summary>
    public PreviewClone.Imaging.Commands.ImageEditService? ImageEdits => _services.GetService<PreviewClone.Imaging.Commands.ImageEditService>();

    /// <summary>Gets the export service (Export), or <see langword="null"/>.</summary>
    public IExportService? ExportService => _services.GetService<IExportService>();

    /// <summary>Gets the document persistence service, or <see langword="null"/>.</summary>
    public IDocumentPersistenceService? PersistenceService => _services.GetService<IDocumentPersistenceService>();

    /// <summary>Gets the HDR display query service (Milestone 2), or <see langword="null"/>.</summary>
    public IHdrDisplayService? HdrDisplayService => _services.GetService<IHdrDisplayService>();

    /// <summary>Gets the Adjust Color processor (GPU with CPU fallback), or <see langword="null"/>.</summary>
    public IImageAdjustmentProcessor? ImageAdjustmentProcessor => _services.GetService<IImageAdjustmentProcessor>();

    /// <summary>Gets the permanent PDF redaction service (Milestone 2), or <see langword="null"/>.</summary>
    public IPdfRedactionService? PdfRedactionService => _services.GetService<IPdfRedactionService>();

    /// <summary>Gets the metadata service (Metadata), or <see langword="null"/>.</summary>
    public IMetadataService? MetadataService => _services.GetService<IMetadataService>();

    /// <summary>Gets the Windows Search keyword service (Metadata), or <see langword="null"/>.</summary>
    public IWindowsSearchKeywordService? SearchKeywordService => _services.GetService<IWindowsSearchKeywordService>();

    /// <summary>Gets the overlay scene-graph factory (Overlay), or <see langword="null"/>.</summary>
    public IOverlaySceneGraphFactory? OverlayFactory => _services.GetService<IOverlaySceneGraphFactory>();

    /// <summary>Gets the 3D scene engine (Milestone 4), or <see langword="null"/> when it is not registered.</summary>
    public PreviewClone.Core.Abstractions.Scene3D.IScene3DEngine? Scene3DEngine => _services.GetService<PreviewClone.Core.Abstractions.Scene3D.IScene3DEngine>();

    /// <summary>Gets the 3D viewport renderer factory (Milestone 4), or <see langword="null"/> when it is not registered.</summary>
    public PreviewClone.Core.Abstractions.Scene3D.IScene3DRendererFactory? Scene3DRendererFactory => _services.GetService<PreviewClone.Core.Abstractions.Scene3D.IScene3DRendererFactory>();

    /// <summary>Gets the 3D export service (USD, image, sequence, movie, PDF, spatial photo), or <see langword="null"/>.</summary>
    public PreviewClone.Core.Abstractions.Scene3D.IScene3DExportService? Scene3DExportService => _services.GetService<PreviewClone.Core.Abstractions.Scene3D.IScene3DExportService>();

    /// <summary>Gets the alpha guardrail (Core default unless an engine overrides it).</summary>
    public IAlphaGuardrail AlphaGuardrail => _services.GetRequiredService<IAlphaGuardrail>();

    /// <summary>Gets every registered inspector section provider (Metadata).</summary>
    public IReadOnlyList<IInspectorSectionProvider> InspectorProviders => _services.GetServices<IInspectorSectionProvider>().ToArray();

    /// <summary>Gets every registered batchable action (engines), in registration order.</summary>
    public IReadOnlyList<IBatchableAction> BatchableActions => _services.GetServices<IBatchableAction>().ToArray();

    /// <summary>Gets the registered document engines.</summary>
    public IReadOnlyList<IDocumentEngine> Engines => EngineRegistry.Engines;

    /// <summary>Gets the PDF engine, or <see langword="null"/> when none is registered.</summary>
    public IPdfEngine? PdfEngine => Engines.OfType<IPdfEngine>().FirstOrDefault() ?? _services.GetService<IPdfEngine>();

    /// <summary>Gets the first engine that opens <paramref name="kind"/> documents, or <see langword="null"/>.</summary>
    /// <param name="kind">The document kind.</param>
    /// <returns>The engine.</returns>
    public IDocumentEngine? GetEngine(DocumentKind kind) => Engines.FirstOrDefault(e => e.Kind == kind);

    /// <summary>
    /// Returns the PDF engine handle of <paramref name="document"/> (through <see cref="IPdfEngine.GetHandle"/>, falling
    /// back to <see cref="PreviewDocument.EngineHandle"/>), or <see langword="null"/> when it has none.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The handle.</returns>
    public IPdfDocumentHandle? GetPdfHandle(PreviewDocument? document)
    {
        if (document is null || document.Kind != DocumentKind.Pdf || document.IsDisposed)
        {
            return null;
        }

        if (PdfEngine is { } engine)
        {
            try
            {
                return engine.GetHandle(document);
            }
            catch (ArgumentException)
            {
                // Opened by another engine: fall through to the handle stored on the document.
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        return document.EngineHandle as IPdfDocumentHandle;
    }
}
