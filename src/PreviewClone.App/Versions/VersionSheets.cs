using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;

namespace PreviewClone.App.Versions;

/// <summary>Sheets of File › Revert To and the Version History browser (VISUAL-SPEC §8: top-centre sheets, Cancel + accent primary).</summary>
internal static class VersionSheets
{
    /// <summary>
    /// Asks before a restore discards unsaved changes (explicit-save documents, or Auto-Save documents whose changes could
    /// not be saved, e.g. because of staged redactions).
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="displayName">The document name.</param>
    /// <param name="versionText">When the version was taken ("Today, 14:32").</param>
    /// <returns><see langword="true"/> to restore.</returns>
    public static async Task<bool> ConfirmDiscardChangesAsync(XamlRoot root, string displayName, string versionText)
    {
        ArgumentNullException.ThrowIfNull(root);
        var dialog = new ContentDialog
        {
            Title = $"Revert “{displayName}” to the version from {versionText}?",
            Content = new TextBlock
            {
                Text = "Your unsaved changes will be lost. The file as it is now is kept in Version History (File › Revert To › Browse All Versions…).",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Revert",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }
}
