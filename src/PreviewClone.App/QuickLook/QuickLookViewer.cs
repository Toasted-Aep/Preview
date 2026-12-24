using Microsoft.UI.Xaml;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.QuickLook;

/// <summary>Shows one file in the Quick Look window.</summary>
internal abstract class QuickLookViewer : IDisposable
{
    /// <summary>Raised when <see cref="NaturalSize"/>, <see cref="Detail"/> or the zoom changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the element with the content.</summary>
    public abstract FrameworkElement Element { get; }

    /// <summary>Gets the size the content has by itself, in DIP; empty when it has none.</summary>
    public virtual SizeD NaturalSize => default;

    /// <summary>Gets a value indicating whether a small <see cref="NaturalSize"/> is enlarged, as for pages and scenes.</summary>
    public virtual bool CanGrow => false;

    /// <summary>Gets a value indicating whether the window has the shape of the content; text and tables scroll instead.</summary>
    public virtual bool KeepsShape => false;

    /// <summary>Gets a value indicating whether the content goes on under the title bar.</summary>
    public virtual bool ExtendsUnderTitleBar => false;

    /// <summary>Gets a value indicating whether the content can be zoomed.</summary>
    public virtual bool CanZoom => false;

    /// <summary>Gets a value indicating whether the content is shown at 100 %.</summary>
    public virtual bool IsActualSize => false;

    /// <summary>Gets a value indicating whether arrow keys belong to the content, for example in a text with a cursor.</summary>
    public virtual bool WantsArrowKeys => false;

    /// <summary>Gets a short text for automated checks: what is visible.</summary>
    public virtual string Detail => string.Empty;

    /// <summary>Gets controls of the viewer for the title bar, at the left of the others.</summary>
    public virtual IReadOnlyList<FrameworkElement> TitleBarControls => [];

    /// <summary>The window shows the viewer.</summary>
    public virtual void OnShown()
    {
    }

    /// <summary>The window is hidden, or shows another file.</summary>
    public virtual void OnHidden()
    {
    }

    /// <summary>The window went to full screen, or back.</summary>
    /// <param name="isFullScreen">Whether it covers the screen.</param>
    public virtual void OnPresentationChanged(bool isFullScreen)
    {
    }

    /// <summary>Enlarges the content.</summary>
    public virtual void ZoomIn()
    {
    }

    /// <summary>Makes the content smaller.</summary>
    public virtual void ZoomOut()
    {
    }

    /// <summary>Shows everything.</summary>
    public virtual void ZoomToFit()
    {
    }

    /// <summary>Shows the content at 100 %.</summary>
    public virtual void ZoomToActualSize()
    {
    }

    /// <summary>Copies what is selected.</summary>
    /// <returns>Whether something was copied.</returns>
    public virtual bool Copy() => false;

    /// <summary>Plays or pauses.</summary>
    /// <returns>Whether there is something to play.</returns>
    public virtual bool TogglePlay() => false;

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases what the viewer holds.</summary>
    /// <param name="disposing">Always <see langword="true"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
    }

    /// <summary>Raises <see cref="Changed"/>.</summary>
    protected void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
