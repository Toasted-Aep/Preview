using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Forms;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Model;
using Windows.System;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;

namespace PreviewClone.App.Forms;

/// <summary>
/// Form Filling on the canvas (M3-DESIGN §6). Native AcroForm widgets get WinUI editors positioned over them (text with
/// multiline / comb / max length / password, check box, radio button, combo box, list box); values go through
/// <see cref="IFormFieldService"/> as undoable <see cref="FormFieldValueCommand"/>s and are saved with the document. Pages
/// without AcroForm widgets are scanned with <see cref="IVisionService.DetectFormFieldsAsync"/>: the detected fields get a
/// subtle accent outline, typing creates <see cref="FormTextItem"/>s (comb fields space characters per cell), check boxes
/// toggle a mark, and a double-click anywhere adds a manual text field at the baseline under the cursor. AutoFill and the
/// per-field suggestion chip use <see cref="AutoFillMatcher"/> with the profile from <see cref="IPersonalInfoStore"/>.
/// Editors follow zoom and scrolling; Tab / Shift+Tab move through the fields in widget (reading) order.
/// </summary>
internal sealed class FormFillingController : IDisposable
{
    private const double DetectionDpi = FormDetectOptions.RecommendedDpi;
    private const double ManualFieldHeight = 16;
    private const double ManualFieldWidth = 220;
    private readonly CanvasHost _canvas;
    private readonly EngineServices _engines;
    private readonly IFormFieldService? _forms;
    private readonly IVisionService _vision;
    private readonly ITextLayerProvider? _textLayers;
    private readonly IPersonalInfoStore? _profiles;
    private readonly ILogger _logger;
    private readonly XamlCanvas _layer = new() { RequestedTheme = ElementTheme.Light, Visibility = Visibility.Collapsed };
    private readonly XamlCanvas _boxLayer = new();
    private readonly XamlCanvas _editorLayer = new();
    private readonly Dictionary<string, FieldBox> _boxes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<PdfFormFieldInfo>> _acro = [];
    private readonly Dictionary<int, List<VirtualFormField>> _virtual = [];
    private readonly HashSet<int> _scanned = [];
    private List<FormSlot> _order = [];
    private PreviewDocument? _document;
    private CancellationTokenSource? _session;
    private bool _active;
    private bool _loaded;
    private bool _scanning;
    private bool _detectionUnavailable;
    private FormSlot? _editing;
    private FrameworkElement? _editor;
    private Button? _chip;
    private string? _editorOriginal;
    private bool _committing;
    private Task _pendingWrite = Task.CompletedTask;
    private PersonalInfoProfile? _profile;
    private string _status = DefaultStatus;
    private DateTime _statusHoldUntil;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="FormFillingController"/> class.</summary>
    /// <param name="canvas">The canvas host.</param>
    /// <param name="engines">The engine services (PDF handle).</param>
    /// <param name="forms">The AcroForm service, or <see langword="null"/> when the PDF engine has none.</param>
    /// <param name="vision">The vision service (flat-form detection).</param>
    /// <param name="textLayers">The text-layer provider (labels of detected fields), or <see langword="null"/>.</param>
    /// <param name="profiles">The personal information store (AutoFill), or <see langword="null"/>.</param>
    /// <param name="logger">The logger.</param>
    public FormFillingController(CanvasHost canvas, EngineServices engines, IFormFieldService? forms, IVisionService vision, ITextLayerProvider? textLayers, IPersonalInfoStore? profiles, ILogger logger)
    {
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _forms = forms;
        _vision = vision ?? throw new ArgumentNullException(nameof(vision));
        _textLayers = textLayers;
        _profiles = profiles;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _layer.Children.Add(_boxLayer);
        _layer.Children.Add(_editorLayer);
        _canvas.AddInteractiveLayer(_layer);
        _canvas.ViewProjected += OnViewProjected;
        _canvas.SizeChanged += (_, _) => UiThread.Guard(Reposition);
        _canvas.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnCanvasDoubleTapped), true);
        PersonalInfoEvents.Changed += OnPersonalInfoChanged;
    }

    /// <summary>Raised when <see cref="StatusText"/> changed.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Raised when the user clicks a signature place (AcroForm /Sig widget or detected signature line).</summary>
    public event EventHandler<SignatureFieldRequest>? SignatureFieldRequested;

    /// <summary>Raised (UI thread) with the page index after a field write changed a page's rendering (thumbnail refresh).</summary>
    public event EventHandler<int>? PageContentChanged;

    /// <summary>Gets the guidance text of the Form Filling row.</summary>
    public string StatusText => _status;

    /// <summary>Gets a value indicating whether Form Filling is active on a PDF.</summary>
    public bool IsActive => _active && _document is { Kind: DocumentKind.Pdf };

    /// <summary>Gets the fillable slots known so far, in Tab order.</summary>
    public IReadOnlyList<FormSlot> Slots => _order;

    /// <summary>Gets the slot being edited, or <see langword="null"/>.</summary>
    public FormSlot? EditingSlot => _editing;

    private static string DefaultStatus => "Form Filling — click a highlighted field to type into it.";

    /// <summary>Shows <paramref name="document"/> (fields are reloaded when Form Filling is active).</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    public void SetDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(document, _document))
        {
            return;
        }

        CloseEditor(commit: true);
        _document = document;
        Reset();
        if (IsActive)
        {
            StartSession();
        }
    }

    /// <summary>Turns Form Filling on or off (the Form Filling row).</summary>
    /// <param name="active">Whether the row is open.</param>
    public void SetActive(bool active)
    {
        if (active == _active)
        {
            return;
        }

        _active = active;
        if (!active)
        {
            CloseEditor(commit: true);
            Reset();
            _layer.Visibility = Visibility.Collapsed;
            return;
        }

        _profile = null;
        if (IsActive)
        {
            StartSession();
        }
    }

    /// <summary>Waits until the AcroForm fields are loaded and the displayed flat pages are scanned (screenshot switches).</summary>
    /// <param name="timeout">The longest wait.</param>
    /// <returns>A task that completes when loading finished or the timeout elapsed.</returns>
    public async Task WaitForFieldsAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && (!_loaded || _scanning || PagesToScan().Any()))
        {
            await Task.Delay(100).ConfigureAwait(true);
        }
    }

    /// <summary>Opens the editor of a slot (or toggles a check box / opens the Sign menu for a signature place).</summary>
    /// <param name="slot">The slot.</param>
    public void Activate(FormSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (slot.IsSignature)
        {
            if (_boxes.TryGetValue(slot.Key, out var box))
            {
                SignatureFieldRequested?.Invoke(this, new SignatureFieldRequest(slot.PageIndex, slot.Bounds, box));
            }

            return;
        }

        if (slot.IsCheck)
        {
            CloseEditor(commit: true);
            _pendingWrite = ToggleAsync(slot);
            return;
        }

        BeginEdit(slot);
    }

    /// <summary>
    /// Commits the open editor (as leaving the field does) and waits until the last field write — including a check box toggle
    /// in flight — reached the document. Called before Save and before the close check.
    /// </summary>
    /// <returns>A task that completes when the document holds every typed value.</returns>
    public async Task CommitPendingEditAsync()
    {
        CloseEditor(commit: true);
        try
        {
            await _pendingWrite.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "A pending form field write failed before saving.");
        }
    }

    /// <summary>Types a value into a slot as if the user typed it and committed (screenshot switches).</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="text">The text.</param>
    /// <returns>A task that completes when the value is written.</returns>
    public Task FillAsync(FormSlot slot, string text) => CommitTextAsync(slot, text);

    /// <summary>Replaces the text of the open text editor without committing it (screenshot switches).</summary>
    /// <param name="text">The text.</param>
    public void TypeIntoEditor(string text)
    {
        if (_editor is TextBox box)
        {
            box.Text = box.AcceptsReturn ? text : text.ReplaceLineEndings(" ");
            box.SelectionStart = box.Text.Length;
        }
    }

    /// <summary>
    /// AutoFill: fills every empty text field whose label matches the personal information profile confidently, as one undo
    /// step ("AutoFill").
    /// </summary>
    /// <returns>The outcome.</returns>
    public async Task<AutoFillOutcome> AutoFillAsync()
    {
        CloseEditor(commit: true);
        if (_document is not { } doc || _order.Count == 0)
        {
            return new AutoFillOutcome(AutoFillOutcomeKind.NoFields, 0);
        }

        var profile = await LoadProfileAsync(force: true).ConfigureAwait(true);
        if (profile is null || profile.IsEmpty)
        {
            return new AutoFillOutcome(AutoFillOutcomeKind.NoProfile, 0);
        }

        if (!ReferenceEquals(doc, _document))
        {
            return new AutoFillOutcome(AutoFillOutcomeKind.NothingMatched, 0); // The fields are those of another document by now.
        }

        // Only fields the user can see: never hidden/NoView, zero-size, password or off-page widgets (a crafted form could
        // otherwise collect the profile in fields nobody looks at).
        var empty = _order.Where(s => s.IsTextLike && (s.Acro is not { } a || (a.AcceptsAutoFill && IsMostlyOnPage(doc, s))) && string.IsNullOrEmpty(CurrentText(s))).ToList();
        var suggestions = AutoFillMatcher.SuggestAll(empty.Select(s => new AutoFillField(s.Key, s.Label, s.AlternateLabel)), profile, CultureInfo.CurrentCulture);
        var commands = new List<IDocumentCommand>();
        var flat = new List<(VirtualFormField Field, string? Text)>();
        foreach (var suggestion in suggestions)
        {
            var slot = empty.First(s => s.Key == suggestion.FieldId);
            if (slot.Acro is { } acro && CreateAcroCommand(doc, acro, FormFieldValue.FromText(suggestion.Value)) is { } command)
            {
                commands.Add(command);
            }
            else if (slot.Virtual is { } field)
            {
                flat.Add((field, suggestion.Value));
            }
        }

        if (flat.Count > 0 && doc.Overlay is OverlaySceneGraph graph
            && OverlayCommands.FillFormFields(graph, flat, PageIdOf, null, "AutoFill") is { } fill)
        {
            commands.Add(fill);
        }

        if (commands.Count == 0)
        {
            return new AutoFillOutcome(AutoFillOutcomeKind.NothingMatched, 0);
        }

        await doc.UndoStack.ExecuteAsync(commands.Count == 1 && flat.Count > 0 ? commands[0] : new CompositeCommand("AutoFill", commands)).ConfigureAwait(true);
        ShowMessage(suggestions.Count == 1 ? "AutoFill filled 1 field. Undo (Ctrl+Z) removes it." : $"AutoFill filled {suggestions.Count} fields. Undo (Ctrl+Z) removes them.");
        Reposition();
        return new AutoFillOutcome(AutoFillOutcomeKind.Filled, suggestions.Count);
    }

    /// <summary>Shows a message in the row for a few seconds (page guidance does not replace it meanwhile).</summary>
    /// <param name="text">The message.</param>
    public void ShowMessage(string text)
    {
        SetStatus(text);
        _statusHoldUntil = DateTime.UtcNow.AddSeconds(8);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        PersonalInfoEvents.Changed -= OnPersonalInfoChanged;
        _canvas.ViewProjected -= OnViewProjected;
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
    }

    // ---------------------------------------------------------------- loading

    private void Reset()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        _acro.Clear();
        _virtual.Clear();
        _scanned.Clear();
        _order = [];
        _loaded = false;
        _scanning = false;
        _detectionUnavailable = false;
        _boxes.Clear();
        _boxLayer.Children.Clear();
        SetStatus(DefaultStatus);
    }

    private void StartSession()
    {
        Reset();
        _layer.Visibility = Visibility.Visible;
        var cts = _session = new CancellationTokenSource();
        _ = LoadAsync(_document!, cts.Token);
    }

    private async Task LoadAsync(PreviewDocument document, CancellationToken ct)
    {
        try
        {
            SetStatus("Form Filling — looking for fields…");
            if (_forms is not null && _engines.GetPdfHandle(document) is { } handle)
            {
                var fields = await _forms.GetFieldsAsync(handle, null, ct).ConfigureAwait(true);
                foreach (var group in fields.GroupBy(f => f.PageIndex))
                {
                    _acro[group.Key] = [.. group];
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Reading the AcroForm fields failed; only flat-form detection is available.");
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        _loaded = true;
        RebuildOrder();
        UpdateStatus();
        Reposition();
        await ScanDisplayedPagesAsync(ct).ConfigureAwait(true);
    }

    private IEnumerable<int> PagesToScan()
        => !_loaded || _detectionUnavailable || _document is not { Payload: PdfDocState pdf }
            ? []
            : _canvas.DisplayedPageIndices.Where(p => p >= 0 && p < pdf.PageCount && !_scanned.Contains(p) && !_acro.ContainsKey(p));

    private async Task ScanDisplayedPagesAsync(CancellationToken ct)
    {
        if (_scanning || _document is not { } document)
        {
            return;
        }

        _scanning = true;
        try
        {
            while (!ct.IsCancellationRequested && PagesToScan().FirstOrDefault(-1) is var page and >= 0)
            {
                _scanned.Add(page);
                SetStatus("Form Filling — looking for fields on this page…");
                var fields = await DetectAsync(document, page, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _virtual.TryGetValue(page, out var existing);
                var manual = existing?.Where(f => f.Origin == VirtualFormFieldOrigin.Manual).ToList() ?? [];
                _virtual[page] = [.. fields, .. manual];
                RebuildOrder();
                UpdateStatus();
                Reposition();
            }
        }
        finally
        {
            _scanning = false;
        }
    }

    private async Task<IReadOnlyList<VirtualFormField>> DetectAsync(PreviewDocument document, int page, CancellationToken ct)
    {
        if (_engines.GetPdfHandle(document) is not { } handle)
        {
            return [];
        }

        try
        {
            var geometry = await handle.GetPageGeometryAsync(page, ct).ConfigureAwait(true);
            var raster = await handle.RenderAsync(new PdfRenderRequest(page, DetectionDpi / 72.0, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct).ConfigureAwait(true);
            var toDocument = OcrGeometry.PagePixelsToPoints(geometry, raster.Width, raster.Height);
            var options = new FormDetectOptions(DetectionDpi, DetectionDpi);
            IReadOnlyList<DetectedFormField> detected;
            if (_textLayers is not null)
            {
                // Native text gives exact labels without OCR (the text layer falls back to OCR on scanned pages).
                IReadOnlyList<OcrLine>? lines = null; // null: the Vision service recognises the page itself.
                try
                {
                    var layer = await _textLayers.GetTextLayerAsync(document, page, ct).ConfigureAwait(true);
                    lines = OcrGeometry.TransformLines(layer.Lines, OcrGeometry.PagePointsToPixels(geometry, raster.Width, raster.Height));
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    _logger.LogDebug(ex, "No text layer for the labels of page {Page}.", page + 1);
                }

                detected = await _vision.DetectFormFieldsAsync(raster, options with { TextLines = lines }, ct).ConfigureAwait(true);
            }
            else
            {
                detected = await _vision.DetectFormFieldsAsync(raster, options, ct).ConfigureAwait(true);
            }

            var graph = document.Overlay as OverlaySceneGraph;
            var result = new List<VirtualFormField>(detected.Count);
            foreach (var field in detected)
            {
                var candidate = VirtualFormField.FromDetected(field, page, toDocument);

                // Native text on the same row, left of the field, is the most reliable label ("Name", "E-mail:"); the
                // detector's choice (nearest text left or above) stays the fallback, e.g. check boxes labelled on the right.
                if (candidate.Kind != DetectedFormFieldKind.Checkbox && NearbyLabel(page, candidate.Bounds) is { } rowLabel)
                {
                    candidate = candidate with { Label = rowLabel };
                }

                // A value typed earlier (FormTextItem of a field detected in this session) keeps belonging to its field.
                var owner = graph?.Items.OfType<FormTextItem>().FirstOrDefault(i => i.PageIndex == page && i.FieldId is not null && Overlap(i.Rect, candidate.Bounds) > 0.5);
                result.Add(owner?.FieldId is { } id ? candidate with { Id = id } : candidate);
            }

            _logger.LogInformation("Flat-form detection found {Count} field(s) on page {Page}.", result.Count, page + 1);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (NotSupportedException ex)
        {
            _detectionUnavailable = true;
            _logger.LogInformation(ex, "Flat-form detection is not available in this build.");
            return [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Flat-form detection failed on page {Page}.", page + 1);
            return [];
        }
    }

    private static double Overlap(RectD a, RectD b)
    {
        var i = a.Normalize().Intersect(b.Normalize());
        var union = (a.Width * a.Height) + (b.Width * b.Height) - (i.Width * i.Height);
        return i.IsEmpty || union <= 0 ? 0 : i.Width * i.Height / union;
    }

    /// <summary>Returns whether at least half of a field's area lies inside its page's visible box (crop box, else media box).</summary>
    private static bool IsMostlyOnPage(PreviewDocument doc, FormSlot slot)
    {
        if (doc.Payload is not PdfDocState pdf || slot.PageIndex < 0 || slot.PageIndex >= pdf.PageCount)
        {
            return false;
        }

        var geometry = pdf.PageOrder[slot.PageIndex].Geometry;
        var box = (geometry.CropBox ?? geometry.MediaBox).Normalize();
        var bounds = slot.Bounds.Normalize();
        var area = bounds.Width * bounds.Height;
        if (area <= 0)
        {
            return false;
        }

        var inside = bounds.IntersectsWith(box) ? bounds.Intersect(box) : default;
        return inside.Width * inside.Height >= area * 0.5;
    }

    private void RebuildOrder()
    {
        var order = new List<FormSlot>();
        foreach (var page in _acro.Keys.Union(_virtual.Keys).Order())
        {
            if (_acro.TryGetValue(page, out var widgets))
            {
                order.AddRange(widgets.Where(w => w.Kind != PdfFormFieldKind.PushButton && !w.IsHidden).Select(w => new FormSlot(FormSlot.KeyOf(w), page, w.Bounds.Normalize(), w, null)));
            }

            if (_virtual.TryGetValue(page, out var fields))
            {
                // Reading order on a y-up page: top to bottom (rows within half a field height), then left to right.
                order.AddRange(fields
                    .OrderByDescending(f => Math.Round(f.Bounds.Bottom / Math.Max(4, f.Bounds.Height * 0.5)))
                    .ThenBy(f => f.Bounds.X)
                    .Select(f => new FormSlot(f.Id.ToString("N"), page, f.Bounds, null, f)));
            }
        }

        _order = order;
    }

    private void UpdateStatus()
    {
        if (DateTime.UtcNow < _statusHoldUntil)
        {
            return;
        }

        var page = _canvas.CurrentPageIndex;
        if (_acro.Count > 0)
        {
            SetStatus(_acro.ContainsKey(page) || !_virtual.ContainsKey(page)
                ? "Click a field to fill it in. Tab moves to the next field."
                : FlatStatus(page));
            return;
        }

        SetStatus(_detectionUnavailable
            ? "Field detection is unavailable. Double-click where you want to type."
            : _scanned.Contains(page) ? FlatStatus(page) : "Form Filling — looking for fields…");
    }

    private string FlatStatus(int page)
    {
        var count = _virtual.TryGetValue(page, out var fields) ? fields.Count(f => f.Origin == VirtualFormFieldOrigin.Detected) : 0;
        return count switch
        {
            0 => "No fields found on this page. Double-click where you want to type.",
            1 => "Found 1 field. Click it to type; double-click anywhere to add a text field.",
            _ => $"Found {count} fields. Click one to type; double-click anywhere to add a text field.",
        };
    }

    private void SetStatus(string text)
    {
        if (!string.Equals(text, _status, StringComparison.Ordinal))
        {
            _status = text;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<PersonalInfoProfile?> LoadProfileAsync(bool force)
    {
        if (_profiles is null)
        {
            return null;
        }

        if (_profile is not null && !force)
        {
            return _profile;
        }

        try
        {
            _profile = await _profiles.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The personal information profile could not be read.");
            _profile = PersonalInfoProfile.Empty;
        }

        return _profile;
    }

    private void OnPersonalInfoChanged(object? sender, EventArgs e) => _profile = null;

    private Guid? PageIdOf(int page) => _document?.Payload is PdfDocState pdf && page >= 0 && page < pdf.PageCount ? pdf.PageOrder[page].Id : null;

    // ---------------------------------------------------------------- values

    private string? CurrentText(FormSlot slot)
    {
        if (slot.Acro is { } acro)
        {
            return acro.Value;
        }

        return _document?.Overlay is OverlaySceneGraph graph && slot.Virtual is { } field
            ? graph.Items.OfType<FormTextItem>().FirstOrDefault(i => i.FieldId == field.Id)?.Text
            : null;
    }

    private FormValueEditCommand? CreateAcroCommand(PreviewDocument document, PdfFormFieldInfo field, FormFieldValue value)
    {
        if (_forms is null || _engines.GetPdfHandle(document) is not { } handle || !value.AppliesTo(field.Kind) || !field.IsEditable)
        {
            return null;
        }

        return new FormValueEditCommand(new FormFieldValueCommand(_forms, handle, field, value), page => UiThread.Post(() => _ = RefreshPageAsync(document, page)));
    }

    private async Task RefreshPageAsync(PreviewDocument document, int page)
    {
        if (!ReferenceEquals(document, _document) || document.IsDisposed)
        {
            return;
        }

        _canvas.InvalidateContent();
        PageContentChanged?.Invoke(this, page);
        if (_forms is null || !_active || _engines.GetPdfHandle(document) is not { } handle)
        {
            return;
        }

        try
        {
            var fresh = await _forms.GetFieldsAsync(handle, page).ConfigureAwait(true);
            if (!ReferenceEquals(document, _document))
            {
                return;
            }

            _acro[page] = [.. fresh];
            var editingKey = _editing?.Key;
            RebuildOrder();
            if (editingKey is not null && _order.FirstOrDefault(s => s.Key == editingKey) is { } current)
            {
                _editing = current;
            }

            Reposition();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Refreshing the fields of page {Page} failed.", page + 1);
        }
    }

    private async Task ExecuteAsync(IDocumentCommand? command)
    {
        if (command is null || _document is not { } document)
        {
            return;
        }

        try
        {
            await document.UndoStack.ExecuteAsync(command).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Writing a form value failed.");
            ShowMessage("That value could not be written to the form.");
        }

        Reposition();
    }

    private Task CommitTextAsync(FormSlot slot, string text)
    {
        if (string.Equals(CurrentText(slot) ?? string.Empty, text, StringComparison.Ordinal) || _document is not { } document)
        {
            return Task.CompletedTask;
        }

        if (slot.Acro is { } acro)
        {
            var value = acro.Kind == PdfFormFieldKind.ListBox ? FormFieldValue.FromSelection(text.Length == 0 ? [] : [text]) : FormFieldValue.FromText(text);
            return ExecuteAsync(CreateAcroCommand(document, acro, value));
        }

        return slot.Virtual is { } field && document.Overlay is OverlaySceneGraph graph
            ? ExecuteAsync(OverlayCommands.FillFormField(graph, field, text, PageIdOf(field.PageIndex)))
            : Task.CompletedTask;
    }

    private Task ToggleAsync(FormSlot slot)
    {
        if (_document is not { } document)
        {
            return Task.CompletedTask;
        }

        if (slot.Acro is { } acro)
        {
            var isChecked = acro.IsChecked ?? false;
            if (acro.Kind == PdfFormFieldKind.RadioButton && isChecked && acro.Flags.HasFlag(PdfFormFieldFlags.NoToggleToOff))
            {
                return Task.CompletedTask;
            }

            return ExecuteAsync(CreateAcroCommand(document, acro, FormFieldValue.FromChecked(!isChecked)));
        }

        if (slot.Virtual is { } field && document.Overlay is OverlaySceneGraph graph)
        {
            var isMarked = !string.IsNullOrEmpty(CurrentText(slot));
            return ExecuteAsync(OverlayCommands.FillFormField(graph, field, isMarked ? string.Empty : null, PageIdOf(field.PageIndex)));
        }

        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- input

    private void OnCanvasDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (!IsActive || _document is not { Payload: PdfDocState pdf } || IsInsideLayerChild(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var dip = e.GetPosition(_canvas);
        if (dip.Y < _canvas.TopInset)
        {
            return;
        }

        var scale = _canvas.PixelScale;
        var screen = new PointD(dip.X * scale, dip.Y * scale);
        if (_canvas.HitTestPage(screen) is not { } page || page < 0 || page >= pdf.PageCount || _canvas.GetMapper(page) is not { } mapper)
        {
            return;
        }

        var ppu = PixelsPerUnit(mapper);
        var pageBox = pdf.GetEffectiveGeometry(pdf.PageOrder[page]).EffectiveBox;
        var width = Math.Min(ManualFieldWidth, Math.Max(40, pageBox.Right - mapper.ToDocument(screen).X - 18)) * ppu;

        // The cursor marks the baseline: most of the field lies above it, a little room for descenders below.
        var screenRect = new RectD(screen.X - (2 * ppu), screen.Y - ((ManualFieldHeight - 4) * ppu), width, ManualFieldHeight * ppu);
        var bounds = mapper.ToDocument(screenRect).Normalize().Intersect(pageBox);
        if (bounds.IsEmpty || _order.Any(s => s.PageIndex == page && s.Bounds.IntersectsWith(bounds) && Overlap(s.Bounds, bounds) > 0.3))
        {
            return;
        }

        var field = new VirtualFormField(Guid.NewGuid(), page, bounds, DetectedFormFieldKind.Text)
        {
            Origin = VirtualFormFieldOrigin.Manual,
            Label = NearbyLabel(page, bounds),
        };
        if (!_virtual.TryGetValue(page, out var list))
        {
            _virtual[page] = list = [];
        }

        list.Add(field);
        RebuildOrder();
        Reposition();
        e.Handled = true;
        if (_order.FirstOrDefault(s => s.Virtual?.Id == field.Id) is { } slot)
        {
            BeginEdit(slot);
        }
    });

    private string? NearbyLabel(int page, RectD bounds)
    {
        if (_document is null || _textLayers?.TryGetCached(_document, page) is not { } layer)
        {
            return null;
        }

        // The nearest text line that ends left of the field on the same row (labels such as "Name:").
        return layer.Lines
            .Where(l => l.Quad.Bounds.Right <= bounds.X + 4 && Math.Abs(l.Quad.Bounds.Center.Y - bounds.Center.Y) < Math.Max(bounds.Height, l.Quad.Bounds.Height))
            .OrderBy(l => bounds.X - l.Quad.Bounds.Right)
            .Select(l => l.Text)
            .FirstOrDefault();
    }

    private bool IsInsideLayerChild(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, _boxLayer) || ReferenceEquals(node, _editorLayer))
            {
                return true;
            }
        }

        return false;
    }

    private void OnViewProjected(object? sender, EventArgs e) => UiThread.Guard(() =>
    {
        Reposition();
        if (_session is { IsCancellationRequested: false } session && PagesToScan().Any())
        {
            _ = ScanDisplayedPagesAsync(session.Token);
        }
        else if (_loaded && !_scanning)
        {
            UpdateStatus();
        }
    });

    // ---------------------------------------------------------------- drawing

    private static double PixelsPerUnit(IDocumentCoordinateMapper mapper)
    {
        var a = mapper.ToScreen(new PointD(0, 0));
        var b = mapper.ToScreen(new PointD(1, 0));
        return Math.Max(1e-6, Math.Sqrt(((b.X - a.X) * (b.X - a.X)) + ((b.Y - a.Y) * (b.Y - a.Y))));
    }

    private Windows.Foundation.Rect? ToDip(int page, RectD bounds, out double dipPerUnit)
    {
        dipPerUnit = 1;
        if (_canvas.GetMapper(page) is not { } mapper)
        {
            return null;
        }

        var scale = _canvas.PixelScale;
        var screen = mapper.ToScreen(bounds);
        dipPerUnit = PixelsPerUnit(mapper) / scale;
        return new Windows.Foundation.Rect(screen.X / scale, screen.Y / scale, Math.Max(1, screen.Width / scale), Math.Max(1, screen.Height / scale));
    }

    private void Reposition()
    {
        if (_disposed || !IsActive)
        {
            return;
        }

        var top = Math.Clamp(_canvas.TopInset, 0, Math.Max(0, _canvas.ActualHeight));
        _layer.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, top, Math.Max(0, _canvas.ActualWidth), Math.Max(0, _canvas.ActualHeight - top)) };
        var displayed = _canvas.DisplayedPageIndices.ToHashSet();
        var accent = ThemeResources.Color(_canvas, "SystemAccentColor", Windows.UI.Color.FromArgb(255, 0, 120, 212));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in _order)
        {
            if (!displayed.Contains(slot.PageIndex) || ToDip(slot.PageIndex, slot.Bounds, out _) is not { } rect)
            {
                continue;
            }

            seen.Add(slot.Key);
            if (!_boxes.TryGetValue(slot.Key, out var box))
            {
                box = new FieldBox(slot.IsCheck || slot.IsSignature ? InputSystemCursorShape.Hand : InputSystemCursorShape.IBeam);
                box.PointerPressed += OnBoxPressed;
                _boxes[slot.Key] = box;
                _boxLayer.Children.Add(box);
            }

            box.Slot = slot;
            box.ApplyLook(accent, hasValue: !string.IsNullOrEmpty(CurrentText(slot)) || slot.Acro?.IsChecked == true, isEditing: _editing?.Key == slot.Key);
            ToolTipService.SetToolTip(box, slot.IsSignature ? "Click to sign here" : string.IsNullOrWhiteSpace(slot.Label) ? null : slot.Label);
            XamlCanvas.SetLeft(box, rect.X);
            XamlCanvas.SetTop(box, rect.Y);
            box.Width = rect.Width;
            box.Height = rect.Height;
        }

        foreach (var key in _boxes.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _boxLayer.Children.Remove(_boxes[key]);
            _boxes.Remove(key);
        }

        PositionEditor();
    }

    private void OnBoxPressed(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (sender is not FieldBox { Slot: { } slot } || !e.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        Activate(slot);
    });

    // ---------------------------------------------------------------- editors

    private void BeginEdit(FormSlot slot)
    {
        if (_editing?.Key == slot.Key && _editor is not null)
        {
            _editor.Focus(FocusState.Programmatic);
            return;
        }

        CloseEditor(commit: true);
        _editing = slot;
        _editorOriginal = CurrentText(slot) ?? string.Empty;
        _editor = CreateEditor(slot);
        _editorLayer.Children.Add(_editor);
        PositionEditor();
        RevealSlot(slot);
        _editor.Focus(FocusState.Programmatic);
        if (_editor is ComboBox { IsEditable: false } combo)
        {
            combo.IsDropDownOpen = true;
        }

        _ = ShowSuggestionAsync(slot);
        Reposition();
    }

    private FrameworkElement CreateEditor(FormSlot slot)
    {
        var acro = slot.Acro;
        FrameworkElement editor;
        if (acro?.Kind == PdfFormFieldKind.ComboBox)
        {
            var combo = new ComboBox { IsEditable = acro.Flags.HasFlag(PdfFormFieldFlags.Editable), MinWidth = 0, MinHeight = 0, Padding = new Thickness(4, 0, 0, 0) };
            foreach (var option in acro.Options ?? [])
            {
                combo.Items.Add(option);
            }

            combo.SelectedItem = acro.Options?.FirstOrDefault(o => string.Equals(o, acro.Value, StringComparison.Ordinal));
            if (combo.IsEditable)
            {
                combo.Text = acro.Value ?? string.Empty;
            }

            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string chosen && !string.Equals(chosen, acro.Value, StringComparison.Ordinal) && _editing?.Key == slot.Key)
                {
                    _ = ExecuteAsync(_document is { } doc ? CreateAcroCommand(doc, acro, FormFieldValue.FromSelection([chosen])) : null);
                }
            };
            combo.TextSubmitted += (sender, args) =>
            {
                if (!string.Equals(args.Text, acro.Value, StringComparison.Ordinal))
                {
                    _ = ExecuteAsync(_document is { } doc ? CreateAcroCommand(doc, acro, FormFieldValue.FromText(args.Text)) : null);
                }
            };
            editor = combo;
        }
        else if (acro?.Kind == PdfFormFieldKind.ListBox)
        {
            var list = new ListView
            {
                SelectionMode = acro.Flags.HasFlag(PdfFormFieldFlags.MultiSelect) ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single,
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderThickness = new Thickness(1),
            };
            foreach (var option in acro.Options ?? [])
            {
                list.Items.Add(option);
            }

            list.SelectedItem = acro.Options?.FirstOrDefault(o => string.Equals(o, acro.Value, StringComparison.Ordinal));
            list.SelectionChanged += (_, _) =>
            {
                if (_editing?.Key == slot.Key && _document is { } doc)
                {
                    var selected = list.SelectedItems.OfType<string>().ToArray();
                    _ = ExecuteAsync(CreateAcroCommand(doc, acro, FormFieldValue.FromSelection(selected)));
                }
            };
            editor = list;
        }
        else if (acro?.Flags.HasFlag(PdfFormFieldFlags.Password) == true)
        {
            var password = new PasswordBox { Password = acro.Value ?? string.Empty, MinWidth = 0, MinHeight = 0, Padding = new Thickness(2, 0, 2, 0), MaxLength = acro.MaxLength ?? 0 };
            password.LostFocus += (_, _) => UiThread.Post(() => OnEditorLostFocus(password));
            editor = password;
        }
        else
        {
            var multiline = acro?.Flags.HasFlag(PdfFormFieldFlags.Multiline) == true;
            var text = new TextBox
            {
                Text = _editorOriginal ?? string.Empty,
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                MinWidth = 0,
                MinHeight = 0,
                MaxLength = slot.CombCells > 0 ? slot.CombCells : acro?.MaxLength ?? 0,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
                IsSpellCheckEnabled = false,
                FontFamily = new FontFamily(slot.CombCells > 0 ? "Consolas" : "Arial"),
            };
            text.LostFocus += (_, _) => UiThread.Post(() => OnEditorLostFocus(text));
            text.SelectAll();
            editor = text;
        }

        editor.Tag = slot.Key;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editor, slot.AccessibleName);
        editor.KeyDown += OnEditorKeyDown;
        return editor;
    }

    private void PositionEditor()
    {
        if (_editor is null || _editing is not { } slot || ToDip(slot.PageIndex, slot.Bounds, out var dipPerUnit) is not { } rect)
        {
            return;
        }

        var fontPoints = slot.Acro?.FontSize is double points && points > 0 ? points : AutoFontSize(slot);
        var font = Math.Clamp(fontPoints * dipPerUnit, 6, 200);
        var height = rect.Height;
        if (_editor is ListView)
        {
            height = Math.Max(rect.Height, Math.Min(240, ((slot.Acro?.Options?.Count ?? 1) * 36) + 4));
        }

        XamlCanvas.SetLeft(_editor, rect.X);
        XamlCanvas.SetTop(_editor, rect.Y);
        _editor.Width = Math.Max(24, rect.Width);
        _editor.Height = height;
        switch (_editor)
        {
            case TextBox text:
                text.FontSize = font;
                var lineHeight = font * 1.25;
                var vertical = text.AcceptsReturn ? 2 * dipPerUnit : Math.Max(0, (rect.Height - lineHeight) / 2);
                if (slot.CombCells > 0)
                {
                    // Consolas advances 0.55 em: spread characters so each lands centred in its comb cell.
                    var cell = rect.Width / slot.CombCells;
                    var advance = 0.55 * font;
                    text.CharacterSpacing = (int)Math.Round(((cell / font) - 0.55) * 1000);
                    text.Padding = new Thickness(Math.Max(0, (cell - advance) / 2), vertical, 0, 0);
                }
                else
                {
                    text.Padding = new Thickness(2 * dipPerUnit, vertical, 2 * dipPerUnit, 0);
                }

                break;
            case PasswordBox password:
                password.FontSize = font;
                password.Padding = new Thickness(2 * dipPerUnit, Math.Max(0, (rect.Height - (font * 1.25)) / 2), 0, 0);
                break;
            case ComboBox combo:
                combo.FontSize = Math.Max(9, font);
                break;
        }

        if (_chip is not null)
        {
            XamlCanvas.SetLeft(_chip, rect.X);
            XamlCanvas.SetTop(_chip, Math.Max(_canvas.TopInset + 2, rect.Y - 30));
        }
    }

    private static double AutoFontSize(FormSlot slot)
    {
        if (slot.Virtual is { } field)
        {
            return FormTextItem.GetAutoFontSize(field.Bounds, "Mg", field.CombCells);
        }

        var height = slot.Bounds.Height;
        return slot.Acro?.Flags.HasFlag(PdfFormFieldFlags.Multiline) == true ? 10 : Math.Clamp((height - 4) * 0.72, 6, 14);
    }

    private void RevealSlot(FormSlot slot)
    {
        if (!_canvas.DisplayedPageIndices.Contains(slot.PageIndex))
        {
            _canvas.GoToPage(slot.PageIndex);
            return;
        }

        if (ToDip(slot.PageIndex, slot.Bounds, out _) is { } rect
            && (rect.Y < _canvas.TopInset || rect.Bottom > _canvas.ActualHeight || rect.X < 0 || rect.Right > _canvas.ActualWidth))
        {
            _canvas.ZoomToDocumentRect(slot.PageIndex, slot.Bounds.Inflate(slot.Bounds.Height * 6, slot.Bounds.Height * 4));
        }
    }

    private async Task ShowSuggestionAsync(FormSlot slot)
    {
        RemoveChip();
        if (!slot.IsTextLike || await LoadProfileAsync(force: false).ConfigureAwait(true) is not { IsEmpty: false } profile || _editing?.Key != slot.Key)
        {
            return;
        }

        if (AutoFillMatcher.Suggest(new AutoFillField(slot.Key, slot.Label, slot.AlternateLabel), profile, CultureInfo.CurrentCulture) is not { } suggestion
            || string.Equals(suggestion.Value, CurrentText(slot), StringComparison.Ordinal))
        {
            return;
        }

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = "", FontSize = 12 });
        content.Children.Add(new TextBlock { Text = suggestion.Value, FontSize = 12, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis });
        var chip = _chip = new Button
        {
            Content = content,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(13),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            IsTabStop = false,
        };
        ToolTipService.SetToolTip(chip, $"AutoFill from your personal information ({suggestion.ProfileKey}) · Alt+Down");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, $"AutoFill {suggestion.Value}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAcceleratorKey(chip, "Alt+Down");
        if (_editor is not null)
        {
            // Keyboard users accept the suggestion with Alt+Down from the field (the chip itself stays out of the Tab order).
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(_editor, $"AutoFill suggestion: {suggestion.Value}. Press Alt+Down to use it.");
        }
        chip.Click += (_, _) => UiThread.Guard(() =>
        {
            if (_editor is TextBox text && _editing?.Key == slot.Key)
            {
                text.Text = suggestion.Value;
                CloseEditor(commit: true);
            }
        });
        _editorLayer.Children.Add(chip);
        PositionEditor();
    }

    private void RemoveChip()
    {
        if (_chip is not null)
        {
            _editorLayer.Children.Remove(_chip);
            _chip = null;
        }
    }

    private void OnEditorLostFocus(FrameworkElement editor)
    {
        if (!ReferenceEquals(editor, _editor) || _committing)
        {
            return;
        }

        // Focus moving to the suggestion chip keeps the editor open (the chip's click commits).
        if (FocusManager.GetFocusedElement(_canvas.XamlRoot) is DependencyObject focused && (ReferenceEquals(focused, _chip) || IsDescendant(focused, editor)))
        {
            return;
        }

        CloseEditor(commit: true);
    }

    private static bool IsDescendant(DependencyObject node, DependencyObject ancestor)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs e) => UiThread.Guard(() =>
    {
        switch (e.Key)
        {
            case VirtualKey.Tab:
                e.Handled = true;
                MoveFocus(IsShiftDown() ? -1 : 1);
                break;
            case VirtualKey.Enter when sender is TextBox { AcceptsReturn: false } or PasswordBox:
                e.Handled = true;
                CloseEditor(commit: true);
                _canvas.FocusCanvas();
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                CloseEditor(commit: false);
                _canvas.FocusCanvas();
                break;
            case VirtualKey.Down when _chip is not null && IsKeyDown(VirtualKey.Menu):
                e.Handled = true;
                AcceptSuggestion();
                break;
        }
    });

    private static bool IsKeyDown(VirtualKey key)
        => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // Alt+Down in a field: the same as clicking the AutoFill chip.
    private void AcceptSuggestion()
    {
        if (_chip is { } chip && new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(chip).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke) is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider invoke)
        {
            invoke.Invoke();
        }
    }

    private static bool IsShiftDown()
        => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void MoveFocus(int direction)
    {
        var current = _editing?.Key ?? (_editorLayer.Children.OfType<FocusProxy>().FirstOrDefault()?.Slot.Key);
        CloseEditor(commit: true);
        var editable = _order.Where(s => s.IsEditable && !s.IsSignature).ToList();
        if (editable.Count == 0)
        {
            return;
        }

        var index = editable.FindIndex(s => s.Key == current);
        var next = editable[((index < 0 ? (direction > 0 ? -1 : 0) : index) + direction + editable.Count) % editable.Count];
        if (next.IsCheck)
        {
            RevealSlot(next);
            ShowFocusProxy(next);
        }
        else
        {
            BeginEdit(next);
        }
    }

    private void ShowFocusProxy(FormSlot slot)
    {
        RemoveFocusProxies();
        var proxy = new FocusProxy(slot);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(proxy, slot.AccessibleName);
        proxy.KeyDown += (sender, e) => UiThread.Guard(() =>
        {
            switch (e.Key)
            {
                case VirtualKey.Space or VirtualKey.Enter:
                    e.Handled = true;
                    _pendingWrite = ToggleAsync(_order.FirstOrDefault(s => s.Key == slot.Key) ?? slot);
                    break;
                case VirtualKey.Tab:
                    e.Handled = true;
                    MoveFocus(IsShiftDown() ? -1 : 1);
                    break;
                case VirtualKey.Escape:
                    e.Handled = true;
                    RemoveFocusProxies();
                    _canvas.FocusCanvas();
                    break;
            }
        });
        proxy.LostFocus += (_, _) => UiThread.Post(() =>
        {
            if (proxy.FocusState == FocusState.Unfocused)
            {
                _editorLayer.Children.Remove(proxy);
            }
        });
        _editorLayer.Children.Add(proxy);
        if (ToDip(slot.PageIndex, slot.Bounds, out _) is { } rect)
        {
            XamlCanvas.SetLeft(proxy, rect.X - 2);
            XamlCanvas.SetTop(proxy, rect.Y - 2);
            proxy.Width = rect.Width + 4;
            proxy.Height = rect.Height + 4;
        }

        proxy.Focus(FocusState.Keyboard);
    }

    private void RemoveFocusProxies()
    {
        foreach (var proxy in _editorLayer.Children.OfType<FocusProxy>().ToList())
        {
            _editorLayer.Children.Remove(proxy);
        }
    }

    private void CloseEditor(bool commit)
    {
        RemoveFocusProxies();
        RemoveChip();
        if (_editor is not { } editor || _editing is not { } slot)
        {
            _editor = null;
            _editing = null;
            return;
        }

        _committing = true;
        try
        {
            var text = editor switch
            {
                TextBox box => box.Text,
                PasswordBox password => password.Password,
                _ => null,
            };
            // Removing the focused editor would hand focus to the first tab stop (the title) with a keyboard focus rectangle.
            var hadFocus = editor.FocusState != FocusState.Unfocused || (editor is Control c && c.FocusState != FocusState.Unfocused);
            _editorLayer.Children.Remove(editor);
            _editor = null;
            _editing = null;
            if (hadFocus)
            {
                _canvas.FocusCanvas();
            }
            if (commit && text is not null && !string.Equals(text, _editorOriginal, StringComparison.Ordinal))
            {
                _pendingWrite = CommitTextAsync(slot, text);
            }
            else if (!commit || text is null)
            {
                Reposition();
            }

            // A manual field that was never typed into disappears again.
            if (slot.Virtual is { Origin: VirtualFormFieldOrigin.Manual } field && string.IsNullOrEmpty(text) && string.IsNullOrEmpty(CurrentText(slot))
                && _virtual.TryGetValue(field.PageIndex, out var list) && list.Remove(field))
            {
                RebuildOrder();
                Reposition();
            }
        }
        finally
        {
            _committing = false;
        }
    }

    /// <summary>The hit area and outline of one field.</summary>
    private sealed class FieldBox : Grid
    {
        private readonly Border _outline = new() { CornerRadius = new CornerRadius(2) };
        private bool _hover;
        private Windows.UI.Color _accent;
        private bool _hasValue;
        private bool _isEditing;

        public FieldBox(InputSystemCursorShape cursor)
        {
            ProtectedCursor = InputSystemCursor.Create(cursor);
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Children.Add(_outline);
            PointerEntered += (_, _) => { _hover = true; Apply(); };
            PointerExited += (_, _) => { _hover = false; Apply(); };
        }

        public FormSlot? Slot { get; set; }

        public void ApplyLook(Windows.UI.Color accent, bool hasValue, bool isEditing)
        {
            _accent = accent;
            _hasValue = hasValue;
            _isEditing = isEditing;
            Apply();
        }

        private void Apply()
        {
            var native = Slot?.Acro is not null;
            var signature = Slot?.IsSignature == true;

            // Native widgets get Preview's light field tint; detected flat fields only a subtle accent outline.
            byte fillAlpha = native ? (byte)(_hasValue ? 0x14 : 0x2A) : (byte)(_hover ? 0x18 : 0x00);
            byte strokeAlpha = _isEditing ? (byte)0x00 : _hover ? (byte)0xE0 : native ? (byte)0x70 : signature ? (byte)0xB0 : (byte)0x8C;
            _outline.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(fillAlpha, _accent.R, _accent.G, _accent.B));
            _outline.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(strokeAlpha, _accent.R, _accent.G, _accent.B));
            _outline.BorderThickness = new Thickness(_hover ? 1.5 : 1);
            if (signature)
            {
                _outline.BorderThickness = new Thickness(0, 0, 0, 1.5);
            }
        }
    }

    /// <summary>A focusable stand-in over a check box or radio button for keyboard users (Space toggles).</summary>
    private sealed class FocusProxy : Control
    {
        public FocusProxy(FormSlot slot)
        {
            Slot = slot;
            IsTabStop = true;
            UseSystemFocusVisuals = true;
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            CornerRadius = new CornerRadius(3);
        }

        public FormSlot Slot { get; }
    }
}
