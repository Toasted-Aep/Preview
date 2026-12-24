using Microsoft.UI.Xaml;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Overlay;

/// <summary>
/// The overlay presenter used until the integrator registers a real one: draws nothing, owns no selection and lets the
/// canvas host provide its built-in rectangular marquee.
/// </summary>
public sealed class NullOverlayPresenter : IOverlayPresenter
{
    /// <inheritdoc />
    public event EventHandler? SelectionChanged
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public UIElement? View => null;

    /// <inheritdoc />
    public bool HandlesSelectionTools => false;

    /// <inheritdoc />
    public OverlaySelection? Selection => null;

    /// <inheritdoc />
    public void Attach(IOverlayHost host) => ArgumentNullException.ThrowIfNull(host);

    /// <inheritdoc />
    public void SetDocument(PreviewDocument? document)
    {
    }

    /// <inheritdoc />
    public bool IsInputEnabled { get; set; } = true;

    /// <inheritdoc />
    public void SetToolState(MarkupToolState state) => ArgumentNullException.ThrowIfNull(state);

    /// <inheritdoc />
    public void OnViewChanged()
    {
    }

    /// <inheritdoc />
    public bool TryDeleteSelection() => false;

    /// <inheritdoc />
    public void ClearSelection()
    {
    }

    /// <inheritdoc />
    public bool RevealAnnotation(Guid annotationId) => false;

    /// <inheritdoc />
    public bool TrySetAnnotationContents(Guid annotationId, string? contents) => false;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
