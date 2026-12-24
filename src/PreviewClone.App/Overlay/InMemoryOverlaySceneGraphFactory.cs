using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Fallback <see cref="IOverlaySceneGraphFactory"/> registered by the App (TryAdd) until the Overlay engine registers its
/// own: creates Core's <see cref="InMemoryOverlaySceneGraph"/> so engines that need a factory can be resolved.
/// </summary>
public sealed class InMemoryOverlaySceneGraphFactory : IOverlaySceneGraphFactory
{
    /// <inheritdoc />
    public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
}
