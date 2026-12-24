using Microsoft.UI.Xaml;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Overlay;

/// <summary>
/// The markup drawing seam. The App never draws annotations itself: the canvas host places <see cref="View"/> above the
/// D3D12 swap chain and forwards tool, document and viewport changes. The integrator supplies a Win2D implementation
/// over the Overlay engine (registered as <see cref="IOverlayPresenterFactory"/>); until then
/// <see cref="NullOverlayPresenter"/> is used.
/// </summary>
/// <remarks>Every member is called on the UI thread of the owning window.</remarks>
public interface IOverlayPresenter : IDisposable
{
    /// <summary>
    /// Gets the element layered above the canvas (receives pointer input while a tool is active), or
    /// <see langword="null"/> when the presenter draws nothing.
    /// </summary>
    UIElement? View { get; }

    /// <summary>
    /// Gets a value indicating whether the presenter implements the selection tools itself. When
    /// <see langword="false"/>, the canvas host provides its built-in rectangular marquee for crop.
    /// </summary>
    bool HandlesSelectionTools { get; }

    /// <summary>Gets the current selection in document coordinates, or <see langword="null"/>.</summary>
    OverlaySelection? Selection { get; }

    /// <summary>Raised when <see cref="Selection"/> changed.</summary>
    event EventHandler? SelectionChanged;

    /// <summary>Connects the presenter to its canvas host (called once, before any other member).</summary>
    /// <param name="host">The host.</param>
    void Attach(IOverlayHost host);

    /// <summary>Shows the markup of <paramref name="document"/> (or nothing).</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    void SetDocument(PreviewDocument? document);

    /// <summary>Gets or sets a value indicating whether markup can be selected and drawn. Quick Look only shows it until the user edits.</summary>
    bool IsInputEnabled { get; set; }

    /// <summary>Applies the tool and style picked in the Markup toolbar or Highlight pill.</summary>
    /// <param name="state">The tool state.</param>
    void SetToolState(MarkupToolState state);

    /// <summary>Called after the viewport, layout or canvas size changed so the presenter can re-project.</summary>
    void OnViewChanged();

    /// <summary>Deletes the selected markup objects (Delete key).</summary>
    /// <returns><see langword="true"/> when something was deleted.</returns>
    bool TryDeleteSelection();

    /// <summary>Clears the current selection.</summary>
    void ClearSelection();

    /// <summary>Scrolls nothing itself, but selects and highlights an annotation (sidebar / inspector click).</summary>
    /// <param name="annotationId">The annotation identifier.</param>
    /// <returns><see langword="true"/> when the annotation exists.</returns>
    bool RevealAnnotation(Guid annotationId);

    /// <summary>Changes an annotation's comment text (Inspector Annotations tab) as an undoable command.</summary>
    /// <param name="annotationId">The annotation identifier.</param>
    /// <param name="contents">The new text.</param>
    /// <returns><see langword="true"/> when the annotation exists and was updated.</returns>
    bool TrySetAnnotationContents(Guid annotationId, string? contents);

    /// <summary>Shows PDF search hits on the canvas (every hit tinted, the current one emphasised); empty clears them.</summary>
    /// <param name="hits">The hits.</param>
    /// <param name="current">The index of the current hit, or -1.</param>
    void SetSearchHits(IReadOnlyList<PreviewClone.Core.Abstractions.Pdf.PdfSearchHit> hits, int current) { }
}
