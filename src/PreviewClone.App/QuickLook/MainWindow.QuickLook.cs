using PreviewClone.App.Canvas;
using PreviewClone.Core.Session;

namespace PreviewClone.App;

/// <summary>"Open with Preview" in Quick Look: this window goes on with the same document.</summary>
public sealed partial class MainWindow
{
    /// <summary>Shows documents that Quick Look has open.</summary>
    /// <param name="group">The documents.</param>
    /// <param name="view">What was visible.</param>
    internal void Adopt(DocumentGroup group, CanvasView? view)
    {
        ViewModel.Adopt(group);
        if (view is not null)
        {
            _canvas?.RestoreView(view);
        }
    }
}
