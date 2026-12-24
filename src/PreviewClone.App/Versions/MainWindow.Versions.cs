using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Hosting;
using PreviewClone.App.Versions;
using PreviewClone.App.Views;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App;

/// <summary>
/// File › Revert To (Last Opened / Last Saved / Browse All Versions…) and the full-window Version History browser
/// (M3-DESIGN §8), plus the window-level Auto-Save trigger (flush on deactivate).
/// </summary>
public sealed partial class MainWindow
{
    private VersionHistoryView? _versionHistory;
    private Microsoft.UI.Xaml.Input.KeyEventHandler? _versionHistoryKeyHandler;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _versionSwitchTimer; // kept referenced: an unreferenced timer can be collected before it fires

    /// <summary>Gets a value indicating whether the Version History browser covers the window (shortcuts are suspended).</summary>
    internal bool IsVersionHistoryOpen => _versionHistory is not null;

    /// <summary>
    /// Builds the File › Revert To submenu (replaces the Milestone 1 disabled entry). Single-file USD scenes get the same entries as
    /// PDFs and images plus Previous Version (as a Copy); other 3D documents with a file only the copy.
    /// </summary>
    /// <returns>The submenu.</returns>
    private MenuFlyoutSubItem BuildRevertToMenu()
    {
        var vm = ViewModel;
        if (vm.CanRestorePreviousCopy)
        {
            var copies = new MenuFlyoutSubItem { Text = "Revert To", IsEnabled = !IsVersionHistoryOpen };
            copies.Items.Add(Item("Previous Version (as a Copy)", () => _ = vm.RestorePreviousCopyAsync()));
            return copies;
        }

        var canRevert = vm.CanRevertToVersion && !IsVersionHistoryOpen;
        var menu = new MenuFlyoutSubItem { Text = "Revert To", IsEnabled = vm.CanBrowseVersions && !IsVersionHistoryOpen };
        menu.Items.Add(Item("Last Opened", () => _ = vm.RevertToAsync(VersionMark.LastOpened), enabled: canRevert));
        menu.Items.Add(Item("Last Saved", () => _ = vm.RevertToAsync(VersionMark.LastSaved), enabled: canRevert));
        if (vm.CanWritePreviousCopy)
        {
            // 3D scenes are restored in place now; writing the previous version next to the file stays available.
            menu.Items.Add(Item("Previous Version (as a Copy)", () => _ = vm.RestorePreviousCopyAsync(), enabled: !IsVersionHistoryOpen));
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Browse All Versions…", ShowVersionHistory, enabled: vm.CanBrowseVersions && !IsVersionHistoryOpen));
        if (!menu.IsEnabled)
        {
            var reason = vm.ActiveDocument is null
                ? "Open a document to see its versions."
                : vm.ActiveDocument.FilePath is null
                    ? "Save the document first; versions are kept for files."
                    : vm.Versioning is null ? "Local versioning is not available in this build." : "Versions are kept for PDFs, images and USD files.";
            ToolTipService.SetToolTip(menu, reason);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(menu, reason);
        }

        return menu;
    }

    /// <summary>Opens the Version History browser for the active document over the whole window.</summary>
    private void ShowVersionHistory()
    {
        if (_versionHistory is not null || ViewModel.ActiveDocument is not { } document || ViewModel.Versioning is not { } versioning || !versioning.CanBrowse(document))
        {
            return;
        }

        try
        {
            var logger = _services.GetRequiredService<ILogger<VersionHistoryView>>();
            var model = new VersionHistoryViewModel(
                document,
                versioning,
                _services.GetRequiredService<EngineServices>(),
                _services.GetRequiredService<AppPaths>(),
                _services.GetService<IOverlayRasterizer>(),
                (name, wrong) => RootGrid.XamlRoot is { } root ? Sheets.PromptPasswordAsync(root, name, wrong) : Task.FromResult<string?>(null),
                logger);
            var view = new VersionHistoryView(
                model,
                version => ViewModel.RestoreVersionAsync(document, version),
                version => ViewModel.RestoreVersionCopyAsync(document, version),
                logger);
            Grid.SetRowSpan(view, Math.Max(1, RootGrid.RowDefinitions.Count));
            Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(view, 1000);
            view.DoneRequested += (_, _) => _ = CloseVersionHistoryAsync();
            _versionHistory = view;
            RootGrid.Children.Add(view);
            RootGrid.AddHandler(UIElement.KeyDownEvent, _versionHistoryKeyHandler ??= new Microsoft.UI.Xaml.Input.KeyEventHandler(OnVersionHistoryRootKeyDown), handledEventsToo: true);
            _logger.LogInformation("Version History opened for {Document}.", document.DisplayName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The Version History browser could not be opened.");
            _ = ViewModel.ShowMessageAsync("Version History couldn’t be opened.", ex.Message);
        }
    }

    /// <summary>Closes the Version History browser (Done, Esc, after a restore, or when the window closes).</summary>
    /// <returns>A task.</returns>
    private async Task CloseVersionHistoryAsync()
    {
        if (_versionHistory is not { } view)
        {
            return;
        }

        _versionHistory = null;
        if (_versionHistoryKeyHandler is not null)
        {
            RootGrid.RemoveHandler(UIElement.KeyDownEvent, _versionHistoryKeyHandler);
        }

        RootGrid.Children.Remove(view);
        try
        {
            await view.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Closing the Version History browser failed.");
        }

        _canvas?.Invalidate();
        ViewModel.NotifyCommands();
    }

    /// <summary>
    /// Keys that reach the window from outside the browser (focus left on the hidden document or toolbar when it opened):
    /// Esc closes the browser, any other key brings focus back to the timeline instead of acting on the hidden document.
    /// </summary>
    private void OnVersionHistoryRootKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (_versionHistory is not { } view || IsInside(e.OriginalSource as DependencyObject, view))
        {
            return;
        }

        e.Handled = true;
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (!view.IsBusy)
            {
                _ = CloseVersionHistoryAsync();
            }
        }
        else
        {
            view.FocusTimeline();
        }
    }

    private static bool IsInside(DependencyObject? element, DependencyObject container)
    {
        for (var current = element; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, container))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The window lost activation: Auto-Save documents with changes save now (M3-DESIGN §8).</summary>
    private void FlushAutoSaveOnDeactivate() => _ = ViewModel.FlushOnDeactivateAsync();

    /// <summary>
    /// Screenshot / test switches: <c>--save-behaviour explicit|auto</c> overrides the Default Save Behaviour for this run;
    /// <c>--versions</c> opens the Version History browser for the active document once its Last Opened version is stored.
    /// </summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplyVersionSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (switches.TryGetValue("save-behaviour", out var mode) && ViewModel.Versioning is { } versioning)
        {
            versioning.OverrideAutoSaveDefault(mode.Trim().ToLowerInvariant() switch
            {
                "auto" or "autosave" or "auto-save" => true,
                "explicit" => false,
                _ => null,
            });
            ViewModel.NotifyCommands();
        }

        if (switches.ContainsKey("versions"))
        {
            // The command-line document opens after the window: wait for it before arming the timer.
            RunGuarded(async () =>
            {
                await WaitForStartupDocumentAsync();
                ArmVersionSwitchTimer();
            }, "Version History switch");
        }
    }

    private void ArmVersionSwitchTimer()
    {
        _versionSwitchTimer = DispatcherQueue.CreateTimer();
        _versionSwitchTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _versionSwitchTimer.IsRepeating = false;
        _versionSwitchTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            _versionSwitchTimer = null;
            Helpers.UiThread.Guard(ShowVersionHistory);
        };
        _versionSwitchTimer.Start();
    }
}
