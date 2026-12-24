using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;
using PreviewClone.App.Scene3D;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.App.Views;

/// <summary>
/// The 3D page of the Export sheet (M4-DESIGN §9): USD / USDA / USDC / USDZ (unpack to folder, ASCII or binary, texture and
/// geometry compression, the non-standard-conversion warning), a still image (PNG / JPEG / HEIC / TIFF / EXR), a frame
/// sequence, an MP4 / MOV movie, a one-page PDF and a spatial HEIC from an Immersive camera. Targets the PC cannot write are
/// disabled with the reason; the export runs with a progress sheet that can cancel it.
/// </summary>
internal static class Export3DSheet
{
    private static readonly (Scene3DExportTarget Target, string Key, string Label)[] Targets =
    [
        (Scene3DExportTarget.Usd, "usd", "USD Scene"),
        (Scene3DExportTarget.Image, "image", "Image"),
        (Scene3DExportTarget.ImageSequence, "sequence", "Image Sequence"),
        (Scene3DExportTarget.Movie, "movie", "Movie"),
        (Scene3DExportTarget.Pdf, "pdf", "PDF"),
        (Scene3DExportTarget.SpatialPhoto, "spatial", "Spatial Photo (HEIC)"),
    ];

    private static readonly (UsdFileFormat Format, string Label, string Extension)[] UsdFormats =
    [
        (UsdFileFormat.Usd, "USD", ".usd"),
        (UsdFileFormat.Usda, "USDA (text)", ".usda"),
        (UsdFileFormat.Usdc, "USDC (binary)", ".usdc"),
        (UsdFileFormat.Usdz, "USDZ (package)", ".usdz"),
    ];

    /// <summary>Shows the sheet and runs the export the user chose.</summary>
    /// <param name="root">The XAML root of the document window.</param>
    /// <param name="host">The shell host (save picker, messages).</param>
    /// <param name="export">The 3D export service.</param>
    /// <param name="view">The 3D document view (session, camera, appearance).</param>
    /// <param name="renderers">The renderer factory (Raytracer availability), or <see langword="null"/>.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="initialTarget">The target key to preselect, or <see langword="null"/>.</param>
    /// <returns>The result once the sheet has closed, or <see langword="null"/> when nothing was exported.</returns>
    public static async Task<Scene3DExportResult?> ShowAsync(XamlRoot root, IShellHost host, IScene3DExportService export, Scene3DDocumentView view, IScene3DRendererFactory? renderers, ILogger logger, string? initialTarget)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(logger);
        var culture = CultureInfo.CurrentCulture;
        var session = view.Session;
        var snapshot = view.Snapshot;
        var stage = snapshot.StageInfo;
        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        var secondary = ThemeResources.Brush(panel, "SecondaryTextBrush");

        // Availability of every target (unavailable ones stay listed, disabled, with the reason).
        var immersive = snapshot.Cameras.Where(c => c.Kind == CameraKind.Immersive).ToArray();
        var availability = new Scene3DExportAvailability[Targets.Length];
        for (var i = 0; i < Targets.Length; i++)
        {
            var target = Targets[i].Target;
            availability[i] = export.GetAvailability(target, session);
            if (availability[i].IsAvailable && target is Scene3DExportTarget.ImageSequence or Scene3DExportTarget.Movie && !stage.HasTimeRange)
            {
                availability[i] = Scene3DExportAvailability.Unavailable("The scene is not animated (it has no time range).");
            }
            else if (availability[i].IsAvailable && target == Scene3DExportTarget.SpatialPhoto && immersive.Length == 0)
            {
                availability[i] = Scene3DExportAvailability.Unavailable("Add an Immersive camera first (Cameras sidebar › +).");
            }
        }

        var name = new TextBox { Text = Path.GetFileNameWithoutExtension(view.Document.DisplayName), Width = 300 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(name, "Export As");
        var targetBox = new ComboBox { Width = 300 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(targetBox, "Export format");
        for (var i = 0; i < Targets.Length; i++)
        {
            var content = new StackPanel { Spacing = 1 };
            content.Children.Add(new TextBlock { Text = Targets[i].Label });
            if (availability[i].Reason is { } reason)
            {
                content.Children.Add(new TextBlock { Text = reason, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 250, Foreground = secondary });
            }

            var item = new ComboBoxItem { Content = content, Tag = i, IsEnabled = availability[i].IsAvailable };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, Targets[i].Label);
            if (availability[i].Reason is { } tip)
            {
                ToolTipService.SetToolTip(item, tip);
            }

            targetBox.Items.Add(item);
        }

        var preferred = Array.FindIndex(Targets, t => string.Equals(t.Key, initialTarget, StringComparison.OrdinalIgnoreCase));
        targetBox.SelectedIndex = preferred >= 0 && availability[preferred].IsAvailable ? preferred : Math.Max(0, Array.FindIndex(availability, a => a.IsAvailable));
        Scene3DExportTarget Target() => Targets[Math.Clamp(targetBox.SelectedIndex, 0, Targets.Length - 1)].Target;

        // USD options.
        var usdFormat = new ComboBox { Width = 200 };
        foreach (var (_, label, _) in UsdFormats)
        {
            usdFormat.Items.Add(label);
        }

        usdFormat.SelectedIndex = 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(usdFormat, "USD format");
        var ascii = new RadioButton { Content = "ASCII", GroupName = "UsdEncoding", MinWidth = 0 };
        var binary = new RadioButton { Content = "Binary", GroupName = "UsdEncoding", IsChecked = true, MinWidth = 0 };
        var encoding = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { ascii, binary } };
        var unpack = new CheckBox { Content = "Unpack to folder" };
        ToolTipService.SetToolTip(unpack, "Also writes the package contents (layer and textures) to a folder next to the .usdz.");
        var compressTextures = new CheckBox { Content = "Compress Textures" };
        var compressGeometry = new CheckBox { Content = "Compress Geometry" };
        var conversion = export.GetUsdConversionWarning(session);
        var warning = new TextBlock { Text = conversion ?? string.Empty, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 320, Foreground = secondary };
        UsdFileFormat UsdFormat() => UsdFormats[Math.Clamp(usdFormat.SelectedIndex, 0, UsdFormats.Length - 1)].Format;

        // Render options (image, sequence, movie, PDF, spatial photo).
        var camera = new ComboBox { Width = 300 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(camera, "Camera");
        var width = new NumberBox { Width = 96, Minimum = 16, Maximum = Scene3DRenderSettings.MaxDimension, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var height = new NumberBox { Width = 96, Minimum = 16, Maximum = Scene3DRenderSettings.MaxDimension, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(width, "Width");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(height, "Height");
        var size = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { width, new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center }, height, new TextBlock { Text = "pixels", VerticalAlignment = VerticalAlignment.Center, Foreground = secondary } } };
        var renderer = new ComboBox { Width = 300 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(renderer, "Renderer");
        string? raytracerReason = null;
        var raytracerAvailable = renderers?.IsAvailable(RendererBackend3D.Raytracer, out raytracerReason) == true;
        renderer.Items.Add(new ComboBoxItem { Content = $"Current renderer ({BackendLabel(view.Backend)})" });
        foreach (var quality in new[] { RaytraceQuality.Draft, RaytraceQuality.Good, RaytraceQuality.Best })
        {
            var item = new ComboBoxItem { Content = $"Raytracer — {quality} quality", IsEnabled = raytracerAvailable, Tag = quality };
            if (!raytracerAvailable)
            {
                ToolTipService.SetToolTip(item, raytracerReason ?? "The raytracer is not available on this PC.");
            }

            renderer.Items.Add(item);
        }

        renderer.SelectedIndex = 0;
        var transparent = new CheckBox { Content = "Transparent background" };
        var imageFormat = new ComboBox { Width = 200 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(imageFormat, "Image format");
        foreach (var id in export.StillImageFormats)
        {
            var formatAvailability = export.GetImageFormatAvailability(id);
            var item = new ComboBoxItem { Content = ImageLabel(id), Tag = id, IsEnabled = formatAvailability.IsAvailable };
            if (formatAvailability.Reason is { } reason)
            {
                ToolTipService.SetToolTip(item, reason);
            }

            imageFormat.Items.Add(item);
        }

        imageFormat.SelectedIndex = Math.Max(0, imageFormat.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => i.IsEnabled));
        string ImageId() => (imageFormat.SelectedItem as ComboBoxItem)?.Tag as string ?? WellKnownFormatIds.Png;
        var quality2 = new Slider { Minimum = 0, Maximum = 100, Value = 90, Width = 200, StepFrequency = 1 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(quality2, "Quality");

        // Time range (sequence and movie).
        NumberBox TimeBox(string label, double value)
        {
            var box = new NumberBox { Width = 96, Value = value, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, SmallChange = 1, LargeChange = 10 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
            return box;
        }

        var start = TimeBox("Start", stage.HasTimeRange ? stage.StartTimeCode : 0);
        var end = TimeBox("End", stage.HasTimeRange ? stage.EndTimeCode : 0);
        var step = TimeBox("Step", 1);
        step.Minimum = 0.01;
        var range = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { start, new TextBlock { Text = "to", VerticalAlignment = VerticalAlignment.Center }, end } };
        var container = new ComboBox { Width = 200, Items = { "MP4 (H.264)", "MOV (H.264, QuickTime)" }, SelectedIndex = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, "Container");
        var stageFps = stage.TimeCodesPerSecond;
        var fps = new ComboBox { Width = 200, Items = { string.Format(culture, "Stage ({0:0.##} fps)", stageFps), "24 fps", "25 fps", "30 fps", "60 fps" }, SelectedIndex = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(fps, "Frame rate");
        var bitrate = new ComboBox { Width = 200, Items = { "Low", "Medium", "High" }, SelectedIndex = 1 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bitrate, "Bitrate");
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Foreground = secondary };

        void FillCameras()
        {
            var spatial = Target() == Scene3DExportTarget.SpatialPhoto;
            var selected = (camera.SelectedItem as ComboBoxItem)?.Tag as string;
            camera.Items.Clear();
            if (!spatial)
            {
                camera.Items.Add(new ComboBoxItem { Content = "Viewport camera", Tag = null });
            }

            foreach (var c in spatial ? immersive : snapshot.Cameras.ToArray())
            {
                var label = ScenePath.GetName(c.Path) + (c.Kind == CameraKind.Immersive ? " (Immersive)" : string.Empty);
                camera.Items.Add(new ComboBoxItem { Content = label, Tag = c.Path });
            }

            var index = camera.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => Equals(i.Tag, selected));
            if (index < 0 && !spatial && !view.ViewState.IsViewportCameraActive)
            {
                index = camera.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => Equals(i.Tag, view.ActiveCameraPath));
            }

            camera.SelectedIndex = Math.Max(0, index);
        }

        string? CameraPath() => (camera.SelectedItem as ComboBoxItem)?.Tag as string;

        void ApplyCameraSize()
        {
            if (CameraPath() is { } path && snapshot.Cameras.FirstOrDefault(c => c.Path == path) is { } scene)
            {
                width.Value = Math.Min(scene.ResolutionWidth, Scene3DRenderSettings.MaxDimension);
                height.Value = Math.Min(scene.ResolutionHeight, Scene3DRenderSettings.MaxDimension);
            }
            else
            {
                width.Value = Math.Clamp(Math.Round(view.ViewportPixels.Width), 16, Scene3DRenderSettings.MaxDimension);
                height.Value = Math.Clamp(Math.Round(view.ViewportPixels.Height), 16, Scene3DRenderSettings.MaxDimension);
            }
        }

        // Layout.
        panel.Children.Add(Row("Export As:", name));
        panel.Children.Add(Row("Format:", targetBox));
        var usdRows = new[] { Row("USD format:", usdFormat), Row("Encoding:", encoding), Row(string.Empty, unpack), Row(string.Empty, compressTextures), Row(string.Empty, compressGeometry), Row(string.Empty, warning) };
        var imageRow = Row("Image format:", imageFormat);
        var qualityRow = Row("Quality:", quality2);
        var cameraRow = Row("Camera:", camera);
        var sizeRow = Row("Size:", size);
        var rendererRow = Row("Renderer:", renderer);
        var transparentRow = Row(string.Empty, transparent);
        var rangeRow = Row("Time codes:", range);
        var stepRow = Row("Step:", step);
        var containerRow = Row("Container:", container);
        var fpsRow = Row("Frame rate:", fps);
        var bitrateRow = Row("Bitrate:", bitrate);
        foreach (var row in usdRows)
        {
            panel.Children.Add(row);
        }

        foreach (var row in new[] { imageRow, qualityRow, containerRow, cameraRow, sizeRow, rendererRow, transparentRow, rangeRow, stepRow, fpsRow, bitrateRow })
        {
            panel.Children.Add(row);
        }

        panel.Children.Add(Row(string.Empty, note));

        var dialog = new ContentDialog
        {
            Title = "Export",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            PrimaryButtonText = "Save…",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        void Update()
        {
            var target = Target();
            var available = availability[Math.Clamp(targetBox.SelectedIndex, 0, Targets.Length - 1)].IsAvailable;
            var isUsd = target == Scene3DExportTarget.Usd;
            var rendered = !isUsd;
            var still = target is Scene3DExportTarget.Image or Scene3DExportTarget.ImageSequence;
            var format = UsdFormat();
            usdRows[0].Visibility = Show(isUsd);
            usdRows[1].Visibility = Show(isUsd && format == UsdFileFormat.Usd);
            usdRows[2].Visibility = Show(isUsd && format == UsdFileFormat.Usdz);
            usdRows[3].Visibility = Show(isUsd);
            usdRows[4].Visibility = Show(isUsd);
            usdRows[5].Visibility = Show(isUsd && conversion is not null);
            imageRow.Visibility = Show(still);
            var lossy = ImageId() is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Heic;
            qualityRow.Visibility = Show((still && lossy) || target == Scene3DExportTarget.SpatialPhoto);
            containerRow.Visibility = Show(target == Scene3DExportTarget.Movie);
            cameraRow.Visibility = Show(rendered);
            sizeRow.Visibility = Show(rendered);
            rendererRow.Visibility = Show(rendered && target != Scene3DExportTarget.SpatialPhoto);
            var alphaCapable = ImageId() is WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.OpenExr;
            transparentRow.Visibility = Show(still && alphaCapable);
            rangeRow.Visibility = Show(target is Scene3DExportTarget.ImageSequence or Scene3DExportTarget.Movie);
            stepRow.Visibility = Show(target == Scene3DExportTarget.ImageSequence);
            fpsRow.Visibility = Show(target == Scene3DExportTarget.Movie);
            bitrateRow.Visibility = Show(target == Scene3DExportTarget.Movie);
            note.Text = target switch
            {
                Scene3DExportTarget.ImageSequence => "Frames are numbered name_0001, name_0002, … next to the chosen file.",
                Scene3DExportTarget.Movie => "Encoded with the Windows H.264 encoder (hardware when available).",
                Scene3DExportTarget.Pdf => "One page holding the rendered image at its aspect ratio.",
                Scene3DExportTarget.SpatialPhoto => "Left and right eyes are rendered from the Immersive camera and stored as a HEIF stereo pair.",
                _ => string.Empty,
            };
            note.Visibility = Show(note.Text.Length > 0);
            dialog.IsPrimaryButtonEnabled = available;
        }

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

        FillCameras();
        ApplyCameraSize();
        Update();
        targetBox.SelectionChanged += (_, _) =>
        {
            FillCameras();
            ApplyCameraSize();
            Update();
        };
        camera.SelectionChanged += (_, _) => ApplyCameraSize();
        usdFormat.SelectionChanged += (_, _) => Update();
        imageFormat.SelectionChanged += (_, _) => Update();
        Outcome? outcome = null;
        CancellationTokenSource? running = null;
        TaskCompletionSource<bool>? replaceAnswer = null;
        var finished = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true; // the sheet stays open and shows the export's progress
            if (replaceAnswer is { } answer)
            {
                answer.TrySetResult(true);
                return;
            }

            if (running is not null)
            {
                return;
            }

            if (Target() is Scene3DExportTarget.ImageSequence or Scene3DExportTarget.Movie && !(end.Value >= start.Value))
            {
                note.Text = "The end time code must not be before the start.";
                note.Visibility = Visibility.Visible;
                return;
            }

            try
            {
                await StartAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Starting the 3D export failed.");
                note.Text = "The export couldn’t start: " + ex.Message;
                note.Visibility = Visibility.Visible;
            }
        };
        dialog.Closing += (_, args) =>
        {
            if (replaceAnswer is { } answer)
            {
                args.Cancel = true; // Cancel / Esc on "Replace existing files?" goes back to the options
                answer.TrySetResult(false);
            }
            else if (running is { } cts && !finished)
            {
                args.Cancel = true; // Cancel / Esc while exporting stops the export; the sheet closes once it has stopped
                cts.Cancel();
            }
        };

        await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        if (outcome is { Title: { } title, Message: { } message })
        {
            await host.ShowMessageAsync(title, message).ConfigureAwait(true);
        }

        return outcome?.Result;

        // One ContentDialog can be open per window, so the sheet itself asks.
        async Task<bool> ConfirmReplaceAsync(IReadOnlyList<string> existing)
        {
            var (oldTitle, oldContent, oldPrimary, oldDefault) = (dialog.Title, dialog.Content, dialog.PrimaryButtonText, dialog.DefaultButton);
            replaceAnswer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Title = existing.Count == 1 ? "Replace 1 existing file?" : string.Format(culture, "Replace {0:N0} existing files?", existing.Count);
            dialog.Content = new TextBlock
            {
                Text = (existing.Count == 1
                    ? $"“{Path.GetFileName(existing[0])}” already exists in this folder."
                    : $"“{Path.GetFileName(existing[0])}” to “{Path.GetFileName(existing[^1])}” already exist in this folder.")
                    + " They are replaced once every frame has been rendered; cancelling the export keeps them.",
                TextWrapping = TextWrapping.Wrap,
                MinWidth = 460,
                MaxWidth = 460,
            };
            dialog.PrimaryButtonText = "Replace";
            dialog.DefaultButton = ContentDialogButton.Close; // Enter keeps the files
            try
            {
                return await replaceAnswer.Task.ConfigureAwait(true);
            }
            finally
            {
                replaceAnswer = null;
                (dialog.Title, dialog.Content, dialog.PrimaryButtonText, dialog.DefaultButton) = (oldTitle, oldContent, oldPrimary, oldDefault);
            }
        }

        async Task StartAsync()
        {
            var chosen = Target();
            var (extension, typeLabel) = chosen switch
            {
                Scene3DExportTarget.Usd => (UsdFormats[usdFormat.SelectedIndex].Extension, UsdFormats[usdFormat.SelectedIndex].Label),
                Scene3DExportTarget.Image or Scene3DExportTarget.ImageSequence => (ImageExtension(ImageId()), ImageLabel(ImageId())),
                Scene3DExportTarget.Movie => container.SelectedIndex == 1 ? (".mov", "QuickTime movie") : (".mp4", "MP4 movie"),
                Scene3DExportTarget.Pdf => (".pdf", "PDF document"),
                _ => (".heic", "Spatial photo (HEIC)"),
            };
            var path = await host.PickSavePathAsync(string.IsNullOrWhiteSpace(name.Text) ? "Untitled" : name.Text.Trim(), extension, typeLabel).ConfigureAwait(true);
            if (path is null)
            {
                return;
            }

            Scene3DRenderSettings Render()
            {
                var w = (int)Math.Clamp(double.IsFinite(width.Value) ? width.Value : 1920, 16, Scene3DRenderSettings.MaxDimension);
                var h = (int)Math.Clamp(double.IsFinite(height.Value) ? height.Value : 1080, 16, Scene3DRenderSettings.MaxDimension);
                // A stage without animation reports the default (non-finite) time code: render at the session time then.
                double? time = double.IsFinite(view.TimeCode) ? view.TimeCode : null;
                var settings = CameraPath() is { } cameraPath
                    ? Scene3DRenderSettings.FromSceneCamera(snapshot, cameraPath, time ?? (stage.HasTimeRange ? stage.StartTimeCode : 0)) with { Width = w, Height = h, TimeCode = time }
                    : new Scene3DRenderSettings(view.Orbit.Camera, w, h) { TimeCode = time };
                var raytrace = (renderer.SelectedItem as ComboBoxItem)?.Tag is RaytraceQuality q ? q : (RaytraceQuality?)null;
                return settings with
                {
                    Settings = view.Appearance,
                    Environment = view.EffectiveEnvironment,
                    Backend = raytrace is null ? view.Backend : RendererBackend3D.Raytracer,
                    Quality = raytrace ?? RaytraceQuality.Good,
                    TransparentBackground = transparent.IsChecked == true && transparentRow.Visibility == Visibility.Visible,
                    ShowGrid = false,
                };
            }

            double? FramesPerSecond() => fps.SelectedIndex switch
            {
                1 => 24,
                2 => 25,
                3 => 30,
                4 => 60,
                _ => null,
            };

            Func<IProgress<Scene3DExportProgress>, CancellationToken, Task<Scene3DExportResult>> run;
            Scene3DSequenceExportOptions? sequence = null;
            try
            {
                var imageOptions = chosen is Scene3DExportTarget.Image or Scene3DExportTarget.ImageSequence
                    ? new Scene3DImageExportOptions(ImageId(), Render()) { Quality = quality2.Value / 100.0 }
                    : null;
                if (chosen == Scene3DExportTarget.ImageSequence)
                {
                    // The picker only asked about the name template: the numbered files need their own question.
                    sequence = new Scene3DSequenceExportOptions(imageOptions!, start.Value, end.Value, step.Value);
                    var existing = await Task.Run(() => export.GetExistingSequenceFiles(path, sequence)).ConfigureAwait(true);
                    if (existing.Count > 0)
                    {
                        if (!await ConfirmReplaceAsync(existing).ConfigureAwait(true))
                        {
                            return;
                        }

                        sequence = sequence with { OverwriteExisting = true };
                    }
                }

                // The file name decides the USD flavour (the picker offers the chosen one; a typed extension wins).
                var usdTarget = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".usda" => UsdFileFormat.Usda,
                    ".usdc" => UsdFileFormat.Usdc,
                    ".usdz" => UsdFileFormat.Usdz,
                    ".usd" => UsdFileFormat.Usd,
                    _ => UsdFormat(),
                };
                run = chosen switch
                {
                    Scene3DExportTarget.Usd => (_, ct) => export.ExportUsdAsync(session, path, new UsdExportOptions(
                        usdTarget,
                        Flatten: true,
                        CompressTextures: compressTextures.IsChecked == true,
                        CompressGeometry: compressGeometry.IsChecked == true,
                        AsciiForUsd: usdTarget == UsdFileFormat.Usd && ascii.IsChecked == true,
                        UnpackToFolder: usdTarget == UsdFileFormat.Usdz && unpack.IsChecked == true), ct),
                    Scene3DExportTarget.Image => (p, ct) => export.ExportImageAsync(session, path, imageOptions!, p, ct),
                    Scene3DExportTarget.ImageSequence => (p, ct) => export.ExportImageSequenceAsync(session, path, sequence!, p, ct),
                    Scene3DExportTarget.Movie => (p, ct) => export.ExportMovieAsync(session, path, new Scene3DMovieExportOptions(container.SelectedIndex == 1 ? Scene3DMovieContainer.Mov : Scene3DMovieContainer.Mp4, Render())
                    {
                        StartTimeCode = start.Value,
                        EndTimeCode = end.Value,
                        FramesPerSecond = FramesPerSecond(),
                        Bitrate = (MovieBitratePreset)Math.Clamp(bitrate.SelectedIndex, 0, 2),
                    }, p, ct),
                    Scene3DExportTarget.Pdf => (p, ct) => export.ExportPdfAsync(session, path, new Scene3DPdfExportOptions(Render()), p, ct),
                    _ => (p, ct) => export.ExportSpatialPhotoAsync(session, path, new Scene3DSpatialPhotoExportOptions(Render()) { Quality = quality2.Value / 100.0 }, p, ct),
                };
            }
            catch (ArgumentException ex)
            {
                logger.LogWarning(ex, "3D-EXPORT settings rejected.");
                note.Text = "The export settings aren’t valid: " + ex.Message;
                note.Visibility = Visibility.Visible;
                return;
            }

            using var cts = new CancellationTokenSource();
            running = cts;
            try
            {
                outcome = await RunInSheetAsync(dialog, logger, path, chosen, run, cts.Token).ConfigureAwait(true);
            }
            finally
            {
                finished = true;
                running = null;
                dialog.Hide();
            }
        }
    }

    /// <summary>How an export ended: its result, and a message to show once the sheet has closed.</summary>
    private sealed record Outcome(Scene3DExportResult? Result, string? Title = null, string? Message = null);

    private static async Task<Outcome?> RunInSheetAsync(ContentDialog dialog, ILogger logger, string path, Scene3DExportTarget target, Func<IProgress<Scene3DExportProgress>, CancellationToken, Task<Scene3DExportResult>> run, CancellationToken ct)
    {
        // The options give way to the progress of the export inside the same sheet (one ContentDialog at a time).
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Width = 380, IsIndeterminate = true };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar, "Export progress");
        var status = new TextBlock { Text = target == Scene3DExportTarget.Usd ? "Writing the scene…" : "Rendering…", FontSize = 12 };
        dialog.Title = $"Exporting “{Path.GetFileName(path)}”";
        dialog.Content = new StackPanel { Spacing = 12, MinWidth = 460, Children = { status, bar } };
        dialog.IsPrimaryButtonEnabled = false;
        var progress = new Progress<Scene3DExportProgress>(p =>
        {
            bar.IsIndeterminate = false;
            bar.Value = p.Fraction;
            status.Text = p.TotalFrames > 1
                ? string.Format(CultureInfo.CurrentCulture, "Frame {0} of {1}", p.CompletedFrames, p.TotalFrames)
                : "Rendering…";
        });
        try
        {
            var result = await run(progress, ct).ConfigureAwait(true);
            logger.LogInformation("3D-EXPORT done target={Target} path={Path} files={Files} bytes={Bytes} frames={Frames} encoder={Encoder}", target, result.OutputPath, result.Files.Count, result.BytesWritten, result.FrameCount, result.EncoderName ?? "-");
            return result.Warnings.Count > 0
                ? new Outcome(result, $"“{Path.GetFileName(result.OutputPath)}” was exported with warnings.", string.Join(Environment.NewLine, result.Warnings))
                : new Outcome(result);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("3D-EXPORT cancelled target={Target} path={Path}", target, path);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "3D-EXPORT failed target={Target} path={Path}", target, path);
            return new Outcome(null, $"“{Path.GetFileName(path)}” couldn’t be exported.", Scene3DFailure.Describe(ex));
        }
    }

    private static string BackendLabel(RendererBackend3D backend) => backend switch
    {
        RendererBackend3D.OpenUsdStorm => "OpenUSD Storm",
        RendererBackend3D.Raytracer => "Raytracer",
        _ => "Direct3D 12 PBR",
    };

    private static string ImageLabel(string id) => id switch
    {
        WellKnownFormatIds.Png => "PNG",
        WellKnownFormatIds.Jpeg => "JPEG",
        WellKnownFormatIds.Heic => "HEIC",
        WellKnownFormatIds.Tiff => "TIFF",
        WellKnownFormatIds.OpenExr => "OpenEXR",
        _ => id.ToUpperInvariant(),
    };

    private static string ImageExtension(string id) => id switch
    {
        WellKnownFormatIds.Jpeg => ".jpg",
        WellKnownFormatIds.Heic => ".heic",
        WellKnownFormatIds.Tiff => ".tif",
        WellKnownFormatIds.OpenExr => ".exr",
        _ => ".png",
    };

    private static Grid Row(string label, FrameworkElement content)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["SheetLabelStyle"] });
        Grid.SetColumn(content, 1);
        content.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(content);
        return grid;
    }
}
