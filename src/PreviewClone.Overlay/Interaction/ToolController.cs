using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;
using PreviewClone.Overlay.Sketch;

namespace PreviewClone.Overlay.Interaction;

/// <summary>
/// The markup interaction state machine. The App forwards pointer events in screen pixels; the controller hit-tests
/// handles and items through each page's <see cref="IDocumentCoordinateMapper"/>, previews the gesture and, when the
/// gesture ends, returns exactly one undoable <see cref="IDocumentCommand"/> for the document's
/// <see cref="UnifiedCommandStack"/>.
/// </summary>
/// <remarks>
/// Edits of existing items (move, resize, parametric handles) are applied to the scene graph live while the pointer
/// moves, so the presenter redraws them; the command returned on pointer up records the whole drag as one undo step
/// (executing it re-applies the final state, which is a no-op). New items are only previewed
/// (<see cref="Preview"/>) and enter the graph when the returned command is executed. <see cref="Cancel"/> restores
/// the state the gesture started from.
/// </remarks>
public sealed class ToolController
{
    private const double MinimumCreationExtentPixels = 2;

    private readonly OverlayHitTester _hitTester;
    private readonly SketchRecognizer _recognizer;
    private readonly List<InkPoint> _ink = [];
    private IOverlayPageResolver _pages;
    private OverlayTool _tool;
    private OverlayStyle _currentStyle = OverlayStyle.Default;
    private OverlayToolPreview _preview = OverlayToolPreview.None;

    private GestureKind _gesture;
    private PointD _pressScreen;
    private PointerModifiers _pressModifiers;
    private OverlayPageContext? _page;
    private OverlayHandle _handle;
    private OverlayItem? _handleOriginal;
    private OverlayItem[] _snapshot = [];
    private Guid? _pressedItemId;
    private bool _pressedItemWasSelected;
    private bool _dragged;

    private Guid? _nudgeGesture;
    private HashSet<Guid>? _nudgeIds;
    private DateTimeOffset _lastNudge;
    private string? _lastPasteJson;
    private int _pasteCount;

    /// <summary>Initializes a new instance of the <see cref="ToolController"/> class.</summary>
    /// <param name="graph">The scene graph of the document being edited.</param>
    /// <param name="pages">Resolves pages (and their coordinate mappers) for pointer positions and items.</param>
    /// <param name="options">The tunables, or <see langword="null"/> for <see cref="ToolControllerOptions.Default"/>.</param>
    /// <param name="recognizer">The sketch recogniser, or <see langword="null"/> for <see cref="SketchRecognizer.Default"/>.</param>
    public ToolController(OverlaySceneGraph graph, IOverlayPageResolver pages, ToolControllerOptions? options = null, SketchRecognizer? recognizer = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(pages);
        Graph = graph;
        _pages = pages;
        Options = options ?? ToolControllerOptions.Default;
        _hitTester = new OverlayHitTester(Options.HitTolerancePixels);
        _recognizer = recognizer ?? SketchRecognizer.Default;
    }

    /// <summary>Raised when <see cref="Preview"/> changes.</summary>
    public event EventHandler? PreviewChanged;

    /// <summary>Raised when <see cref="Tool"/> changes.</summary>
    public event EventHandler? ToolChanged;

    private enum GestureKind
    {
        None,
        PendingSelect,
        Moving,
        Marquee,
        PendingHandle,
        DraggingHandle,
        Creating,
        Inking,
        TextMarkup,
    }

    /// <summary>Gets the scene graph being edited.</summary>
    public OverlaySceneGraph Graph { get; }

    /// <summary>Gets the tunables.</summary>
    public ToolControllerOptions Options { get; }

    /// <summary>Gets the hit tester (screen-pixel tolerance from <see cref="ToolControllerOptions.HitTolerancePixels"/>).</summary>
    public OverlayHitTester HitTester => _hitTester;

    /// <summary>Gets or sets the page resolver. Replace it when the layout or viewport changes; an active gesture is cancelled.</summary>
    public IOverlayPageResolver Pages
    {
        get => _pages;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!ReferenceEquals(value, _pages))
            {
                Cancel();
                _pages = value;
            }
        }
    }

    /// <summary>Gets or sets the active tool. Changing it cancels the active gesture.</summary>
    public OverlayTool Tool
    {
        get => _tool;
        set
        {
            if (value != _tool)
            {
                Cancel();
                _tool = value;
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Gets or sets the style applied to new shapes, lines and ink.</summary>
    public OverlayStyle CurrentStyle
    {
        get => _currentStyle;
        set => _currentStyle = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets or sets the colour of new highlights (one of <see cref="ColorRgba.HighlightPresets"/> by convention).</summary>
    public ColorRgba HighlightColor { get; set; } = ColorRgba.HighlightYellow;

    /// <summary>Gets or sets the author stamped on new items (sticky notes show it).</summary>
    public string? Author { get; set; }

    /// <summary>Gets or sets the page that paste and keyboard commands target when nothing is selected.</summary>
    public int CurrentPageIndex { get; set; }

    /// <summary>Gets the transient preview of the active gesture.</summary>
    public OverlayToolPreview Preview => _preview;

    /// <summary>Gets a value indicating whether a pointer gesture is in progress.</summary>
    public bool IsGestureActive => _gesture != GestureKind.None;

    /// <summary>Gets the cursor to show for the pointer at a screen position.</summary>
    /// <param name="screen">The pointer position in screen pixels.</param>
    /// <returns>The cursor.</returns>
    public OverlayCursor GetCursor(PointD screen)
    {
        switch (_gesture)
        {
            case GestureKind.Moving:
                return OverlayCursor.Move;
            case GestureKind.PendingHandle or GestureKind.DraggingHandle when _handleOriginal is not null && _page is not null:
                return OverlayHitTester.GetHandleCursor(_handleOriginal, _handle, _page.Mapper);
            case GestureKind.Creating or GestureKind.Inking or GestureKind.TextMarkup or GestureKind.Marquee:
                return OverlayCursor.Crosshair;
        }

        if (_tool.IsHostedByApp())
        {
            return OverlayCursor.Arrow;
        }

        if (!_tool.IsInkTool() && !_tool.IsTextMarkupTool()
            && _hitTester.HitTestHandle(Graph, _pages, screen) is { } handle
            && Graph.Find(handle.ItemId) is { } item
            && _pages.GetPage(item.PageIndex) is { } page)
        {
            return OverlayHitTester.GetHandleCursor(item, handle, page.Mapper);
        }

        if (_tool == OverlayTool.Select)
        {
            return _hitTester.HitTestItem(Graph, _pages, screen) is { IsMovable: true } ? OverlayCursor.Move : OverlayCursor.Arrow;
        }

        return OverlayCursor.Crosshair;
    }

    /// <summary>Handles a pointer press.</summary>
    /// <param name="input">The pointer state in screen pixels.</param>
    /// <returns>
    /// The outcome. A double-click (<see cref="PointerInput.ClickCount"/> of 2) on a text box or note with the Select tool
    /// returns <see cref="ToolRequestKind.BeginTextEdit"/> here, at press time; new text boxes and notes request it on release.
    /// </returns>
    public ToolResult PointerPressed(PointerInput input)
    {
        if (_gesture != GestureKind.None)
        {
            // A second contact while a gesture is active (multi-touch, pen + mouse) is swallowed.
            return ToolResult.Consumed;
        }

        if (_tool.IsHostedByApp() || !IsFinite(input.Position))
        {
            return ToolResult.NotHandled;
        }

        _pressScreen = input.Position;
        _pressModifiers = input.Modifiers;
        _dragged = false;

        if (!_tool.IsInkTool() && !_tool.IsTextMarkupTool()
            && _hitTester.HitTestHandle(Graph, _pages, input.Position) is { } handle
            && Graph.Find(handle.ItemId) is { } handleItem
            && _pages.GetPage(handleItem.PageIndex) is { } handlePage)
        {
            if (handle.Role == HandleRole.Move && _tool == OverlayTool.Select)
            {
                // The move handle grabs hollow shapes by their middle; it moves the whole selection like a press on the item.
                return PressItem(handleItem, input);
            }

            _gesture = GestureKind.PendingHandle;
            _handle = handle;
            _handleOriginal = handleItem;
            _page = handlePage;
            return ToolResult.Consumed;
        }

        if (_tool == OverlayTool.Select)
        {
            return PressSelect(input);
        }

        if (_tool.IsTextMarkupTool() && Graph.DocumentKind != DocumentKind.Pdf)
        {
            return ToolResult.NotHandled;
        }

        if (_pages.HitTestPage(input.Position) is not { } page)
        {
            return ToolResult.NotHandled;
        }

        _page = page;
        if (_tool.IsInkTool())
        {
            _gesture = GestureKind.Inking;
            _ink.Clear();
            _ink.Add(new InkPoint(page.Mapper.ToDocument(input.Position), NormalizePressure(input)));
            SetPreview(new OverlayToolPreview(CreateInkItem(), page.PageIndex, null));
        }
        else if (_tool.IsTextMarkupTool())
        {
            _gesture = GestureKind.TextMarkup;
            SetPreview(new OverlayToolPreview(null, page.PageIndex, new RectD(input.Position.X, input.Position.Y, 0, 0)));
        }
        else
        {
            _gesture = GestureKind.Creating;
        }

        return ToolResult.Consumed;
    }

    /// <summary>Handles pointer movement (hover moves while no gesture is active are ignored).</summary>
    /// <param name="input">The pointer state in screen pixels.</param>
    /// <returns>The outcome.</returns>
    public ToolResult PointerMoved(PointerInput input)
    {
        if (_gesture == GestureKind.None || !IsFinite(input.Position))
        {
            return _gesture == GestureKind.None ? ToolResult.NotHandled : ToolResult.Consumed;
        }

        if (!_dragged && input.Position.DistanceTo(_pressScreen) >= Options.DragThresholdPixels)
        {
            _dragged = true;
            if (_gesture == GestureKind.PendingSelect)
            {
                if (_pressedItemId is not null && Graph.Selection.Contains(_pressedItemId.Value))
                {
                    _snapshot = Graph.GetSelectedItems().Where(i => i.IsMovable).ToArray();
                    _gesture = _snapshot.Length > 0 ? GestureKind.Moving : GestureKind.Marquee;
                }
                else
                {
                    _gesture = GestureKind.Marquee;
                }
            }
            else if (_gesture == GestureKind.PendingHandle)
            {
                _gesture = GestureKind.DraggingHandle;
            }
        }

        switch (_gesture)
        {
            case GestureKind.Moving:
                ApplyMove(input);
                break;
            case GestureKind.Marquee:
            case GestureKind.TextMarkup:
                SetPreview(new OverlayToolPreview(null, _page?.PageIndex ?? 0, RectD.FromPoints(_pressScreen, input.Position).Normalize()));
                break;
            case GestureKind.DraggingHandle:
                ApplyHandleDrag(input);
                break;
            case GestureKind.Inking:
                AppendInk(input, force: false);
                break;
            case GestureKind.Creating when _dragged:
                var pending = BuildItem(_page!, _pressScreen, input.Position, input.Modifiers, dragged: true);
                SetPreview(new OverlayToolPreview(pending, _page!.PageIndex, null));
                break;
        }

        return ToolResult.Consumed;
    }

    /// <summary>Handles a pointer release and ends the gesture.</summary>
    /// <param name="input">The pointer state in screen pixels.</param>
    /// <returns>The outcome, usually carrying the command to execute.</returns>
    public ToolResult PointerReleased(PointerInput input)
    {
        if (_gesture == GestureKind.None)
        {
            return ToolResult.NotHandled;
        }

        try
        {
            if (IsFinite(input.Position))
            {
                PointerMoved(input);
            }

            return _gesture switch
            {
                GestureKind.PendingSelect => ReleaseClick(),
                GestureKind.Moving => new ToolResult(true, CreateEditCommand(OverlayEditKind.Move, _snapshot)),
                GestureKind.Marquee => ReleaseMarquee(input.Position),
                GestureKind.PendingHandle => ReleaseHandleClick(),
                GestureKind.DraggingHandle => new ToolResult(
                    true,
                    CreateEditCommand(
                        _handle.Role == HandleRole.Move ? OverlayEditKind.Move : _handle.IsResizeHandle ? OverlayEditKind.Resize : OverlayEditKind.ParametricEdit,
                        [_handleOriginal!])),
                GestureKind.Inking => ReleaseInk(input),
                GestureKind.TextMarkup => ReleaseTextMarkup(input.Position),
                GestureKind.Creating => ReleaseCreate(input),
                _ => ToolResult.Consumed,
            };
        }
        finally
        {
            ResetGesture();
        }
    }

    /// <summary>Cancels the active gesture (Escape, capture lost) and restores the items it edited.</summary>
    /// <returns><see cref="ToolResult.Consumed"/> when a gesture was cancelled; otherwise <see cref="ToolResult.NotHandled"/>.</returns>
    public ToolResult Cancel()
    {
        if (_gesture == GestureKind.None)
        {
            return ToolResult.NotHandled;
        }

        switch (_gesture)
        {
            case GestureKind.Moving when _snapshot.Length > 0:
                Graph.ReplaceRange(_snapshot.Where(i => Graph.Contains(i.Id)));
                break;
            case GestureKind.DraggingHandle when _handleOriginal is not null && Graph.Contains(_handleOriginal.Id):
                Graph.Replace(_handleOriginal);
                break;
        }

        ResetGesture();
        return ToolResult.Consumed;
    }

    /// <summary>
    /// Creates a text-markup item from quads the App resolved for a <see cref="ToolRequestKind.ResolveTextMarkup"/> request.
    /// </summary>
    /// <param name="pageIndex">The page.</param>
    /// <param name="quads">The text quads in page points (one per line fragment).</param>
    /// <param name="kind">The markup kind.</param>
    /// <param name="pageId">The page identifier, or <see langword="null"/> to resolve it through the graph.</param>
    /// <returns>The add command, or <see langword="null"/> when there are no quads.</returns>
    public IDocumentCommand? CreateTextMarkup(int pageIndex, IReadOnlyList<RectD> quads, TextMarkupKind kind, Guid? pageId = null)
    {
        ArgumentNullException.ThrowIfNull(quads);
        var valid = quads.Where(q => q.Normalize() is { Width: > 0, Height: > 0 }).ToArray();
        if (valid.Length == 0)
        {
            return null;
        }

        var color = kind == TextMarkupKind.Highlight ? HighlightColor : Options.TextLineColor;
        var item = new TextMarkupItem
        {
            MarkupKind = kind,
            Quads = valid,
            PageIndex = Math.Max(0, pageIndex),
            PageId = pageId ?? Graph.PageIdResolver?.Invoke(pageIndex),
            Author = Author,
            Modified = Options.TimeProvider.GetLocalNow(),
        };
        item = item with { Style = item.Style with { StrokeColor = color } };
        return OverlayCommands.Add(Graph, item);
    }

    /// <summary>Creates the command that deletes the selected items.</summary>
    /// <returns>The command, or <see langword="null"/> when nothing is selected.</returns>
    public IDocumentCommand? DeleteSelection() => OverlayCommands.Delete(Graph, Graph.Selection.SelectedIds);

    /// <summary>Creates the command that changes the z-order of the selected items.</summary>
    /// <param name="operation">The z-order operation.</param>
    /// <returns>The command, or <see langword="null"/> when nothing would change.</returns>
    public IDocumentCommand? ChangeZOrder(ZOrderOperation operation) => OverlayCommands.ChangeZOrder(Graph, Graph.Selection.SelectedIds, operation);

    /// <summary>Creates the command that restyles the selected items.</summary>
    /// <param name="change">The style change.</param>
    /// <param name="gestureId">A merge gesture (slider drags), or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/> when nothing changes.</returns>
    public IDocumentCommand? ApplyStyle(Func<OverlayStyle, OverlayStyle> change, Guid? gestureId = null)
        => OverlayCommands.SetStyle(Graph, Graph.Selection.SelectedIds, change, gestureId);

    /// <summary>Creates the command that commits in-place text editing of a text box or note.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="text">The new text.</param>
    /// <returns>The command, or <see langword="null"/> when the text is unchanged.</returns>
    public IDocumentCommand? CommitText(Guid itemId, string text) => OverlayCommands.SetText(Graph, itemId, text);

    /// <summary>Creates the command that removes a polygon vertex (Alt-click on a green vertex handle does the same).</summary>
    /// <param name="itemId">The polygon (or sketch showing a polygon).</param>
    /// <param name="vertexIndex">The vertex index.</param>
    /// <returns>The command, or <see langword="null"/> when the polygon is already at its minimum vertex count.</returns>
    public IDocumentCommand? RemoveVertex(Guid itemId, int vertexIndex)
        => OverlayCommands.Edit(Graph, OverlayEditKind.ParametricEdit, [itemId], item => RemoveVertexCore(item, vertexIndex));

    /// <summary>
    /// Creates the command that moves the selected items by a screen-pixel offset (arrow keys). Nudges that follow each
    /// other within <see cref="ToolControllerOptions.NudgeMergeWindow"/> merge into one undo step.
    /// </summary>
    /// <param name="dxScreen">The horizontal offset in screen pixels.</param>
    /// <param name="dyScreen">The vertical offset in screen pixels.</param>
    /// <returns>The command, or <see langword="null"/> when nothing movable is selected.</returns>
    public IDocumentCommand? Nudge(double dxScreen, double dyScreen)
    {
        var selected = Graph.GetSelectedItems().Where(i => i.IsMovable).ToArray();
        if (selected.Length == 0 || (dxScreen == 0 && dyScreen == 0))
        {
            return null;
        }

        var now = Options.TimeProvider.GetUtcNow();
        var ids = selected.Select(i => i.Id).ToHashSet();
        if (_nudgeGesture is null || now - _lastNudge > Options.NudgeMergeWindow || _nudgeIds is null || !_nudgeIds.SetEquals(ids))
        {
            _nudgeGesture = Guid.NewGuid();
            _nudgeIds = ids;
        }

        _lastNudge = now;
        var screenDelta = new PointD(dxScreen, dyScreen);
        return OverlayCommands.Edit(
            Graph,
            OverlayEditKind.Move,
            ids,
            item => _pages.GetPage(item.PageIndex) is { } page ? Translate(item, page.Mapper.ScreenToDocumentVector(screenDelta)) : Translate(item, screenDelta),
            _nudgeGesture);
    }

    /// <summary>Serialises the selected items for the clipboard (<see cref="OverlayItemSerializer.ClipboardFormat"/>).</summary>
    /// <returns>The JSON payload, or <see langword="null"/> when nothing is selected.</returns>
    public string? Copy()
    {
        var json = OverlayCommands.CopySelection(Graph);
        if (json is not null)
        {
            _lastPasteJson = json;
            _pasteCount = 0;
        }

        return json;
    }

    /// <summary>
    /// Creates the command that pastes clipboard items with fresh identities, offset down-right on screen by
    /// <see cref="OverlayItemSerializer.DefaultPasteOffsetPixels"/> (cumulative for repeated pastes of the same payload).
    /// Items land on <see cref="CurrentPageIndex"/>: the current PDF page, or the frame shown of a (multi-frame) image.
    /// </summary>
    /// <param name="json">The clipboard payload.</param>
    /// <returns>The command, or <see langword="null"/> when the payload is not usable here.</returns>
    public IDocumentCommand? Paste(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        _pasteCount = string.Equals(json, _lastPasteJson, StringComparison.Ordinal) ? _pasteCount + 1 : 1;
        _lastPasteJson = json;
        var screenOffset = new PointD(OverlayItemSerializer.DefaultPasteOffsetPixels, OverlayItemSerializer.DefaultPasteOffsetPixels) * _pasteCount;
        var isPdf = Graph.DocumentKind == DocumentKind.Pdf;
        var target = Math.Max(0, CurrentPageIndex);
        var page = _pages.GetPage(target);
        var offset = page is null ? screenOffset : page.Mapper.ScreenToDocumentVector(screenOffset);
        return OverlayCommands.Paste(
            Graph,
            json,
            offset,
            target,
            isPdf ? page?.PageId ?? Graph.PageIdResolver?.Invoke(target) : null);
    }

    /// <summary>Builds the item a creation tool would produce for a drag between two screen points (also used for previews).</summary>
    /// <param name="page">The page the item is created on.</param>
    /// <param name="startScreen">The press position in screen pixels.</param>
    /// <param name="endScreen">The current position in screen pixels.</param>
    /// <param name="modifiers">Shift = square / 45 degrees, Alt = from centre.</param>
    /// <param name="dragged">Whether the pointer was dragged; a click creates a default-sized item.</param>
    /// <returns>The new item, or <see langword="null"/> when the active tool does not create items.</returns>
    public OverlayItem? BuildItem(OverlayPageContext page, PointD startScreen, PointD endScreen, PointerModifiers modifiers, bool dragged)
    {
        ArgumentNullException.ThrowIfNull(page);
        var mapper = page.Mapper;
        var shift = (modifiers & PointerModifiers.Shift) != 0;
        var alt = (modifiers & PointerModifiers.Alt) != 0;
        OverlayItem? item;
        switch (_tool)
        {
            case OverlayTool.Line or OverlayTool.Arrow or OverlayTool.CurvedArrow:
            {
                var start = mapper.ToDocument(startScreen);
                var endScreenPoint = dragged ? endScreen : startScreen + new PointD(Options.DefaultLineLengthPixels, 0);
                var end = mapper.ToDocument(endScreenPoint);
                if (shift && dragged)
                {
                    end = mapper.SnapAngle(start, end);
                }

                if (_tool == OverlayTool.Line)
                {
                    item = new LineItem { Start = start, End = end, Style = _currentStyle };
                    break;
                }

                PointD? control = null;
                if (_tool == OverlayTool.CurvedArrow)
                {
                    var s = mapper.ToScreen(start);
                    var e = mapper.ToScreen(end);
                    var chord = e - s;
                    var length = chord.Length;
                    if (length > 1e-9)
                    {
                        // Bend towards the top of the screen by a fifth of the chord.
                        var normal = new PointD(chord.Y / length, -chord.X / length);
                        var midpoint = ((s + e) * 0.5) + (normal * (length * 0.2));
                        control = ArrowItem.ControlForMidpoint(start, end, mapper.ToDocument(midpoint));
                    }
                }

                item = new ArrowItem { Start = start, End = end, Control = control, Style = _currentStyle };
                break;
            }

            case OverlayTool.Loupe:
            {
                var center = mapper.ToDocument(startScreen);
                var radiusPixels = dragged ? Math.Max(MinimumCreationExtentPixels, endScreen.DistanceTo(startScreen)) : Options.DefaultLoupeRadiusPixels;
                item = new LoupeItem { Center = center, Radius = mapper.ScreenToDocumentLength(radiusPixels), Style = _currentStyle };
                break;
            }

            case OverlayTool.Note:
            {
                var c = mapper.ToDocument(startScreen);
                var size = Options.NoteIconSize;
                var now = Options.TimeProvider.GetLocalNow();
                item = new StickyNoteItem { Rect = new RectD(c.X - (size / 2), c.Y - (size / 2), size, size), Created = now };
                break;
            }

            case OverlayTool.Rectangle or OverlayTool.RoundedRectangle or OverlayTool.Oval or OverlayTool.SpeechBubble
                or OverlayTool.Star or OverlayTool.Polygon or OverlayTool.HighlightMask or OverlayTool.TextBox or OverlayTool.Redaction:
            {
                var screenRect = GetCreationScreenRect(startScreen, endScreen, shift, alt, dragged);
                var rect = mapper.ToDocument(screenRect).Normalize();
                item = _tool switch
                {
                    OverlayTool.Rectangle => new RectangleItem { Rect = rect, Style = _currentStyle },
                    OverlayTool.RoundedRectangle => new RoundedRectangleItem
                    {
                        Rect = rect,
                        CornerRadius = mapper.ScreenToDocumentLength(Options.DefaultCornerRadiusPixels),
                        Style = _currentStyle,
                    },
                    OverlayTool.Oval => new OvalItem { Rect = rect, Style = _currentStyle },
                    OverlayTool.SpeechBubble => new SpeechBubbleItem
                    {
                        Rect = rect,
                        TailTip = mapper.ToDocument(new PointD(
                            screenRect.X + (screenRect.Width * 0.25),
                            screenRect.Bottom + Math.Max(16, screenRect.Height * 0.4))),
                        CornerRadius = mapper.ScreenToDocumentLength(Options.DefaultCornerRadiusPixels),
                        Style = _currentStyle,
                    },
                    OverlayTool.Star => new StarItem { Rect = rect, RotationDegrees = mapper.DocumentUpAngleDegrees(), Style = _currentStyle },
                    OverlayTool.Polygon => new PolygonItem
                    {
                        Vertices = PolygonItem.CreateRegularVertices(screenRect, 6, -90).Select(p => mapper.ToDocument(p)).ToArray(),
                        Style = _currentStyle,
                    },
                    OverlayTool.HighlightMask => new HighlightMaskItem { Rect = rect, Style = _currentStyle },
                    OverlayTool.Redaction => new StagedRedactionItem { Rect = rect, Style = _currentStyle with { StrokeColor = ColorRgba.Black, FillColor = ColorRgba.Black } },
                    _ => new TextBoxItem
                    {
                        Rect = rect,
                        Text = Options.DefaultText,
                        FontFamily = Options.FontFamily,
                        FontSize = Options.FontSize,
                        TextColor = _currentStyle.StrokeColor,
                        TextRotationDegrees = mapper.UprightTextRotationDegrees(),
                        Style = _currentStyle with { StrokeWidth = 0, FillColor = null },
                    },
                };
                break;
            }

            default:
                return null;
        }

        return Stamp(item, page);
    }

    private static bool IsFinite(PointD p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    private static double NormalizePressure(PointerInput input)
        => input.Device == PointerDeviceKind.Pen && double.IsFinite(input.Pressure) ? Math.Clamp(input.Pressure, 0, 1) : InkPoint.DefaultPressure;

    private static OverlayItem Translate(OverlayItem item, PointD delta) => item.IsMovable ? item.Translate(delta.X, delta.Y) : item;

    private static OverlayItem RemoveVertexCore(OverlayItem item, int index) => item switch
    {
        PolygonItem polygon when polygon.Vertices.Count > PolygonItem.MinVertexCount && index >= 0 && index < polygon.Vertices.Count
            => polygon.RemoveVertex(index),
        SketchItem { IsShowingRaw: false } sketch when sketch.GetDisplayedItem() is PolygonItem
            => sketch.WithDisplayedItem(RemoveVertexCore(sketch.GetDisplayedItem(), index)),
        _ => item,
    };

    private RectD GetCreationScreenRect(PointD start, PointD end, bool shift, bool alt, bool dragged)
    {
        if (!dragged)
        {
            var w = _tool == OverlayTool.TextBox ? Options.DefaultTextBoxWidthPixels : Options.DefaultShapeWidthPixels;
            var h = _tool == OverlayTool.TextBox ? Options.DefaultTextBoxHeightPixels : Options.DefaultShapeHeightPixels;
            if (_tool is OverlayTool.Star or OverlayTool.Polygon)
            {
                h = w;
            }

            return _tool == OverlayTool.TextBox
                ? new RectD(start.X, start.Y, w, h)
                : new RectD(start.X - (w / 2), start.Y - (h / 2), w, h);
        }

        var d = end - start;
        if (shift)
        {
            var m = Math.Max(Math.Abs(d.X), Math.Abs(d.Y));
            d = new PointD(d.X < 0 ? -m : m, d.Y < 0 ? -m : m);
        }

        var rect = alt ? RectD.FromPoints(start - d, start + d) : RectD.FromPoints(start, start + d);
        rect = rect.Normalize();
        return rect with
        {
            Width = Math.Max(rect.Width, MinimumCreationExtentPixels),
            Height = Math.Max(rect.Height, MinimumCreationExtentPixels),
        };
    }

    private OverlayItem Stamp(OverlayItem item, OverlayPageContext page) => item with
    {
        PageIndex = page.PageIndex,
        PageId = page.PageId ?? Graph.PageIdResolver?.Invoke(page.PageIndex),
        Author = Author,
        Modified = Options.TimeProvider.GetLocalNow(),
    };

    private ToolResult PressSelect(PointerInput input)
    {
        if (_hitTester.HitTestItem(Graph, _pages, input.Position) is { } hit)
        {
            return PressItem(hit, input);
        }

        // A selected hollow shape can be dragged from anywhere inside its bounds.
        foreach (var selected in Graph.GetSelectedItems().Reverse())
        {
            if (selected.IsMovable
                && _pages.GetPage(selected.PageIndex)?.Mapper is { } mapper
                && mapper.ToScreen(selected.Bounds.Normalize()).Normalize().Contains(input.Position))
            {
                return PressItem(selected, input);
            }
        }

        if (!input.Shift && !input.Control)
        {
            Graph.Selection.Clear();
        }

        if (Graph.IsEmpty)
        {
            // Nothing to select: let the App pan or select text instead.
            return ToolResult.NotHandled;
        }

        _pressedItemId = null;
        _page = _pages.HitTestPage(input.Position);
        _gesture = GestureKind.PendingSelect;
        return ToolResult.Consumed;
    }

    private ToolResult PressItem(OverlayItem hit, PointerInput input)
    {
        if (input.ClickCount >= 2 && hit is TextBoxItem or StickyNoteItem)
        {
            Graph.Selection.Select(hit.Id);
            return new ToolResult(true) { Request = ToolRequestKind.BeginTextEdit, ItemId = hit.Id, PageIndex = hit.PageIndex, PageId = hit.PageId };
        }

        _pressedItemWasSelected = Graph.Selection.Contains(hit.Id);
        if (input.Shift || input.Control)
        {
            Graph.Selection.Select(hit.Id, SelectionModifier.Toggle);
        }
        else if (!_pressedItemWasSelected)
        {
            Graph.Selection.Select(hit.Id);
        }

        _pressedItemId = hit.Id;
        _page = _pages.GetPage(hit.PageIndex);
        _gesture = GestureKind.PendingSelect;
        return ToolResult.Consumed;
    }

    private ToolResult ReleaseClick()
    {
        // A plain click on an item of a multi-selection narrows the selection to it.
        if (_pressedItemId is { } id && _pressedItemWasSelected && (_pressModifiers & (PointerModifiers.Shift | PointerModifiers.Control)) == 0)
        {
            Graph.Selection.Select(id);
        }

        return ToolResult.Consumed;
    }

    private ToolResult ReleaseMarquee(PointD position)
    {
        var rect = RectD.FromPoints(_pressScreen, IsFinite(position) ? position : _pressScreen).Normalize();
        var ids = _hitTester.HitTestRectangle(Graph, _pages, rect);
        if ((_pressModifiers & (PointerModifiers.Shift | PointerModifiers.Control)) != 0)
        {
            Graph.Selection.AddRange(ids);
        }
        else
        {
            Graph.Selection.SetSelection(ids);
        }

        return ToolResult.Consumed;
    }

    private ToolResult ReleaseHandleClick()
    {
        var item = _handleOriginal!;
        IDocumentCommand? command = null;
        if (_handle.Role == HandleRole.Vertex && (_pressModifiers & PointerModifiers.Alt) != 0)
        {
            command = RemoveVertex(item.Id, _handle.Index);
        }
        else if (_handle.Role == HandleRole.InsertVertex)
        {
            command = OverlayCommands.Edit(
                Graph,
                OverlayEditKind.ParametricEdit,
                [item.Id],
                current => HandleDragMath.ApplyDrag(current, _handle, _handle.Position, _handle.Position, PointerModifiers.None, _page?.Mapper));
        }

        return new ToolResult(true, command);
    }

    private ToolResult ReleaseInk(PointerInput input)
    {
        if (IsFinite(input.Position))
        {
            AppendInk(input, force: true);
        }

        if (_ink.Count < 2 || _page is null)
        {
            return ToolResult.Consumed;
        }

        var stroke = _ink.ToArray();
        OverlayItem item = _tool == OverlayTool.Sketch
            ? _recognizer.CreateSketch(stroke, _currentStyle, _page.PageIndex, _page.PageId)
            : FreehandItem.FromStroke(stroke) with { Style = _currentStyle };
        return new ToolResult(true, OverlayCommands.Add(Graph, Stamp(item, _page)));
    }

    private ToolResult ReleaseTextMarkup(PointD position)
    {
        if (_page is null)
        {
            return ToolResult.Consumed;
        }

        var end = IsFinite(position) ? position : _pressScreen;
        var rect = _page.Mapper.ToDocument(RectD.FromPoints(_pressScreen, end).Normalize()).Normalize();
        var kind = _tool switch
        {
            OverlayTool.Underline => TextMarkupKind.Underline,
            OverlayTool.StrikeOut => TextMarkupKind.StrikeOut,
            _ => TextMarkupKind.Highlight,
        };
        return new ToolResult(true)
        {
            Request = ToolRequestKind.ResolveTextMarkup,
            PageIndex = _page.PageIndex,
            PageId = _page.PageId ?? Graph.PageIdResolver?.Invoke(_page.PageIndex),
            DocumentRect = rect,
            MarkupKind = kind,
        };
    }

    private ToolResult ReleaseCreate(PointerInput input)
    {
        if (_page is null)
        {
            return ToolResult.Consumed;
        }

        var end = IsFinite(input.Position) ? input.Position : _pressScreen;
        var modifiers = _dragged ? input.Modifiers : _pressModifiers;
        if (BuildItem(_page, _pressScreen, end, modifiers, _dragged) is not { } item)
        {
            return ToolResult.Consumed;
        }

        var command = OverlayCommands.Add(Graph, item);
        return item is TextBoxItem or StickyNoteItem
            ? new ToolResult(true, command) { Request = ToolRequestKind.BeginTextEdit, ItemId = item.Id, PageIndex = item.PageIndex, PageId = item.PageId }
            : new ToolResult(true, command);
    }

    private void ApplyMove(PointerInput input)
    {
        var screenDelta = input.Position - _pressScreen;
        if (input.Shift)
        {
            screenDelta = Math.Abs(screenDelta.X) >= Math.Abs(screenDelta.Y) ? new PointD(screenDelta.X, 0) : new PointD(0, screenDelta.Y);
        }

        var moved = new List<OverlayItem>(_snapshot.Length);
        foreach (var original in _snapshot)
        {
            if (!Graph.Contains(original.Id))
            {
                continue;
            }

            var delta = _pages.GetPage(original.PageIndex) is { } page ? page.Mapper.ScreenToDocumentVector(screenDelta) : screenDelta;
            moved.Add(Translate(original, delta));
        }

        if (moved.Count > 0)
        {
            Graph.ReplaceRange(moved);
        }
    }

    private void ApplyHandleDrag(PointerInput input)
    {
        if (_handleOriginal is null || _page is null || !Graph.Contains(_handleOriginal.Id))
        {
            return;
        }

        var mapper = _page.Mapper;
        var edited = HandleDragMath.ApplyDrag(
            _handleOriginal,
            _handle,
            mapper.ToDocument(_pressScreen),
            mapper.ToDocument(input.Position),
            input.Modifiers,
            mapper);
        Graph.Replace(edited);
    }

    private void AppendInk(PointerInput input, bool force)
    {
        if (_page is null)
        {
            return;
        }

        var mapper = _page.Mapper;
        var last = mapper.ToScreen(_ink[^1].Position);
        var distance = last.DistanceTo(input.Position);
        if (distance < 1e-9 || (!force && distance < Options.InkSampleSpacingPixels))
        {
            return;
        }

        _ink.Add(new InkPoint(mapper.ToDocument(input.Position), NormalizePressure(input)));
        SetPreview(new OverlayToolPreview(CreateInkItem(), _page.PageIndex, null));
    }

    private FreehandItem CreateInkItem()
        => FreehandItem.FromStroke(_ink) with { Style = _currentStyle, PageIndex = _page?.PageIndex ?? 0 };

    private IDocumentCommand? CreateEditCommand(OverlayEditKind kind, IReadOnlyList<OverlayItem> before)
    {
        var pairs = before
            .Select(b => (Before: b, After: Graph.Find(b.Id)))
            .Where(p => p.After is not null && !Equals(p.Before, p.After))
            .ToArray();
        if (pairs.Length == 0)
        {
            return null;
        }

        var modified = Options.TimeProvider.GetLocalNow();
        var after = pairs.Select(p => p.After! with { Modified = modified }).ToArray();
        return new EditOverlayItemsCommand(Graph, kind, pairs.Select(p => p.Before), after, Guid.NewGuid());
    }

    private void ResetGesture()
    {
        _gesture = GestureKind.None;
        _page = null;
        _handleOriginal = null;
        _handle = default;
        _snapshot = [];
        _pressedItemId = null;
        _pressedItemWasSelected = false;
        _dragged = false;
        _ink.Clear();
        SetPreview(OverlayToolPreview.None);
    }

    private void SetPreview(OverlayToolPreview preview)
    {
        if (ReferenceEquals(preview, _preview) || (preview.IsEmpty && _preview.IsEmpty))
        {
            return;
        }

        _preview = preview;
        PreviewChanged?.Invoke(this, EventArgs.Empty);
    }
}
