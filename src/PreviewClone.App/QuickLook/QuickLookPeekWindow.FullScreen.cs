using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.QuickLook;
using Windows.System;

namespace PreviewClone.App.QuickLook;

/// <summary>Full screen with its floating controls, the slide show, and the index sheet.</summary>
internal sealed partial class QuickLookPeekWindow
{
    private const double ControlsZone = 0.35; // of the height of the screen
    private static readonly ColorRgba s_black = new(0, 0, 0, 255);
    private readonly SlideshowClock _slideshow = new();
    private readonly HudVisibility _hudVisibility = new();
    private FullScreenSlideshowHud? _hud;
    private IndexSheetView? _indexSheet;
    private bool _isFullScreen;

    /// <summary>Gets a value indicating whether the index sheet is visible.</summary>
    internal bool IsIndexSheetOpen => _indexSheet is { Visibility: Visibility.Visible };

    private void BuildFullScreen()
    {
        _hud = new FullScreenSlideshowHud
        {
            Visibility = Visibility.Collapsed,
            Previous = () => Move(-1),
            Next = () => Move(1),
            TogglePlay = ToggleSlideshow,
            ToggleIndexSheet = ToggleIndexSheet,
            ToggleActualSize = ToggleActualSize,
            OpenFile = OpenFile,
            ExitFullScreen = () =>
            {
                _cameFromWindow = false;
                _presentation = QuickLookPresentation.Windowed;
                ApplyPresentation();
                ReportState();
            },
            Close = RequestHide,
        };
        _capsules.Add(_hud.Capsule);
        _root.Children.Add(_hud);
        _root.PointerMoved += (_, e) =>
        {
            // The controls come when the pointer goes down to them, and not over a picture the user only points at.
            if (e.GetCurrentPoint(_root).Position.Y > _root.ActualHeight * (1 - ControlsZone))
            {
                _hudVisibility.OnActivity(Now);
                OnFullScreenTick();
            }
        };
        _hud.PointerEntered += (_, _) => _hudVisibility.IsInUse = true;
        _hud.PointerExited += (_, _) => _hudVisibility.IsInUse = false;
        _hud.PointerCanceled += (_, _) => _hudVisibility.IsInUse = false;
    }

    private void OnFullScreenTick()
    {
        _hud?.Show(_presentation == QuickLookPresentation.FullScreen && !_isEditing && _hudVisibility.IsVisible(Now));
        if (!IsHeld && !_isLoading && _slideshow.Tick(Now) && _selection is { HasSeveral: true } selection && !IsIndexSheetOpen)
        {
            _selection = selection.Advance();
            UiThread.Run(() => ShowItemAsync());
        }
    }

    /// <summary>Makes the window what <see cref="_presentation"/> says.</summary>
    private void ApplyPresentation()
    {
        UpdateEnlarging();
        if (_presentation == QuickLookPresentation.FullScreen)
        {
            if (!_isFullScreen)
            {
                _isFullScreen = true;
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                _root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black);
                _documents?.Canvas.SetBackdropOverride(s_black);
                _hudVisibility.OnActivity(Now); // shows that there are controls
                if (AppWindow.IsVisible)
                {
                    TakeKeyboard();
                }
            }
        }
        else if (_isFullScreen)
        {
            LeaveFullScreen();
            if (IsIndexSheetOpen && _selection is { } selection)
            {
                Resize(IndexSheetView.GetNaturalSize(selection.Items.Count), canGrow: false, keepsShape: false);
            }
            else
            {
                Resize(_viewer?.NaturalSize ?? default, _viewer?.CanGrow ?? false, _viewer?.KeepsShape ?? true);
            }
        }

        ApplyInsets();
        UpdateChrome();
        OnFullScreenTick();
    }

    private void LeaveFullScreen()
    {
        _slideshow.Stop();
        if (!_isFullScreen)
        {
            return;
        }

        _isFullScreen = false;
        AppWindow.SetPresenter(_overlapped);
        _root.Background = ThemeResources.Brush(_root, "CanvasBackdropBrush");
        _documents?.Canvas.SetBackdropOverride(null);
        _hud?.Show(false);
    }

    private void ToggleSlideshow()
    {
        if (_selection is { HasSeveral: true })
        {
            _slideshow.Toggle(Now);
            UpdateStatus();
        }
    }

    private void ToggleIndexSheet()
    {
        if (IsIndexSheetOpen)
        {
            ShowFromIndexSheet(_indexSheet!.SelectedIndex);
        }
        else if (_selection is { HasSeveral: true } selection && !IsHeld && AppWindow.IsVisible) // only the first file shows the window
        {
            if (_indexSheet is null)
            {
                _indexSheet = new IndexSheetView();
                _indexSheet.Chosen += (_, index) => ShowFromIndexSheet(index);
                _root.Children.Insert(_root.Children.IndexOf(_busy), _indexSheet);
            }

            _slideshow.Stop();
            _viewer?.OnHidden();
            ApplyInsets();
            if (_presentation != QuickLookPresentation.FullScreen)
            {
                Resize(IndexSheetView.GetNaturalSize(selection.Items.Count), canGrow: false, keepsShape: false);
            }

            _indexSheet.Open(selection);
            _viewerHost.Opacity = 0;
            TakeKeyboard();
            _indexSheet.FocusSelected();
            UpdateGlass();
            UpdateChrome();
        }
    }

    private void ShowFromIndexSheet(int index)
    {
        if (_selection is not { } selection)
        {
            return;
        }

        HideIndexSheet();
        var next = selection.GoTo(Math.Clamp(index, 0, selection.Items.Count - 1));
        if (ReferenceEquals(next, selection) && _viewer is not null)
        {
            Reveal(_viewer.NaturalSize, _viewer.CanGrow, _viewer.KeepsShape);
            _viewer.OnShown();
            UpdateChrome();
        }
        else
        {
            _selection = next;
            UiThread.Run(() => ShowItemAsync());
        }

        AnimateIn();
        _root.Focus(FocusState.Programmatic);
    }

    private void HideIndexSheet()
    {
        _viewerHost.Opacity = 1;
        _indexSheet?.Close();
        UpdateGlass();
    }

    private bool HandleIndexSheetKey(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (key == VirtualKey.Enter && modifiers is VirtualKeyModifiers.None or VirtualKeyModifiers.Control)
        {
            ShowFromIndexSheet(_indexSheet!.SelectedIndex);
            return true;
        }

        return false; // the arrow keys belong to the grid
    }
}
