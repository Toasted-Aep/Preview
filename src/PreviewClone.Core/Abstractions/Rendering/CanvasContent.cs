namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>
/// GPU-drawn canvas content (Milestone 4: a 3D viewport) that a canvas renderer draws into its offscreen FP16 canvas each
/// frame, after clearing to the backdrop and before the tile layers of the <see cref="CanvasScene"/>, so the Liquid Glass
/// pass and the present pass treat it exactly like PDF and image content. This Core interface is an opaque token: the
/// GPU recording contract is <c>PreviewClone.Rendering.ICanvasContentSource</c>, which every content accepted by Rendering's
/// renderer implements. Attach it with <see cref="ICanvasRenderer.SetContent"/>.
/// </summary>
public interface ICanvasContent
{
    /// <summary>
    /// Raised (on any thread) when the content changed and needs a new canvas frame (a new camera, a progressive sample, an
    /// animation step). The host marshals to its UI thread and calls <see cref="ICanvasRenderer.RenderFrame"/>.
    /// </summary>
    event EventHandler? RedrawRequested;
}
