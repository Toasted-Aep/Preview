using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Services;
using PreviewClone.Core.Documents;

namespace PreviewClone.App;

/// <summary>
/// Status bars of long 3D work: "Opening …" with Cancel while a file is checked and read, and "… was exported" with Share and
/// Show in Folder after an export (M4-DESIGN §9). Sharing a scene whose changes are not in its file asks first.
/// </summary>
public sealed partial class MainWindow
{
    private const int MaxSharedFiles = 100;
    private static readonly TimeSpan OpeningDelay = TimeSpan.FromMilliseconds(600);

    private InfoBar? _openingBar;
    private InfoBar? _exportedBar;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _openingTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _exportedTimer;
    private IReadOnlyList<string>? _shareFiles;

    /// <inheritdoc />
    void IShellHost.ShowExported(string name, IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            return;
        }

        _exportedBar ??= AddStatusBar();
        _exportedBar.Severity = InfoBarSeverity.Success;
        _exportedBar.IsClosable = true;
        _exportedBar.Message = files.Count == 1 ? $"“{name}” was exported." : $"{files.Count} files were exported to “{Path.GetFileName(Path.GetDirectoryName(files[0]))}”.";
        var share = new Button { Content = "Share…", IsEnabled = files.Count <= MaxSharedFiles && files.All(File.Exists) };
        share.Click += (_, _) => ShowShareUi(files);
        var show = new Button { Content = "Show in Folder" };
        show.Click += (_, _) => ShowInFolder(files[0]);
        _exportedBar.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12), Children = { share, show } };
        _exportedBar.IsOpen = true;
        _exportedTimer ??= DispatcherQueue.CreateTimer();
        _exportedTimer.Stop();
        _exportedTimer.Interval = TimeSpan.FromSeconds(12);
        _exportedTimer.IsRepeating = false;
        _exportedTimer.Tick -= OnExportedTimerTick;
        _exportedTimer.Tick += OnExportedTimerTick;
        _exportedTimer.Start();
    }

    /// <inheritdoc />
    void IShellHost.ShowShare() => _ = ShareActiveDocumentAsync();

    private async Task ShareActiveDocumentAsync()
    {
        try
        {
            if (ViewModel.ActiveDocument is { Kind: DocumentKind.Scene3D } document
                && (document.IsDirty || ViewModel.Scene3DView?.Session.IsForked == true)
                && RootGrid.XamlRoot is { } root)
            {
                switch (await Views.Sheets.ConfirmShareUnsavedSceneAsync(root, document.DisplayName))
                {
                    case true when ReferenceEquals(document, ViewModel.ActiveDocument):
                        await ViewModel.Export3DAsync("usd"); // its result bar offers Share
                        return;
                    case null:
                        return;
                }

                if (!ReferenceEquals(document, ViewModel.ActiveDocument))
                {
                    return; // The answer was about a scene that is not on screen any more; another file must not be sent.
                }
            }

            ShowShareUi(null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Sharing failed.");
        }
    }

    /// <summary>Shows the Windows share sheet.</summary>
    /// <param name="files">The files to share, or <see langword="null"/> for the active document's file.</param>
    private void ShowShareUi(IReadOnlyList<string>? files)
    {
        try
        {
            _shareFiles = files;
            if (_shareManager is null)
            {
                _shareManager = Interop.ShareInterop.GetForWindow(Hwnd);
                _shareManager.DataRequested += OnShareDataRequested;
            }

            Interop.ShareInterop.ShowShareUIForWindow(Hwnd);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Showing the share sheet failed.");
        }
    }

    private void ShowInFolder(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Showing {Path} in Explorer failed.", path);
        }
    }

    /// <summary>Shows or hides the "Opening …" bar; files that open quickly never show it.</summary>
    private void UpdateOpeningStatus()
    {
        _openingTimer?.Stop();
        if (ViewModel.OpeningFileName is null)
        {
            if (_openingBar is not null)
            {
                _openingBar.IsOpen = false;
            }

            return;
        }

        if (_openingTimer is null)
        {
            _openingTimer = DispatcherQueue.CreateTimer();
            _openingTimer.Interval = OpeningDelay;
            _openingTimer.IsRepeating = false;
            _openingTimer.Tick += (_, _) => Helpers.UiThread.Guard(ShowOpeningBar);
        }

        _openingTimer.Start();
    }

    private void ShowOpeningBar()
    {
        if (ViewModel.OpeningFileName is not { } name)
        {
            return;
        }

        if (_openingBar is null)
        {
            _openingBar = AddStatusBar();
            _openingBar.IsClosable = false;
            var progress = new ProgressBar { IsIndeterminate = true, Margin = new Thickness(0, 0, 0, 12), MinWidth = 260 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(progress, "Opening");
            _openingBar.Content = progress;
            var cancel = new Button { Content = "Cancel" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cancel, "Cancel opening");
            cancel.Click += (_, _) =>
            {
                cancel.IsEnabled = false;
                ViewModel.CancelOpening();
            };
            _openingBar.ActionButton = cancel;
        }

        if (_openingBar.ActionButton is { } button)
        {
            button.IsEnabled = true;
        }

        _openingBar.Message = $"Opening “{name}”…";
        _openingBar.IsOpen = true;
    }

    private InfoBar AddStatusBar()
    {
        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            IsOpen = false,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 16, 72),
        };
        CanvasArea.Children.Insert(CanvasArea.Children.IndexOf(CanvasErrorBar), bar);
        return bar;
    }

    private void OnExportedTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_exportedBar is not null)
        {
            _exportedBar.IsOpen = false;
        }
    }
}
