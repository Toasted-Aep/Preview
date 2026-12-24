using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay.Serialization;

namespace PreviewClone.Overlay;

/// <summary>
/// Creates <see cref="OverlaySceneGraph"/>s for new PDF and image documents. 3D documents have no vector markup layer and
/// receive an empty <see cref="InMemoryOverlaySceneGraph"/>.
/// </summary>
public sealed class OverlaySceneGraphFactory : IOverlaySceneGraphFactory
{
    private readonly AnnotationRecordConverter _converter;

    /// <summary>Initializes the factory.</summary>
    /// <param name="converter">The annotation converter given to every scene graph (default: <see cref="AnnotationRecordConverter.Default"/>).</param>
    public OverlaySceneGraphFactory(AnnotationRecordConverter? converter = null)
    {
        _converter = converter ?? AnnotationRecordConverter.Default;
    }

    /// <inheritdoc />
    public IOverlaySceneGraph Create(DocumentKind kind)
        => kind is DocumentKind.Pdf or DocumentKind.Image ? new OverlaySceneGraph(kind, _converter) : new InMemoryOverlaySceneGraph();
}
