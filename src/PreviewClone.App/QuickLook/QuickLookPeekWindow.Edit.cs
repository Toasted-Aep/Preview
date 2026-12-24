using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Overlay;
using PreviewClone.App.QuickLook.Viewers;
using PreviewClone.App.Signatures;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using PreviewClone.Overlay.Interaction;
using Windows.System;
using GlassCapsuleKind = PreviewClone.Core.Abstractions.Rendering.GlassCapsuleKind;

namespace PreviewClone.App.QuickLook;

/// <summary>Markup and trimming inside the Quick Look window.</summary>
internal sealed partial class QuickLookPeekWindow
{
    private readonly Grid _editBar = new() { Height = TitleBarHeight, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(8, 0, 8, 0), ColumnSpacing = 8, Visibility = Visibility.Collapsed };
    private Action? _cancelEdit;
    private Action? _finishEdit;
    private string _testAnswer = string.Empty;
    private TrimAnswer? _testTrimAnswer;

    /// <summary>Makes a button with a text for a bar.</summary>
    private static Button TextButton(string text, Action click, bool isAccent = false)
    {
        var button = IconButton(new TextBlock { Text = text, FontSize = 13, Margin = new Thickness(14, 0, 14, 0), FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal }, text, click);
        button.Width = double.NaN;
        return button;
    }

    /// <summary>Shows a bar with Cancel and Done instead of the title bar.</summary>
    private void ShowEditBar(FrameworkElement left, FrameworkElement centre, FrameworkElement? right, Action cancel, Action finish)
    {
        (_cancelEdit, _finishEdit) = (cancel, finish);
        _editBar.Children.Clear();
        _editBar.ColumnDefinitions.Clear();
        var done = Capsule(TextButton("Done", finish, isAccent: true));
        done.IsAccentFilled = true;
        FrameworkElement[] columns = [left, centre, right ?? new Border(), done];
        for (var i = 0; i < columns.Length; i++)
        {
            _editBar.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(columns[i], i);
            _editBar.Children.Add(columns[i]);
        }

        if (!_root.Children.Contains(_editBar))
        {
            _root.Children.Add(_editBar);
        }

        _editBar.Visibility = Visibility.Visible;
        SetEditing(true);
        TakeKeyboard();
    }

    private void HideEditBar()
    {
        _editBar.Visibility = Visibility.Collapsed;
        _editBar.Children.Clear();
        (_cancelEdit, _finishEdit) = (null, null);
        SetEditing(false);
    }

    /// <summary>Puts the bars of an unfinished edit away.</summary>
    private void EndEditing()
    {
        if (!_isEditing)
        {
            return;
        }

        if (ReferenceEquals(_viewer, _documents))
        {
            CloseMarkup();
        }
        else
        {
            (_viewer as MediaViewer)?.EndTrim();
            HideEditBar();
        }
    }

    // ---------------------------------------------------------------- markup

    private const double MarkupWidth = 1010; // room for the tools of pictures
    private const double MarkupHeight = 560;
    private MarkupToolbar? _markupTools;
    private GlassCapsule? _markupCapsule;

    /// <summary>Shows the Markup tools of the full window in place of the title bar.</summary>
    private void BeginMarkup() => UiThread.Run(async () =>
    {
        if (IsHeld || _isLoading || CurrentPath is not { } path || await IsOpenElsewhereAsync(path))
        {
            return;
        }

        if (ReferenceEquals(_viewer, _documents) && _documents?.HasFileChanged() == true)
        {
            await ReloadAsync(); // another program saved it in the meantime
        }

        StartMarkup();
    });

    private void StartMarkup()
    {
        if (IsHeld || _isLoading || IsIndexSheetOpen || !ReferenceEquals(_viewer, _documents) || _documents is not { } documents || ViewModel.ActiveDocument is not { Kind: DocumentKind.Image or DocumentKind.Pdf } document)
        {
            return;
        }

        if (!ViewModel.CanEdit)
        {
            UiThread.Run(() => ShowMessageAsync("This file cannot be marked up", document.Kind == DocumentKind.Pdf ? "The PDF is protected against changes. Open it with Preview to see what its owner allows." : "Preview can show files of this type, but not write them."));
            return;
        }

        if (_markupTools is null)
        {
            _markupTools = new MarkupToolbar(ViewModel, new SignatureMenu(_services, ViewModel, this, () => _documents?.Canvas), hasPageCommands: true);
            _markupCapsule = new GlassCapsule
            {
                Kind = GlassCapsuleKind.MarkupPill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new ScrollViewer
                    {
                        // On a small screen the row scrolls sideways.
                        HorizontalScrollMode = ScrollMode.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                        VerticalScrollMode = ScrollMode.Disabled,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = _markupTools.Panel,
                    },
                },
            };
            _capsules.Add(_markupCapsule);
            ViewModel.CommitPendingEditsAsync = CommitTextAsync;
        }

        HideNotice();
        documents.StopOverlays();
        ViewModel.IsMarkupToolbarOpen = true;
        if (_presentation == QuickLookPresentation.Windowed)
        {
            EnlargeTo(MarkupWidth, MarkupHeight);
        }

        ShowEditBar(Capsule(TextButton("Cancel", () => UiThread.Run(CancelMarkupAsync))), _markupCapsule!, null, () => UiThread.Run(CancelMarkupAsync), () => UiThread.Run(FinishMarkupAsync));
        ViewModel.Markup.SelectTool(MarkupTool.TextSelection);
        documents.ZoomToFit();
    }

    /// <summary>A text that is being typed becomes part of the document when the text box loses the keyboard.</summary>
    private async Task CommitTextAsync()
    {
        if (FocusManager.GetFocusedElement(_root.XamlRoot) is TextBox)
        {
            _root.Focus(FocusState.Programmatic);
            await Task.Delay(30);
        }
    }

    private async Task CancelMarkupAsync()
    {
        if (!_isEditing || _isAsking || _isBusy || ViewModel.ActiveDocument is not { } document)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await SettleAsync(document);
            var isChanged = document.IsDirty;
            EndMarkup();
            if (isChanged)
            {
                await ReloadAsync(); // the file was never touched
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Waits for a text that is being typed and for commands that still compute: both are changes, too.</summary>
    private async Task SettleAsync(PreviewDocument document)
    {
        await CommitTextAsync();
        await document.UndoStack.WhenIdleAsync();
    }

    private async Task FinishMarkupAsync()
    {
        if (!_isEditing || _isAsking || _isBusy || _documents is not { } documents || ViewModel.ActiveDocument is not { } document)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await SaveMarkupAsync(documents, document);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SaveMarkupAsync(DocumentViewer documents, PreviewDocument document)
    {
        await SettleAsync(document);
        if (!document.IsDirty)
        {
            EndMarkup();
            return;
        }

        var path = CurrentPath;
        var target = documents.HasFileChanged() ? await AskAsync(ConfirmReplaceChangedAsync) : ContentDialogResult.Primary;
        if (target == ContentDialogResult.None || !await AskAsync(_ => ViewModel.SaveInPlaceAsync(document, asCopy: target == ContentDialogResult.Secondary)))
        {
            return; // not written: the markup stays open with everything in it
        }

        documents.RememberFile();
        EndMarkup();
        if (document.FilePath is { } written && !string.Equals(written, path, StringComparison.OrdinalIgnoreCase))
        {
            await ReloadAsync();
            ShowNotice("Saved as “" + Path.GetFileName(written) + "”");
        }
        else
        {
            ShowNotice("Saved. The file as it was is in the version history.");
        }
    }

    private void CloseMarkup()
    {
        ViewModel.IsMarkupToolbarOpen = false;
        ViewModel.Markup.SelectTool(MarkupTool.None);
        _documents!.Presenter.IsInputEnabled = false;
        HideEditBar();
    }

    private void EndMarkup()
    {
        CloseMarkup();
        if (_viewer is { } viewer)
        {
            Reveal(viewer.NaturalSize, viewer.CanGrow, viewer.KeepsShape); // the width the tools needed is not needed any more
            viewer.OnShown();
        }
    }

    /// <summary>Esc with changes asks first: the key is pressed too easily for losing a drawing.</summary>
    private async void OnUnhandledKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || !_isEditing || _isAsking || _isBusy || !ReferenceEquals(_viewer, _documents) || e.OriginalSource is TextBox || VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot).Any(p => p.Child is not ToolTip))
        {
            return;
        }

        e.Handled = true;
        if (ViewModel.ActiveDocument is { IsDirty: true } && !await AskAsync(ConfirmDiscardAsync))
        {
            return;
        }

        await CancelMarkupAsync();
    }

    private static async Task<ContentDialogResult> ConfirmReplaceChangedAsync(XamlRoot root) => await new ContentDialog
    {
        XamlRoot = root,
        Title = "The file has changed",
        Content = new TextBlock { Text = "Another program saved this file after you opened it. “Replace” puts your version in its place; the version of the other program stays in the version history.", TextWrapping = TextWrapping.Wrap },
        PrimaryButtonText = "Replace",
        SecondaryButtonText = "Save a Copy…",
        CloseButtonText = "Keep Editing",
        DefaultButton = ContentDialogButton.Secondary,
    }.ShowAsync();

    private static async Task<bool> ConfirmDiscardAsync(XamlRoot root) => await new ContentDialog
    {
        XamlRoot = root,
        Title = "Discard your changes?",
        Content = "The file stays as it was before you began.",
        PrimaryButtonText = "Discard",
        CloseButtonText = "Keep Editing",
        DefaultButton = ContentDialogButton.Close,
    }.ShowAsync() == ContentDialogResult.Primary;

    // ---------------------------------------------------------------- cutting

    private void BeginTrim()
    {
        if (IsHeld || _isLoading || _viewer is not MediaViewer { CanTrim: true } media)
        {
            return;
        }

        var trim = media.BeginTrim();
        var title = new TextBlock { Text = "Trim “" + _title.Text + "”", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        ShowEditBar(Capsule(TextButton("Cancel", EndTrim), TextButton("Revert", trim.Revert)), title, null, EndTrim, () => UiThread.Run(FinishTrimAsync));

        void EndTrim()
        {
            if (_isAsking)
            {
                return; // the clip is being written; the sheet that comes at once has a Stop button
            }

            media.EndTrim();
            HideEditBar();
        }
    }

    private async Task FinishTrimAsync()
    {
        if (_viewer is not MediaViewer { Trim: { } trim } media || _isAsking)
        {
            return;
        }

        media.Pause();
        if (trim.Range.IsEverything)
        {
            _cancelEdit?.Invoke();
            return;
        }

        var answer = _testTrimAnswer ?? await AskAsync(trim.AskAsync);
        if (answer == TrimAnswer.Cancel || !ReferenceEquals(media.Trim, trim))
        {
            return;
        }

        string? written = null;
        try
        {
            written = await AskAsync(root => WriteAsync(root, trim, answer));
        }
        catch (OperationCanceledException)
        {
            return; // the handles stay as they are
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The clip could not be saved.");
            await ShowMessageAsync("The clip could not be saved", ex.Message);
            if (answer == TrimAnswer.Replace)
            {
                _cancelEdit?.Invoke();
                await ReloadAsync(); // the player may have let go of the file
            }

            return;
        }

        _cancelEdit?.Invoke();
        if (answer == TrimAnswer.Replace)
        {
            await ReloadAsync();
        }
        else
        {
            ShowNotice("Saved as “" + Path.GetFileName(written) + "”");
        }
    }

    /// <summary>Writes the clip while a small sheet shows how far it is.</summary>
    private async Task<string> WriteAsync(XamlRoot root, MediaTrimController trim, TrimAnswer answer)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Width = 320 };
        AutomationProperties.SetName(bar, "Progress");
        var sheet = new ContentDialog { XamlRoot = root, Title = "Saving the clip…", Content = bar, CloseButtonText = "Stop" };
        var isDone = false;
        sheet.Closing += (_, e) =>
        {
            if (!isDone)
            {
                e.Cancel = true; // stays until nothing is written any more
                trim.Stop();
            }
        };
        var write = trim.WriteAsync(answer, new Progress<double>(value => bar.Value = value));
        if (await Task.WhenAny(write, Task.Delay(300)) != write)
        {
            var shown = sheet.ShowAsync();
            try
            {
                return await write;
            }
            finally
            {
                isDone = true;
                sheet.Hide();
                await shown;
            }
        }

        return await write;
    }

    // ---------------------------------------------------------------- a short notice

    private GlassCapsule? _notice;

    private void HideNotice()
    {
        if (_notice is not null)
        {
            _root.Children.Remove(_notice);
            _notice = null;
        }
    }

    /// <summary>Shows a sentence for a few seconds.</summary>
    /// <param name="text">The sentence.</param>
    internal void ShowNotice(string text)
    {
        HideNotice();

        var notice = _notice = Capsule(new TextBlock { Text = text, FontSize = 13, Margin = new Thickness(16, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        notice.Height = 36;
        notice.CornerRadius = new CornerRadius(18);
        notice.HorizontalAlignment = HorizontalAlignment.Center;
        notice.VerticalAlignment = VerticalAlignment.Top;
        notice.Margin = new Thickness(16, TitleBarHeight + 10, 16, 0);
        AutomationProperties.SetLiveSetting(notice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetName(notice, text);
        _root.Children.Add(notice);
        UiThread.Run(async () =>
        {
            await Task.Delay(4000);
            if (ReferenceEquals(_notice, notice))
            {
                HideNotice();
            }
        });
    }

    // ---------------------------------------------------------------- keys and automated checks

    private bool HandleEditKey(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (_isAsking || _isBusy)
        {
            return false;
        }

        switch (key, modifiers)
        {
            case (VirtualKey.Escape, VirtualKeyModifiers.None):
                _cancelEdit?.Invoke();
                return true;
            case (VirtualKey.S, VirtualKeyModifiers.Control):
                _finishEdit?.Invoke();
                return true;
            case (VirtualKey.O, VirtualKeyModifiers.Control) when ReferenceEquals(_viewer, _documents):
                OpenFile();
                return true;
            case (VirtualKey.Enter, VirtualKeyModifiers.None) when _viewer is MediaViewer:
                _finishEdit?.Invoke();
                return true;
            case (VirtualKey.Space or VirtualKey.K, VirtualKeyModifiers.None) when _viewer is MediaViewer media:
                return media.TogglePlay();
            default:
                return ReferenceEquals(_viewer, _documents) && HandleMarkupKey(key, modifiers);
        }
    }

    private bool HandleMarkupKey(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        const VirtualKey Plus = (VirtualKey)0xBB, Minus = (VirtualKey)0xBD;
        System.Windows.Input.ICommand? command = (key, modifiers) switch
        {
            (VirtualKey.Z, VirtualKeyModifiers.Control) => ViewModel.UndoCommand,
            (VirtualKey.Y, VirtualKeyModifiers.Control) or (VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift) => ViewModel.RedoCommand,
            (VirtualKey.K, VirtualKeyModifiers.Control) => ViewModel.CropCommand,
            (VirtualKey.L, VirtualKeyModifiers.Control) => ViewModel.RotateLeftCommand,
            (VirtualKey.R, VirtualKeyModifiers.Control) => ViewModel.RotateRightCommand,
            (VirtualKey.Delete or VirtualKey.Back, VirtualKeyModifiers.None) => ViewModel.DeleteCommand,
            _ => null,
        };
        if (command is not null)
        {
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }

            return true;
        }

        switch (key, modifiers)
        {
            case (Plus or VirtualKey.Add, VirtualKeyModifiers.Control or (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)):
                _viewer?.ZoomIn();
                return true;
            case (Minus or VirtualKey.Subtract, VirtualKeyModifiers.Control):
                _viewer?.ZoomOut();
                return true;
            case (VirtualKey.Number0 or VirtualKey.NumberPad0, VirtualKeyModifiers.Control):
                _viewer?.ZoomToFit();
                return true;
            case (VirtualKey.C, VirtualKeyModifiers.Control):
                return _viewer?.Copy() == true;
            default:
                return false;
        }
    }

    private Task<bool> RunViewerCommandAsync(string name, string value)
    {
        switch (name)
        {
            case "text":
                _testAnswer = _viewer switch
                {
                    CodeViewer code => code.SelectAllText(),
                    SheetViewer sheet => sheet.SelectAllText(),
                    _ => string.Empty,
                };
                return Task.FromResult(true);
            case "view" when FindScroller(_viewer?.Element) is { } scroller:
                return Task.FromResult(scroller.ChangeView(null, double.Parse(value, CultureInfo.InvariantCulture), null, true));
            case "pan" when ReferenceEquals(_viewer, _documents):
                var by = value.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                _documents!.Canvas.PanBy(by[0], by[1]);
                return Task.FromResult(_documents.Canvas.CanPan);
            case "hover":
                _documents?.ShowControls(value == "on");
                return Task.FromResult(true);
            case "scroll" when ReferenceEquals(_viewer, _documents):
                _documents!.Canvas.GoToPage(int.Parse(value, CultureInfo.InvariantCulture) - 1);
                return Task.FromResult(true);
            case "folder":
                return Task.FromResult(_viewer is ArchiveQuickLookView archive && archive.Toggle(value));
            case "savepath": // the answer to the next "save as" dialogs
                _testSavePath = value.Length > 0 ? value : null;
                return Task.FromResult(true);
            case "tool":
                ViewModel.Markup.SelectTool(Enum.Parse<MarkupTool>(value));
                return Task.FromResult(true);
            case "drag" when _documents is { Presenter: Win2DOverlayPresenter { Controller: not null } presenter } documents:
                Drag(presenter, documents, [.. value.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture))]);
                return Task.FromResult(true);
            case "subject" when ReferenceEquals(_viewer, _documents):
                return CopyAsync();
            case "seek" when _viewer is MediaViewer media:
                media.Seek(TimeSpan.FromSeconds(double.Parse(value, CultureInfo.InvariantCulture)));
                return Task.FromResult(true);
            case "range" when _viewer is MediaViewer { Trim: { } trim }:
                var seconds = value.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                trim.SetRange(TimeSpan.FromSeconds(seconds[0]), TimeSpan.FromSeconds(seconds[1]));
                return Task.FromResult(true);
            case "answer":
                _testTrimAnswer = value.Length == 0 ? null : Enum.Parse<TrimAnswer>(value);
                return Task.FromResult(true);
            default:
                return Task.FromResult(false);
        }
    }

    private static ScrollViewer? FindScroller(FrameworkElement? element) => element is null ? null : Descendants(element).OfType<ScrollViewer>().FirstOrDefault(s => s.ScrollableHeight > 0);

    private async Task<bool> CopyAsync()
    {
        await _documents!.CopySubjectAsync(0, null);
        return true;
    }

    /// <summary>Draws with the selected tool as if the mouse had been pressed, moved and released. The places are shares of the canvas.</summary>
    private static void Drag(Win2DOverlayPresenter presenter, DocumentViewer documents, double[] at)
    {
        // Shares of the canvas: 0 0 is the corner at the top left.
        var width = documents.Canvas.ActualWidth * documents.Canvas.PixelScale;
        var height = documents.Canvas.ActualHeight * documents.Canvas.PixelScale;
        var (start, end) = (new PointD(at[0] * width, at[1] * height), new PointD(at[2] * width, at[3] * height));
        if (presenter.SelectRegion(start, end))
        {
            return;
        }

        presenter.RunGestureStep(c => c.PointerPressed(new PointerInput(start)));
        for (var i = 1; i <= 10; i++)
        {
            var t = i / 10.0;
            presenter.RunGestureStep(c => c.PointerMoved(new PointerInput(new PointD(start.X + ((end.X - start.X) * t), start.Y + ((end.Y - start.Y) * t)))));
        }

        presenter.RunGestureStep(c => c.PointerReleased(new PointerInput(end)));
    }
}
