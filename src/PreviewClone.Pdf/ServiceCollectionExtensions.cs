using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Pdf.Commands;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Forms;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Security;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Pdf library.</summary>
public static class PreviewClonePdfServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 3 PDF engine: <see cref="PdfiumWorker"/> (singleton owning every PDFium call, also <see cref="IPdfWorkMonitor"/>),
    /// <see cref="PdfiumEngine"/> as <see cref="IPdfEngine"/> and <see cref="IDocumentEngine"/>, <see cref="IPdfStructureEditor"/>,
    /// <see cref="IPdfDocumentFactory"/>, the QPDF-backed <see cref="IPdfSecurityService"/>, the permanent
    /// <see cref="IPdfRedactionService"/> (<see cref="PdfiumRedactionService"/>, M2), the M3 AcroForm, image-object and alt-text
    /// services (<see cref="IFormFieldService"/>, <see cref="IPdfImageObjectEditor"/>, <see cref="IPdfAltTextService"/>) and the PDF batch actions
    /// (<see cref="PdfBatchActions"/> plus each parameterless action as <see cref="IBatchableAction"/>).
    /// </summary>
    /// <remarks>
    /// The engine needs an <c>IOverlaySceneGraphFactory</c>, which the Overlay layer (or a test) registers.
    /// </remarks>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewClonePdf(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<PdfiumWorker>();
        services.TryAddSingleton<IPdfWorkMonitor>(sp => sp.GetRequiredService<PdfiumWorker>());
        services.TryAddSingleton<IPdfSecurityService, QpdfSecurityService>();
        services.TryAddSingleton<PdfiumEngine>();
        services.TryAddSingleton<IPdfEngine>(sp => sp.GetRequiredService<PdfiumEngine>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentEngine, PdfiumEngine>(sp => sp.GetRequiredService<PdfiumEngine>()));
        services.TryAddSingleton<IPdfStructureEditor, PdfiumStructureEditor>();
        services.TryAddSingleton<IPdfDocumentFactory, PdfiumDocumentFactory>();
        services.TryAddSingleton<IPdfRedactionService, PdfiumRedactionService>();
        services.TryAddSingleton<IFormFieldService, PdfiumFormFieldService>();
        services.TryAddSingleton<IPdfImageObjectEditor, PdfiumImageObjectEditor>();
        services.TryAddSingleton<IPdfAltTextService, PdfiumAltTextService>();
        services.TryAddSingleton<PdfBatchActions>();
        services.AddSingleton<IBatchableAction>(sp => sp.GetRequiredService<PdfBatchActions>().RotateLeft);
        services.AddSingleton<IBatchableAction>(sp => sp.GetRequiredService<PdfBatchActions>().RotateRight);
        services.AddSingleton<IBatchableAction>(sp => sp.GetRequiredService<PdfBatchActions>().RemoveCrop);
        return services;
    }
}
