using System.Globalization;
using PreviewClone.App.Scene3D;
using PreviewClone.App.Versions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// 3D documents in File › Revert To and the Version History browser: after a single-file USD scene was restored in place (its
/// session read the file again), the view forgets its selection and follows the file's time range, the save-conflict notice is
/// armed again, and a short notice says that the undo history was cleared.
/// </summary>
internal sealed partial class ShellViewModel
{
    /// <summary>Raised with a short notice for the 3D canvas (a scene was restored in place and its undo history cleared).</summary>
    public event EventHandler<string>? Scene3DNotice;

    /// <summary>Finishes an in-place restore of a 3D scene (called on the UI thread after the session was reloaded).</summary>
    /// <param name="doc">The scene.</param>
    /// <param name="version">The restored version.</param>
    private void OnScene3DRestored(PreviewDocument doc, VersionInfo version)
    {
        _reportedConflicts.Remove(doc);
        Scene3DDocumentView.Existing(doc)?.OnReloadedFromDisk();
        var when = VersionText.When(version.CreatedAt, DateTimeOffset.Now, CultureInfo.CurrentCulture);
        Scene3DNotice?.Invoke(this, $"“{doc.DisplayName}” is back to the version from {when}. Its undo history was cleared.");
        Refresh3DState();
    }
}
