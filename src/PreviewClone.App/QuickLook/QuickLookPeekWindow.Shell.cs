using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.Views;
using PreviewClone.Core.QuickLook;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace PreviewClone.App.QuickLook;

/// <summary>What the documents ask of a window: questions, pickers, and sharing.</summary>
internal sealed partial class QuickLookPeekWindow : IShellHost
{
    private DataTransferManager? _shareManager;

    /// <inheritdoc />
    XamlRoot? IShellHost.XamlRoot => _root.XamlRoot;

    /// <inheritdoc />
    ICanvasNavigator? IShellHost.Canvas => _documents?.Canvas;

    /// <inheritdoc />
    IOverlayPresenter? IShellHost.OverlayPresenter => _documents?.Presenter;

    /// <inheritdoc />
    public Task<string?> PromptPasswordAsync(string fileName, bool wasIncorrect) => AskAsync(root => Sheets.PromptPasswordAsync(root, fileName, wasIncorrect));

    /// <inheritdoc />
    public Task<bool> ConfirmAlphaConversionAsync(string reason) => AskAsync(root => Sheets.ConfirmAlphaConversionAsync(root, reason));

    /// <inheritdoc />
    public Task ShowMessageAsync(string title, string message) => AskAsync(async root =>
    {
        await Sheets.ShowMessageAsync(root, title, message);
        return true;
    });

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> PickFilesToOpenAsync(IReadOnlyList<string> extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        foreach (var extension in extensions.Count == 0 ? ["*"] : extensions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            picker.FileTypeFilter.Add(extension);
        }

        return await picker.PickSingleFileAsync() is { Path.Length: > 0 } file ? [file.Path] : [];
    }

    /// <inheritdoc />
    public Task<string?> PickSavePathAsync(string suggestedName, string extension, string typeLabel) => AskAsync(async _ =>
    {
        if (_testSavePath is { } path)
        {
            return path; // automated checks never open the picker
        }

        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestedName };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        picker.FileTypeChoices.Add(string.IsNullOrWhiteSpace(typeLabel) ? extension : typeLabel, [extension]);
        return (await picker.PickSaveFileAsync())?.Path;
    });

    /// <inheritdoc />
    public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public void ShowExported(string name, IReadOnlyList<string> files)
    {
    }

    /// <inheritdoc />
    public void FocusSearch()
    {
    }

    /// <inheritdoc />
    public void ToggleInspector()
    {
    }

    /// <inheritdoc />
    public void ShowSettings()
    {
    }

    /// <inheritdoc />
    public void StartSlideshow()
    {
    }

    /// <inheritdoc />
    public void ToggleAdjustColor()
    {
    }

    /// <inheritdoc />
    public void ShowShare()
    {
        if (CurrentPath is not { } shared)
        {
            return;
        }

        try
        {
            if (_shareManager is null)
            {
                _shareManager = ShareInterop.GetForWindow(Hwnd);
                _shareManager.DataRequested += OnShareDataRequested;
            }

            _sharedPath = shared;
            TakeKeyboard(); // Windows shows the sheet only for the window in front
            ShareInterop.ShowShareUIForWindow(Hwnd);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Showing the share sheet failed.");
            EndSharing();
        }
    }

    /// <summary>Gets a value indicating whether the share sheet of Windows is open. It is a window of another program.</summary>
    internal bool IsSharing => _sharedPath is not null;

    /// <summary>The user came back from the share sheet.</summary>
    internal void EndSharing() => _sharedPath = null;

    private string? _sharedPath;

    private async void OnShareDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        if ((_sharedPath ?? CurrentPath) is not { } path)
        {
            args.Request.FailWithDisplayText("There is nothing to share.");
            return;
        }

        var deferral = args.Request.GetDeferral();
        try
        {
            args.Request.Data.Properties.Title = Path.GetFileName(path);
            IStorageItem item = Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path);
            args.Request.Data.SetStorageItems([item]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The file cannot be shared.");
            args.Request.FailWithDisplayText("This file cannot be shared.");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>Asks the user something. Until it is answered the window has the keyboard, and no key changes the file.</summary>
    /// <returns>The answer, or the default when the window was closed: then nobody can answer.</returns>
    private async Task<T> AskAsync<T>(Func<XamlRoot, Task<T>> ask)
    {
        if (IsOpen && !AppWindow.IsVisible)
        {
            Reveal(await _content.EstimateSizeAsync(CurrentPath ?? string.Empty, _kind), canGrow: true, keepsShape: true);
        }

        if (!IsOpen)
        {
            return default!;
        }

        var wasAsking = _isAsking; // saving asks for a name while it is itself a question that is not answered yet
        _isAsking = true;
        ReportState();
        TakeKeyboard();
        try
        {
            return _root.XamlRoot is { } root ? await ask(root) : default!;
        }
        finally
        {
            _isAsking = wasAsking;
            _slideshow.OnItemShown(Now);
            ReportState();
        }
    }

    private bool _isAsking;
    private string? _testSavePath;

    /// <summary>Turns the picture or the video and saves it at once.</summary>
    private async Task RotateAsync(bool right)
    {
        if (!IsOpen || IsHeld || _isLoading || CurrentPath is not { } path || await IsOpenElsewhereAsync(path))
        {
            return;
        }

        SetBusy(true);
        try
        {
            if (_kind == QuickLookKind.Image && ReferenceEquals(_viewer, _documents))
            {
                await RotatePictureAsync(_documents!, right);
            }
            else if (_viewer is Viewers.MediaViewer media)
            {
                await RotateVideoAsync(media, right);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RotatePictureAsync(Viewers.DocumentViewer documents, bool right)
    {
        if (documents.HasFileChanged())
        {
            await ReloadAsync(); // turns what another program saved, and not the picture from before
            if (!ReferenceEquals(_viewer, documents))
            {
                return;
            }
        }

        documents.StopAnimation();
        if (!await ViewModel.RotateAndSaveAsync(right))
        {
            await ReloadAsync(); // the user did not want it written; the picture shows the file again
            return;
        }

        documents.RememberFile();
        if (IsOpen)
        {
            Reveal(documents.NaturalSize, documents.CanGrow, documents.KeepsShape);
            documents.OnShown();
        }
    }

    private async Task RotateVideoAsync(Viewers.MediaViewer media, bool right)
    {
        try
        {
            await media.RotateAsync(right);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning(ex, "The video could not be turned.");
            await ShowMessageAsync("The video could not be turned", ex is UnauthorizedAccessException ? "You have no permission to change this file." : ex.Message);
        }

        if (IsOpen && ReferenceEquals(_viewer, media))
        {
            Reveal(media.NaturalSize, media.CanGrow, media.KeepsShape);
        }
    }

    /// <summary>Two windows that change the same file would save over each other. Offers to go to the other one.</summary>
    private async Task<bool> IsOpenElsewhereAsync(string path)
    {
        if (!_owner.IsOpenInPreview(path))
        {
            return false;
        }

        if (await AskAsync(root => Sheets.ConfirmAsync(root, $"“{_title.Text}” is open in a Preview window", "Change it there, so that the two do not save over each other.", "Show Window", "Cancel")))
        {
            Hide();
            _owner.OpenInPreview(path);
        }

        return true;
    }
}
