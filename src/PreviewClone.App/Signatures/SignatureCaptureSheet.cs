using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Helpers;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using Windows.Foundation;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;

namespace PreviewClone.App.Signatures;

/// <summary>The tabs of the signature capture sheet.</summary>
internal enum SignatureCaptureTab
{
    /// <summary>Draw with the mouse, a pen (pressure) or touch.</summary>
    Draw,

    /// <summary>Hold the signature on white paper up to the camera.</summary>
    Camera,

    /// <summary>Open a photo, scan or PDF page of the signature.</summary>
    ImageFile,
}

/// <summary>
/// The Create Signature sheet (M3-DESIGN §7, VISUAL-SPEC §8 / third screenshot): a segmented control (Trackpad / Pen, Camera,
/// Image File), a large capture area with "Click Here to Begin", a hint line, a Description box, Clear on the left and
/// Cancel / Done. Drawn strokes keep their pen pressure and become a smoothed <see cref="VectorSignature"/> through
/// <see cref="ISignatureCapture.FromStrokes"/>; camera frames and image files go through the vectorisation pipeline
/// (<see cref="ISignatureCapture.FromImageAsync"/>) with draggable paper corners. The camera is opened only when the user
/// clicks Start Camera.
/// </summary>
internal sealed class SignatureCaptureSheet
{
    private const double AreaWidth = 500;
    private const double AreaHeight = 210;
    private readonly ISignatureCapture _capture;
    private readonly ISignatureCamera _camera;
    private readonly Func<string, CancellationToken, Task<ImageFrameBuffer>> _loadImage;
    private readonly Func<CancellationToken, Task<string?>> _pickImage;
    private readonly ILogger _logger;
    private readonly ContentDialog _dialog = new();
    private readonly SelectorBar _tabs = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Grid _area = new() { Width = AreaWidth, Height = AreaHeight, CornerRadius = new CornerRadius(8) };
    private readonly TextBlock _hint = new() { HorizontalAlignment = HorizontalAlignment.Center, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = AreaWidth };
    private readonly ComboBox _description = new() { IsEditable = true, MinWidth = 200 };
    private readonly Button _clear = new() { Content = "Clear" };
    private readonly CancellationTokenSource _lifetime = new();

    // Trackpad / Pen
    private readonly Grid _penPane = new();
    private readonly XamlCanvas _pad = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsHitTestVisible = false };
    private readonly Grid _penPreview = new() { Visibility = Visibility.Collapsed };
    private readonly Button _begin = new() { Content = "Click Here to Begin", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<List<StrokePoint>> _strokes = [];
    private uint? _penPointer;
    private bool _penActive;
    private SignatureCaptureResult? _penResult;

    // Camera
    private readonly Grid _cameraPane = new();
    private readonly StackPanel _cameraMessage = new() { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
    private readonly MediaPlayerElement _cameraPreview = new() { AutoPlay = true, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    private readonly Button _cameraShutter = new() { Content = "Capture", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    private readonly CapturedPanel _cameraCaptured = new();
    private IReadOnlyList<CameraDevice>? _cameras;
    private bool _cameraStreaming;
    private SignatureCaptureResult? _cameraResult;

    // Image file
    private readonly Grid _imagePane = new();
    private readonly StackPanel _imageEmpty = new() { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
    private readonly CapturedPanel _imageCaptured = new();
    private SignatureCaptureResult? _imageResult;
    private CancellationTokenSource? _pipeline;

    /// <summary>Initializes a new instance of the <see cref="SignatureCaptureSheet"/> class.</summary>
    /// <param name="capture">The capture service (Vault).</param>
    /// <param name="camera">The camera.</param>
    /// <param name="loadImage">Decodes an image file or renders the first page of a PDF to BGRA.</param>
    /// <param name="pickImage">Shows the file picker; returns the chosen path or <see langword="null"/>.</param>
    /// <param name="defaultName">The suggested description.</param>
    /// <param name="logger">The logger.</param>
    public SignatureCaptureSheet(ISignatureCapture capture, ISignatureCamera camera, Func<string, CancellationToken, Task<ImageFrameBuffer>> loadImage, Func<CancellationToken, Task<string?>> pickImage, string defaultName, ILogger logger)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _loadImage = loadImage ?? throw new ArgumentNullException(nameof(loadImage));
        _pickImage = pickImage ?? throw new ArgumentNullException(nameof(pickImage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        foreach (var name in new[] { defaultName, "Signature", "Initials" }.Distinct(StringComparer.Ordinal))
        {
            _description.Items.Add(name);
        }

        _description.SelectedIndex = 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_description, "Description");
        BuildPenPane();
        BuildCameraPane();
        BuildImagePane();
        BuildDialog();
    }

    /// <summary>Gets the selected tab.</summary>
    public SignatureCaptureTab CurrentTab => (SignatureCaptureTab)Math.Max(0, _tabs.Items.IndexOf(_tabs.SelectedItem));

    private SignatureCaptureResult? CurrentResult => CurrentTab switch
    {
        SignatureCaptureTab.Draw => _penResult,
        SignatureCaptureTab.Camera => _cameraResult,
        _ => _imageResult,
    };

    private string SignatureName => (string.IsNullOrWhiteSpace(_description.Text) ? _description.SelectedItem as string : _description.Text)?.Trim() is { Length: > 0 } name ? name : "Signature";

    /// <summary>Shows the sheet; returns the captured signature (named by the Description box) or <see langword="null"/>.</summary>
    /// <param name="root">The XAML root.</param>
    /// <returns>The signature.</returns>
    public async Task<VectorSignature?> ShowAsync(XamlRoot root)
    {
        try
        {
            var result = await _dialog.ShowSheetAsync(root).ConfigureAwait(true);
            if (result != ContentDialogResult.Primary || CurrentResult is not { } captured)
            {
                return null;
            }

            var signature = captured.Signature;
            return string.Equals(signature.Name, SignatureName, StringComparison.Ordinal) ? signature : signature.Rename(SignatureName, DateTimeOffset.UtcNow);
        }
        finally
        {
            _lifetime.Cancel();
            _pipeline?.Cancel();
            await StopCameraAsync().ConfigureAwait(true);
            await _camera.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Selects a tab.</summary>
    /// <param name="tab">The tab.</param>
    public void SelectTab(SignatureCaptureTab tab) => _tabs.SelectedItem = _tabs.Items[(int)tab];

    /// <summary>
    /// Feeds strokes into the drawing pad as if they were drawn (pressure included) and finishes the capture; used by the
    /// screenshot switch instead of real pointer input.
    /// </summary>
    /// <param name="strokes">The strokes in pad DIPs.</param>
    /// <param name="finish">
    /// Whether to finish the capture as a key press would; <see langword="false"/> leaves the strokes pending, as after a pen or
    /// touch drawing, so Done (which vectorises pending strokes) is the only way to finish.
    /// </param>
    public void DrawStrokes(IReadOnlyList<IReadOnlyList<StrokePoint>> strokes, bool finish = true)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        SelectTab(SignatureCaptureTab.Draw);
        BeginDrawing();
        foreach (var stroke in strokes.Where(s => s.Count > 0))
        {
            _strokes.Add([stroke[0]]);
            for (var i = 1; i < stroke.Count; i++)
            {
                AddPoint(stroke[i]);
            }
        }

        if (finish)
        {
            FinishDrawing();
        }
        else
        {
            UpdateDone();
        }
    }

    /// <summary>
    /// Opens the Camera tab and presses Start Camera for the screenshot switch <c>--sign camera-denied</c>. It does nothing
    /// unless the sheet uses the <see cref="DeniedSignatureCamera"/> stand-in, so a switch can never turn a real camera on.
    /// </summary>
    /// <returns>A task.</returns>
    public async Task StartTestCameraAsync()
    {
        if (_camera is not DeniedSignatureCamera)
        {
            return;
        }

        SelectTab(SignatureCaptureTab.Camera);
        await FindCamerasAsync().ConfigureAwait(true);
        if (_cameras is { Count: > 0 } cameras)
        {
            await StartCameraAsync(cameras[0]).ConfigureAwait(true);
        }
    }

    /// <summary>Loads an image file into the Image File tab and vectorises it.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>A task.</returns>
    public async Task LoadImageFileAsync(string path)
    {
        SelectTab(SignatureCaptureTab.ImageFile);
        try
        {
            _hint.Text = "Reading the image…";
            var frame = await _loadImage(path, _lifetime.Token).ConfigureAwait(true);
            _imageEmpty.Visibility = Visibility.Collapsed;
            _imageCaptured.Visibility = Visibility.Visible;
            await VectoriseAsync(_imageCaptured, frame, null, SignatureSource.Image).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            _logger.LogWarning(ex, "The signature image could not be read.");
            _hint.Text = "That file could not be read as an image. Choose a PNG, JPEG, HEIC or PDF file.";
        }
    }

    // ---------------------------------------------------------------- layout

    private void BuildDialog()
    {
        foreach (var name in new[] { "Trackpad / Pen", "Camera", "Image File" })
        {
            _tabs.Items.Add(new SelectorBarItem { Text = name });
        }

        _tabs.SelectionChanged += (_, _) => UiThread.Guard(OnTabChanged);
        _area.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0xF4, 0xF4, 0xF5), Offset = 0 },
                new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0xD9, 0xD9, 0xDC), Offset = 1 },
            },
        };
        _area.RequestedTheme = ElementTheme.Light;
        _area.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x30, 0, 0, 0));
        _area.BorderThickness = new Thickness(1);
        _area.Children.Add(_penPane);
        _area.Children.Add(_cameraPane);
        _area.Children.Add(_imagePane);

        var description = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        description.Children.Add(new TextBlock { Text = "Description:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        description.Children.Add(_description);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _clear.Click += (_, _) => UiThread.Guard(Clear);
        footer.Children.Add(_clear);
        var note = new TextBlock
        {
            Text = SignatureVisuals.VisualSignatureNote,
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        Grid.SetColumn(note, 1);
        footer.Children.Add(note);

        var content = new StackPanel { Spacing = 10, Width = AreaWidth };
        content.Children.Add(_tabs);
        content.Children.Add(_area);
        content.Children.Add(_hint);
        content.Children.Add(description);
        content.Children.Add(footer);

        _dialog.Title = "Create Signature";
        _dialog.Content = content;
        _dialog.PrimaryButtonText = "Done";
        _dialog.CloseButtonText = "Cancel";
        _dialog.DefaultButton = ContentDialogButton.Primary;
        _dialog.IsPrimaryButtonEnabled = false;
        _dialog.PreviewKeyDown += OnDialogPreviewKeyDown;
        _dialog.PrimaryButtonClick += (_, e) => UiThread.Guard(() =>
        {
            // Pen- and touch-only users finish a drawing with Done: vectorise the pending strokes first.
            if (CurrentTab == SignatureCaptureTab.Draw && _penResult is null && HasPendingStrokes)
            {
                FinishDrawing();
            }

            e.Cancel = CurrentResult is null;
        });
        _dialog.Opened += (_, _) => UiThread.Post(() =>
        {
            // Start on "Click Here to Begin" without a keyboard focus rectangle on the first segment.
            if (_begin.Visibility == Visibility.Visible && CurrentTab == SignatureCaptureTab.Draw)
            {
                _begin.Focus(FocusState.Pointer);
            }
        });
        _tabs.SelectedItem = _tabs.Items[0];
    }

    private void BuildPenPane()
    {
        // A faint signing line two thirds down, like paper.
        _penPane.Children.Add(new Rectangle
        {
            Height = 1,
            Margin = new Thickness(40, 0, 40, AreaHeight * 0.3),
            VerticalAlignment = VerticalAlignment.Bottom,
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x50, 0, 0, 0)),
        });
        _penPane.Children.Add(_pad);
        _penPane.Children.Add(_penPreview);
        _begin.Click += (_, _) => UiThread.Guard(BeginDrawing);
        _penPane.Children.Add(_begin);
        _pad.PointerPressed += OnPadPressed;
        _pad.PointerMoved += OnPadMoved;
        _pad.PointerReleased += OnPadReleased;
        _pad.PointerCaptureLost += OnPadReleased;
    }

    private void BuildCameraPane()
    {
        _cameraPane.Children.Add(_cameraPreview);
        _cameraPane.Children.Add(_cameraCaptured);
        _cameraPane.Children.Add(_cameraMessage);
        _cameraPane.Children.Add(_cameraShutter);
        _cameraCaptured.Visibility = Visibility.Collapsed;
        _cameraCaptured.CornersChanged += (_, corners) => UiThread.Guard(() => _ = ReVectoriseAsync(_cameraCaptured, corners, SignatureSource.Camera));
        _cameraShutter.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        _cameraShutter.Click += (_, _) => UiThread.Guard(CaptureCameraFrame);
    }

    private void BuildImagePane()
    {
        _imageEmpty.Children.Add(new TextBlock
        {
            Text = "Choose a photo or scan of your signature on white paper: PNG, JPEG, HEIC, or the first page of a PDF.",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            FontSize = 13,
        });
        var choose = new Button { Content = "Choose File…", HorizontalAlignment = HorizontalAlignment.Center };
        choose.Click += (_, _) => UiThread.Guard(() => _ = ChooseImageAsync());
        _imageEmpty.Children.Add(choose);
        _imagePane.Children.Add(_imageEmpty);
        _imagePane.Children.Add(_imageCaptured);
        _imageCaptured.Visibility = Visibility.Collapsed;
        _imageCaptured.CornersChanged += (_, corners) => UiThread.Guard(() => _ = ReVectoriseAsync(_imageCaptured, corners, SignatureSource.Image));
    }

    private void OnTabChanged()
    {
        var tab = CurrentTab;
        _penPane.Visibility = tab == SignatureCaptureTab.Draw ? Visibility.Visible : Visibility.Collapsed;
        _cameraPane.Visibility = tab == SignatureCaptureTab.Camera ? Visibility.Visible : Visibility.Collapsed;
        _imagePane.Visibility = tab == SignatureCaptureTab.ImageFile ? Visibility.Visible : Visibility.Collapsed;
        if (tab != SignatureCaptureTab.Camera)
        {
            _ = StopCameraAsync();
        }

        switch (tab)
        {
            case SignatureCaptureTab.Draw:
                _hint.Text = _penResult is not null
                    ? "Done saves the signature to your Signature Vault. Clear starts over."
                    : _penActive ? "Sign your name with the mouse, a pen or your finger, then click Done (or press any key)." : "Sign your name with the mouse, a pen or your finger.";
                break;
            case SignatureCaptureTab.Camera:
                if (_cameraResult is null && !_cameraStreaming)
                {
                    _ = FindCamerasAsync();
                }

                break;
            case SignatureCaptureTab.ImageFile:
                if (_imageResult is null)
                {
                    _hint.Text = "The signature is traced into clean vector outlines; the paper and its shadows are removed.";
                }

                break;
        }

        UpdateDone();
    }

    private bool HasPendingStrokes => _strokes.Any(s => s.Count > 1);

    private void UpdateDone() => _dialog.IsPrimaryButtonEnabled = CurrentResult is not null
        || (CurrentTab == SignatureCaptureTab.Draw && _penActive && HasPendingStrokes);

    private void Clear()
    {
        switch (CurrentTab)
        {
            case SignatureCaptureTab.Draw:
                _strokes.Clear();
                _pad.Children.Clear();
                _penPreview.Children.Clear();
                _penPreview.Visibility = Visibility.Collapsed;
                _pad.Visibility = Visibility.Visible;
                _penResult = null;
                _penActive = false;
                _pad.IsHitTestVisible = false;
                _begin.Visibility = Visibility.Visible;
                break;
            case SignatureCaptureTab.Camera:
                _cameraResult = null;
                _cameraCaptured.Visibility = Visibility.Collapsed;
                _ = FindCamerasAsync();
                break;
            case SignatureCaptureTab.ImageFile:
                _imageResult = null;
                _imageCaptured.Visibility = Visibility.Collapsed;
                _imageEmpty.Visibility = Visibility.Visible;
                break;
        }

        OnTabChanged();
    }

    // ---------------------------------------------------------------- drawing

    private void BeginDrawing()
    {
        if (_penResult is not null)
        {
            return;
        }

        _penActive = true;
        _pad.IsHitTestVisible = true;
        _begin.Visibility = Visibility.Collapsed;
        _hint.Text = "Sign your name with the mouse, a pen or your finger, then click Done (or press any key).";
        _pad.Focus(FocusState.Programmatic);
    }

    private void OnPadPressed(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (!_penActive || _penPointer is not null)
        {
            return;
        }

        var point = e.GetCurrentPoint(_pad);
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _penPointer = e.Pointer.PointerId;
        _pad.CapturePointer(e.Pointer);
        _strokes.Add([ToStrokePoint(point)]);
        e.Handled = true;
    });

    private void OnPadMoved(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (_penPointer != e.Pointer.PointerId || _strokes.Count == 0)
        {
            return;
        }

        foreach (var intermediate in e.GetIntermediatePoints(_pad).Reverse())
        {
            AddPoint(ToStrokePoint(intermediate));
        }

        e.Handled = true;
    });

    private void OnPadReleased(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (_penPointer != e.Pointer.PointerId)
        {
            return;
        }

        _penPointer = null;
        _pad.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        UpdateDone(); // a finished stroke enables Done
    });

    private static StrokePoint ToStrokePoint(Microsoft.UI.Input.PointerPoint point)
    {
        // Mouse and most touch digitisers report 0.5; pens report real pressure.
        var pressure = point.PointerDeviceType == PointerDeviceType.Pen ? Math.Clamp(point.Properties.Pressure, 0.05f, 1f) : StrokePoint.DefaultPressure;
        return new StrokePoint(point.Position.X, point.Position.Y, pressure);
    }

    private void AddPoint(StrokePoint point)
    {
        var stroke = _strokes[^1];
        var last = stroke[^1];
        if (Math.Abs(point.X - last.X) + Math.Abs(point.Y - last.Y) < 0.75)
        {
            return;
        }

        stroke.Add(point);
        _pad.Children.Add(new Line
        {
            X1 = last.X,
            Y1 = last.Y,
            X2 = point.X,
            Y2 = point.Y,
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.Black),
            StrokeThickness = 2.6 * (0.35 + (0.65 * Math.Pow((last.Pressure + point.Pressure) / 2, 0.8))),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
    }

    private void OnDialogPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // "Press any key when finished" (Esc keeps cancelling the sheet; Tab keeps moving focus).
        // Keys typed into the Description box, or Enter/Space on a button, keep their meaning.
        if (CurrentTab == SignatureCaptureTab.Draw && _penActive && _penResult is null && HasPendingStrokes
            && e.Key is not (Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Tab)
            && e.OriginalSource is not (TextBox or ComboBox or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) && !ReferenceEquals(e.OriginalSource, _description))
        {
            e.Handled = true;
            UiThread.Guard(FinishDrawing);
        }
    }

    private void FinishDrawing()
    {
        var strokes = _strokes.Where(s => s.Count > 1).Select(s => (IReadOnlyList<StrokePoint>)s).ToList();
        if (strokes.Count == 0)
        {
            return;
        }

        try
        {
            _penResult = _capture.FromStrokes(strokes, SignatureName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The drawn signature could not be vectorised.");
            _hint.Text = "That signature could not be used. Clear and try again.";
            return;
        }

        _penActive = false;
        _pad.IsHitTestVisible = false;
        _pad.Visibility = Visibility.Collapsed;
        _penPreview.Children.Clear();
        _penPreview.Children.Add(SignatureVisuals.CreateThumbnail(_penResult.Signature, AreaWidth - 60, AreaHeight - 50, new SolidColorBrush(Microsoft.UI.Colors.Black)));
        _penPreview.Visibility = Visibility.Visible;
        _hint.Text = "Done saves the signature to your Signature Vault. Clear starts over.";
        UpdateDone();
    }

    // ---------------------------------------------------------------- camera

    private async Task FindCamerasAsync()
    {
        _cameraMessage.Children.Clear();
        _cameraMessage.Visibility = Visibility.Visible;
        _cameraPreview.Visibility = Visibility.Collapsed;
        _cameraShutter.Visibility = Visibility.Collapsed;
        _hint.Text = "Write your signature on white paper and hold it up to the camera.";
        AddCameraText("Looking for a camera…");
        try
        {
            _cameras = await _camera.FindCamerasAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            _logger.LogWarning(ex, "Camera enumeration failed.");
            _cameras = [];
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _cameraMessage.Children.Clear();
        if (_cameras.Count == 0)
        {
            AddCameraText("No camera was found. Connect a webcam, or use Trackpad / Pen or Image File instead.");
            return;
        }

        AddCameraText($"{_cameras[0].Name} is ready. The camera turns on only when you click Start Camera.");
        var start = new Button { Content = "Start Camera", HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        start.Click += (_, _) => UiThread.Guard(() => _ = StartCameraAsync(_cameras[0]));
        _cameraMessage.Children.Add(start);
    }

    private void AddCameraText(string text) => _cameraMessage.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 13 });

    private async Task StartCameraAsync(CameraDevice device)
    {
        _cameraMessage.Children.Clear();
        AddCameraText("Starting the camera…");
        try
        {
            var source = await _camera.StartAsync(device, _lifetime.Token).ConfigureAwait(true);
            _cameraStreaming = true;
            _cameraPreview.Source = source;
            _cameraPreview.Visibility = Visibility.Visible;
            _cameraMessage.Visibility = Visibility.Collapsed;
            _cameraShutter.Visibility = Visibility.Visible;
            _hint.Text = "Fill the frame with the paper, then click Capture.";
        }
        catch (CameraStartException ex)
        {
            _cameraMessage.Children.Clear();
            if (ex.Failure == CameraFailure.AccessDenied)
            {
                AddCameraText("Preview Clone can’t use the camera. Turn on camera access for desktop apps in Settings › Privacy & security › Camera, then try again.");
                var link = new HyperlinkButton { Content = "Open camera privacy settings", HorizontalAlignment = HorizontalAlignment.Center };
                link.Click += (_, _) => UiThread.Guard(() => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-webcam")));
                _cameraMessage.Children.Add(link);
            }
            else
            {
                AddCameraText("The camera couldn’t start. It may be in use by another app.");
                var retry = new Button { Content = "Try Again", HorizontalAlignment = HorizontalAlignment.Center };
                retry.Click += (_, _) => UiThread.Guard(() => _ = StartCameraAsync(device));
                _cameraMessage.Children.Add(retry);
            }

            _hint.Text = "You can also draw your signature or open a photo of it.";
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CaptureCameraFrame()
    {
        if (_camera.CaptureFrame() is not { } frame)
        {
            _hint.Text = "No picture yet. Wait a moment and click Capture again.";
            return;
        }

        _ = StopCameraAsync();
        _cameraCaptured.Visibility = Visibility.Visible;
        _ = VectoriseAsync(_cameraCaptured, frame, null, SignatureSource.Camera);
    }

    private async Task StopCameraAsync()
    {
        if (!_cameraStreaming)
        {
            return;
        }

        _cameraStreaming = false;
        _cameraPreview.Source = null;
        _cameraPreview.Visibility = Visibility.Collapsed;
        _cameraShutter.Visibility = Visibility.Collapsed;
        try
        {
            await _camera.StopAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Stopping the camera failed.");
        }
    }

    // ---------------------------------------------------------------- image pipeline

    private async Task ChooseImageAsync()
    {
        string? path;
        try
        {
            path = await _pickImage(_lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The file picker failed.");
            return;
        }

        if (path is not null)
        {
            await LoadImageFileAsync(path).ConfigureAwait(true);
        }
    }

    private Task ReVectoriseAsync(CapturedPanel panel, IReadOnlyList<PointD> corners, SignatureSource source)
        => panel.Frame is { } frame ? VectoriseAsync(panel, frame, corners, source) : Task.CompletedTask;

    private async Task VectoriseAsync(CapturedPanel panel, ImageFrameBuffer frame, IReadOnlyList<PointD>? corners, SignatureSource source)
    {
        _pipeline?.Cancel();
        var cts = _pipeline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        panel.ShowFrame(frame, corners);
        panel.ShowBusy();
        _hint.Text = "Tracing the signature…";
        SetResult(source, null);
        try
        {
            var result = await _capture.FromImageAsync(frame, new SignatureCaptureOptions(SignatureName, source, corners), cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            SetResult(source, result);
            if (corners is null)
            {
                panel.ShowFrame(frame, result.Diagnostics.PaperQuad);
            }

            panel.ShowResult(result.Signature);
            _hint.Text = result.Diagnostics.PaperDetected || corners is not null
                ? "The paper was straightened and cleaned up. Drag the corners to adjust."
                : "No paper edge was found, so the whole picture was used. Drag the corners to crop.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            _logger.LogInformation(ex, "No signature was found in the picture.");
            panel.ShowResult(null);
            _hint.Text = "No signature was found. Use dark ink on white paper with even light, and fill the picture with the paper.";
        }
    }

    private void SetResult(SignatureSource source, SignatureCaptureResult? result)
    {
        if (source == SignatureSource.Camera)
        {
            _cameraResult = result;
        }
        else
        {
            _imageResult = result;
        }

        UpdateDone();
    }

    /// <summary>A captured picture with draggable paper corners on the left and the traced signature on the right.</summary>
    private sealed class CapturedPanel : Grid
    {
        private const double FrameWidth = (AreaWidth / 2) - 6;
        private readonly Image _image = new() { Stretch = Stretch.Uniform };
        private readonly XamlCanvas _handles = new();
        private readonly Polygon _outline = new() { StrokeThickness = 1.5 };
        private readonly Border _result = new() { CornerRadius = new CornerRadius(6), Margin = new Thickness(6), Background = new SolidColorBrush(Microsoft.UI.Colors.White) };
        private static readonly string[] CornerNames = ["Top-left corner", "Top-right corner", "Bottom-right corner", "Bottom-left corner"];
        private readonly ContentControl[] _corners = new ContentControl[4];
        private PointD[] _points = [];
        private double _scale = 1;
        private Point _offset;
        private int _dragging = -1;

        public CapturedPanel()
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FrameWidth + 12) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var left = new Grid { Margin = new Thickness(6) };
            left.Children.Add(_image);
            left.Children.Add(_handles);
            Children.Add(left);
            Grid.SetColumn(_result, 1);
            Children.Add(_result);
            var accent = Windows.UI.Color.FromArgb(255, 0, 120, 212);
            _outline.Stroke = new SolidColorBrush(accent);
            _handles.Children.Add(_outline);
            for (var i = 0; i < 4; i++)
            {
                var index = i;
                // A focusable handle: drag it, or Tab to it and move it with the arrow keys (Shift for bigger steps).
                var handle = _corners[i] = new ContentControl
                {
                    Width = 14,
                    Height = 14,
                    IsTabStop = true,
                    UseSystemFocusVisuals = true,
                    CornerRadius = new CornerRadius(7),
                    Content = new Ellipse
                    {
                        Width = 14,
                        Height = 14,
                        Fill = new SolidColorBrush(accent),
                        Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
                        StrokeThickness = 2,
                    },
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(handle, CornerNames[i]);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(handle, "Drag, or use the arrow keys, to move it to the corner of the paper.");
                handle.PointerPressed += (_, e) => { _dragging = index; handle.CapturePointer(e.Pointer); e.Handled = true; };
                handle.PointerMoved += (_, e) => UiThread.Guard(() => Drag(index, e));
                handle.PointerReleased += (_, e) => UiThread.Guard(() => EndDrag(handle, e));
                handle.KeyDown += (_, e) => UiThread.Guard(() => Nudge(index, e));
                handle.KeyUp += (_, e) => UiThread.Guard(() =>
                {
                    if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
                    {
                        e.Handled = true;
                        CornersChanged?.Invoke(this, [.. _points]); // one re-trace when the key is released
                    }
                });
                ToolTipService.SetToolTip(handle, "Drag to the corner of the paper (or use the arrow keys)");
                _handles.Children.Add(handle);
            }
        }

        public event EventHandler<IReadOnlyList<PointD>>? CornersChanged;

        public ImageFrameBuffer? Frame { get; private set; }

        public void ShowFrame(ImageFrameBuffer frame, IReadOnlyList<PointD>? corners)
        {
            if (!ReferenceEquals(frame, Frame))
            {
                Frame = frame;
                _image.Source = FrameBufferConversions.ToWriteableBitmap(FrameBufferConversions.CreateThumbnail(frame, 1024));
            }

            var height = AreaHeight - 12;
            _scale = Math.Min(FrameWidth / frame.Width, height / frame.Height);
            _offset = new Point((FrameWidth - (frame.Width * _scale)) / 2, (height - (frame.Height * _scale)) / 2);
            _points = corners is { Count: 4 }
                ? [.. corners]
                : [new PointD(0, 0), new PointD(frame.Width, 0), new PointD(frame.Width, frame.Height), new PointD(0, frame.Height)];
            Layout();
        }

        public void ShowBusy() => _result.Child = new ProgressRing { IsActive = true, Width = 28, Height = 28 };

        public void ShowResult(VectorSignature? signature)
            => _result.Child = signature is null
                ? new TextBlock { Text = "No signature found", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 }
                : SignatureVisuals.CreateThumbnail(signature, (AreaWidth / 2) - 40, AreaHeight - 60, new SolidColorBrush(Microsoft.UI.Colors.Black));

        private Point ToDip(PointD p) => new(_offset.X + (p.X * _scale), _offset.Y + (p.Y * _scale));

        private void Layout()
        {
            _outline.Points.Clear();
            for (var i = 0; i < 4 && i < _points.Length; i++)
            {
                var dip = ToDip(_points[i]);
                _outline.Points.Add(dip);
                XamlCanvas.SetLeft(_corners[i], dip.X - 7);
                XamlCanvas.SetTop(_corners[i], dip.Y - 7);
            }
        }

        private void Drag(int index, PointerRoutedEventArgs e)
        {
            if (_dragging != index || Frame is null)
            {
                return;
            }

            var p = e.GetCurrentPoint(_handles).Position;
            _points[index] = new PointD(
                Math.Clamp((p.X - _offset.X) / _scale, 0, Frame.Width),
                Math.Clamp((p.Y - _offset.Y) / _scale, 0, Frame.Height));
            Layout();
            e.Handled = true;
        }

        private void Nudge(int index, KeyRoutedEventArgs e)
        {
            var (dx, dy) = e.Key switch
            {
                Windows.System.VirtualKey.Left => (-1, 0),
                Windows.System.VirtualKey.Right => (1, 0),
                Windows.System.VirtualKey.Up => (0, -1),
                Windows.System.VirtualKey.Down => (0, 1),
                _ => (0, 0),
            };
            if ((dx, dy) == (0, 0) || Frame is null || index >= _points.Length)
            {
                return;
            }

            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var step = (shift ? 10 : 1) / Math.Max(1e-6, _scale); // one (or ten) screen pixels, in frame pixels
            _points[index] = new PointD(
                Math.Clamp(_points[index].X + (dx * step), 0, Frame.Width),
                Math.Clamp(_points[index].Y + (dy * step), 0, Frame.Height));
            Layout();
            e.Handled = true;
        }

        private void EndDrag(UIElement handle, PointerRoutedEventArgs e)
        {
            if (_dragging < 0)
            {
                return;
            }

            _dragging = -1;
            handle.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            CornersChanged?.Invoke(this, [.. _points]);
        }
    }
}
