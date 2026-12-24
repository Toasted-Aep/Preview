using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Scene3D;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using Windows.System;

namespace PreviewClone.App;

/// <summary>
/// Milestone 4 editing chrome for 3D documents (M4-DESIGN §7): the gizmo tool hookup, Esc cancelling a drag or Adjust
/// Pivot, the viewport context menu (Adjust / Reset Pivot, Duplicate, Hide), the Inspector following the selection
/// (Alt+Shift-click on a material opens the Material tab) and the scripted <c>--3d-steps</c> test switch that drives edits,
/// undo, save and export without synthesised input.
/// </summary>
public sealed partial class MainWindow
{
    private GizmoTool? _gizmoTool;
    private string? _testSavePath;

    /// <summary>Gets the gizmo tool of the 3D viewport (Esc and scripted steps).</summary>
    internal GizmoTool? GizmoTool3D => _gizmoTool;

    private static GizmoHandleKind ParseHandle(string name) => name.ToLowerInvariant() switch
    {
        "move-x" => GizmoHandleKind.AxisX,
        "move-y" => GizmoHandleKind.AxisY,
        "move-z" => GizmoHandleKind.AxisZ,
        "move-plane" or "move" => GizmoHandleKind.ScreenPlane,
        "rotate-x" => GizmoHandleKind.RingX,
        "rotate-y" => GizmoHandleKind.RingY,
        "rotate-z" => GizmoHandleKind.RingZ,
        "rotate-view" or "rotate" => GizmoHandleKind.ViewRing,
        "scale-x" => GizmoHandleKind.ScaleX,
        "scale-y" => GizmoHandleKind.ScaleY,
        "scale-z" => GizmoHandleKind.ScaleZ,
        "scale-uniform" or "scale" => GizmoHandleKind.ScaleUniform,
        "pivot" => GizmoHandleKind.Pivot,
        _ => GizmoHandleKind.None,
    };

    private static VirtualKeyModifiers ParseModifiers(string? text)
    {
        var modifiers = VirtualKeyModifiers.None;
        foreach (var part in (text ?? string.Empty).Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            modifiers |= part.ToLowerInvariant() switch
            {
                "alt" => VirtualKeyModifiers.Menu,
                "shift" => VirtualKeyModifiers.Shift,
                "ctrl" => VirtualKeyModifiers.Control,
                _ => VirtualKeyModifiers.None,
            };
        }

        return modifiers;
    }

    private void InitializeScene3DEditing()
    {
        if (Viewport3D is not { } viewport)
        {
            return;
        }

        _gizmoTool = new GizmoTool(viewport, _logger, ShowScene3DNotice);
        viewport.Tool = _gizmoTool;
        viewport.GizmoProvider = _gizmoTool.GetOverlay;
        viewport.ContextRequested += (_, dip) => Helpers.UiThread.Guard(() => Show3DContextMenu(dip));
    }

    /// <summary>Esc in a 3D document: cancels a gizmo drag, then leaves Adjust Pivot.</summary>
    /// <returns>Whether Esc was consumed.</returns>
    private bool Cancel3DInteraction()
    {
        if (_gizmoTool?.Cancel() == true)
        {
            return true;
        }

        if (_view3D is { IsAdjustingPivot: true } view)
        {
            view.IsAdjustingPivot = false;
            return true;
        }

        return false;
    }

    private void On3DSelectionChangedForEditing()
    {
        if (_view3D is not { } view)
        {
            return;
        }

        if (view.IsAdjustingPivot && view.PrimaryTransformTarget is null)
        {
            view.IsAdjustingPivot = false;
        }

        // Alt+Shift-click selects the bound material: the Inspector opens on the Material tab (M4-DESIGN §7).
        if (view.Selection.Count == 1 && view.Snapshot.FindMaterial(view.Selection[0]) is not null)
        {
            ShowInspectorTab(InspectorTab.Material3D);
        }

        _inspector?.Refresh3D(selectionChanged: true);
    }

    /// <summary>Opens the Inspector (when closed) on a tab.</summary>
    /// <param name="tab">The tab.</param>
    private void ShowInspectorTab(InspectorTab tab)
    {
        if (_inspector is null)
        {
            ((IShellHost)this).ToggleInspector();
        }

        _inspector?.SelectTab(tab);
    }

    /// <summary>Returns the one-shot save path set by the <c>savepath:</c> test step (replaces the file picker once).</summary>
    /// <returns>The path, or <see langword="null"/>.</returns>
    private string? TakeTestSavePath()
    {
        var path = _testSavePath;
        _testSavePath = null;
        return path;
    }

    private void Show3DContextMenu(Windows.Foundation.Point dip)
    {
        if (_view3D is not { } view || Viewport3D is not { } viewport)
        {
            return;
        }

        // A right-click on an object outside the selection selects it first.
        if (viewport.Pick(dip, PickMode.Group) is { } hit && !view.Selection.Any(s => ScenePath.IsDescendantOf(hit.PrimPath, s, includeSelf: true)))
        {
            view.Select([view.ResolveClickSelection(hit.PrimPath)]);
        }

        var target = view.PrimaryTransformTarget;
        var editable = target is not null && view.CanEdit;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        var adjust = new ToggleMenuFlyoutItem { Text = "Adjust Pivot", IsChecked = view.IsAdjustingPivot, IsEnabled = target is not null };
        adjust.Click += (_, _) => view.IsAdjustingPivot = adjust.IsChecked;
        menu.Items.Add(adjust);
        var reset = new MenuFlyoutItem { Text = "Reset Pivot", IsEnabled = editable };
        reset.Click += (_, _) => _ = Run3DEditAsync(v => v.ResetPivotAsync(target!));
        menu.Items.Add(reset);
        menu.Items.Add(new MenuFlyoutSeparator());
        var duplicate = new MenuFlyoutItem { Text = "Duplicate", IsEnabled = editable, Icon = new FontIcon { Glyph = "\uE8C8", FontFamily = IconFont } };
        duplicate.Click += (_, _) => _ = Run3DEditAsync(v => v.DuplicateSelectionAsync());
        menu.Items.Add(duplicate);
        if (target is not null)
        {
            var hidden = view.Snapshot.FindPrim(target)?.Visibility == PrimVisibility.Invisible;
            var visibility = new MenuFlyoutItem { Text = hidden ? "Show" : "Hide", IsEnabled = view.CanEdit, Icon = new FontIcon { Glyph = hidden ? "\uE7B3" : "\uED1A", FontFamily = IconFont } };
            visibility.Click += (_, _) => _ = Run3DEditAsync(v => v.ToggleVisibilityAsync(target));
            menu.Items.Add(visibility);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var zoom = new MenuFlyoutItem { Text = "Zoom to Selection", IsEnabled = view.Selection.Count > 0 };
        zoom.Click += (_, _) => ZoomToSelection3D();
        menu.Items.Add(zoom);
        var inspector = new MenuFlyoutItem { Text = "Show Inspector" };
        inspector.Click += (_, _) => ShowInspectorTab(view.Selection.Count == 1 && view.Snapshot.FindMaterial(view.Selection[0]) is not null ? InspectorTab.Material3D : InspectorTab.Object3D);
        menu.Items.Add(inspector);
        if (!view.CanEdit)
        {
            ToolTipService.SetToolTip(reset, view.ViewOnlyReason);
            ToolTipService.SetToolTip(duplicate, view.ViewOnlyReason);
        }

        menu.ShowAt(viewport.InputLayer, new FlyoutShowOptions { Position = dip });
    }

    /// <summary>
    /// Test switch <c>--3d-steps "step;step;…"</c>: <c>wait:&lt;s&gt;</c>, <c>select:&lt;path&gt;</c>, <c>gizmo:move|rotate|scale|none</c>,
    /// <c>hover:&lt;handle&gt;</c>, <c>drag:&lt;handle&gt;:&lt;dx&gt;,&lt;dy&gt;[:alt+shift+ctrl]</c> (DIPs), <c>hold:…</c> (no release),
    /// <c>release</c>, <c>esc</c>, <c>undo</c>, <c>redo</c>, <c>save</c>, <c>revert</c> (previous version as a copy), <c>revert-to:opened|saved</c> (in place), <c>versions</c> (Version History browser), <c>saveas:&lt;path&gt;</c>, <c>savepath:&lt;path&gt;</c> (next picker),
    /// <c>inspector:general|object|material|camera</c>, <c>pivot:on|off</c>, <c>reset-pivot</c>, <c>duplicate</c>,
    /// <c>constrain:on|off</c>, <c>export[:usd|image|sequence|movie|pdf|spatial]</c>, <c>log</c> (writes a <c>3D-STATE</c> log line),
    /// <c>frame</c> (Zoom to Selection), <c>zoom:&lt;factor&gt;</c>, <c>orbit:&lt;dx&gt;,&lt;dy&gt;</c>, <c>mark:&lt;name&gt;</c> (writes <c>3D-MARK name</c>, a sync point for capture scripts),
    /// <c>pan:&lt;dx&gt;,&lt;dy&gt;</c>, <c>play:loop|once|pause</c>, <c>time:&lt;tc&gt;</c>, <c>look:&lt;camera&gt;|viewport</c>, <c>renderer:pbr|storm|raytracer</c>,
    /// <c>click:&lt;path&gt;[:alt+shift]</c> and <c>swipe:left|right|middle:&lt;dx&gt;,&lt;dy&gt;[:shift]</c> (the real press / move / release path),
    /// <c>photoreal:on|off</c>, <c>reorient:y|z</c>, <c>add-camera:standard|immersive</c> (integration checks).
    /// Handles: move-x|y|z|plane, rotate-x|y|z|view, scale-x|y|z|uniform, pivot.
    /// </summary>
    /// <param name="script">The steps.</param>
    /// <returns>A task.</returns>
    private async Task Run3DStepsAsync(string script)
    {
        PointD? held = null;
        foreach (var raw in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = raw.IndexOf(':', StringComparison.Ordinal);
            var name = (colon < 0 ? raw : raw[..colon]).ToLowerInvariant();
            var arg = colon < 0 ? string.Empty : raw[(colon + 1)..];
            if (_view3D is not { } view)
            {
                _logger.LogWarning("3D-STEP {Step} skipped: no 3D document.", raw);
                return;
            }

            try
            {
                switch (name)
                {
                    case "wait":
                        await Task.Delay(TimeSpan.FromSeconds(double.Parse(arg, CultureInfo.InvariantCulture)));
                        break;
                    case "select":
                        view.Select(arg.Split(',', StringSplitOptions.RemoveEmptyEntries));
                        break;
                    case "click" when Viewport3D is { } clickViewport:
                        ScriptedClick(view, clickViewport, arg);
                        break;
                    case "swipe" when Viewport3D is { } swipeViewport:
                        await ScriptedSwipeAsync(view, swipeViewport, arg);
                        break;
                    case "gizmo":
                        SetGizmoMode(arg.ToLowerInvariant() switch
                        {
                            "move" => TransformGizmoMode.Translate,
                            "rotate" => TransformGizmoMode.Rotate,
                            "scale" => TransformGizmoMode.Scale,
                            _ => TransformGizmoMode.None,
                        });
                        break;
                    case "hover":
                        if (_gizmoTool is not null && _gizmoTool.TryGetHandlePixel(view, ParseHandle(arg), out var hover))
                        {
                            _gizmoTool.OnHover(view, hover);
                        }

                        break;
                    case "drag":
                    case "hold":
                        held = await ScriptedDragAsync(view, arg, release: name == "drag");
                        break;
                    case "release":
                        if (held is { } at && _gizmoTool is not null)
                        {
                            _gizmoTool.OnReleased(view, at, cancelled: false);
                            held = null;
                            await WaitForGizmoAsync();
                        }

                        break;
                    case "esc":
                        if (!Cancel3DInteraction() && view.Selection.Count > 0)
                        {
                            view.Select([]);
                        }

                        held = null;
                        await WaitForGizmoAsync();
                        break;
                    case "undo":
                        await ViewModel.UndoCommand.ExecuteAsync(null);
                        break;
                    case "redo":
                        await ViewModel.RedoCommand.ExecuteAsync(null);
                        break;
                    case "save":
                        await ViewModel.SaveCommand.ExecuteAsync(null);
                        break;
                    case "revert":
                        await ViewModel.RestorePreviousCopyAsync();
                        break;
                    case "revert-to":
                        await ViewModel.RevertToAsync(arg.Equals("saved", StringComparison.OrdinalIgnoreCase) ? PreviewClone.Core.Abstractions.Persistence.VersionMark.LastSaved : PreviewClone.Core.Abstractions.Persistence.VersionMark.LastOpened);
                        break;
                    case "versions":
                        ShowVersionHistory();
                        break;
                    case "saveas":
                        _testSavePath = arg;
                        await ViewModel.SaveAsCommand.ExecuteAsync(null);
                        break;
                    case "savepath":
                        _testSavePath = arg;
                        break;
                    case "inspector":
                        ShowInspectorTab(arg.ToLowerInvariant() switch
                        {
                            "object" => InspectorTab.Object3D,
                            "material" => InspectorTab.Material3D,
                            "camera" => InspectorTab.Camera3D,
                            _ => InspectorTab.General,
                        });
                        break;
                    case "pivot":
                        view.IsAdjustingPivot = !string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "reset-pivot" when view.PrimaryTransformTarget is { } pivotTarget:
                        await Run3DEditAsync(v => v.ResetPivotAsync(pivotTarget));
                        break;
                    case "duplicate":
                        await Run3DEditAsync(v => v.DuplicateSelectionAsync());
                        break;
                    case "constrain":
                        view.ConstrainProportions = !string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "export":
                        _ = ViewModel.Export3DAsync(string.IsNullOrEmpty(arg) ? null : arg);
                        break;
                    case "log":
                        await Log3DStateAsync(view);
                        break;
                    case "frame":
                        Viewport3D?.ZoomToSelection();
                        break;
                    case "zoom" when Viewport3D is { } zoomViewport:
                        var size = zoomViewport.ViewportPixels;
                        if (view.Orbit.Zoom(double.Parse(arg, CultureInfo.InvariantCulture), new PointD(size.Width / 2, size.Height / 2), size))
                        {
                            view.OnNavigated();
                        }

                        break;
                    case "orbit" when arg.Split(',') is [var ox, var oy]:
                        if (view.Orbit.Orbit(double.Parse(ox, CultureInfo.InvariantCulture), double.Parse(oy, CultureInfo.InvariantCulture)))
                        {
                            view.OnNavigated();
                        }

                        break;
                    case "mark":
                        _logger.LogInformation("3D-MARK {Mark}", arg);
                        break;
                    case "pan" when arg.Split(',') is [var px, var py] && Viewport3D is { } panViewport:
                        if (view.Orbit.Pan(double.Parse(px, CultureInfo.InvariantCulture), double.Parse(py, CultureInfo.InvariantCulture), panViewport.ViewportPixels.Height))
                        {
                            view.OnNavigated();
                        }

                        break;
                    case "play":
                        // play:loop starts looping playback, play:once is Alt-click Play, play:pause pauses.
                        if (string.Equals(arg, "pause", StringComparison.OrdinalIgnoreCase))
                        {
                            if (view.Clock is { IsPlaying: true })
                            {
                                view.TogglePlay();
                            }
                        }
                        else
                        {
                            view.TogglePlay(once: string.Equals(arg, "once", StringComparison.OrdinalIgnoreCase));
                        }

                        break;
                    case "time":
                        view.Scrub(double.Parse(arg, CultureInfo.InvariantCulture));
                        break;
                    case "look":
                        view.LookThrough(string.IsNullOrEmpty(arg) || arg == "viewport" ? null : arg);
                        break;
                    case "renderer":
                        var backend = arg.ToLowerInvariant() switch
                        {
                            "storm" => RendererBackend3D.OpenUsdStorm,
                            "raytracer" => RendererBackend3D.Raytracer,
                            _ => RendererBackend3D.Direct3D12Pbr,
                        };
                        if (Viewport3D?.IsBackendAvailable(backend, out var unavailable) == false)
                        {
                            _logger.LogWarning("3D-STEP {Step} skipped: {Reason}", raw, unavailable);
                        }
                        else
                        {
                            view.Backend = backend;
                        }

                        break;
                    case "photoreal":
                        view.Appearance = view.Appearance with { PhotorealRendering = !string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) };
                        break;
                    case "reorient":
                        await Run3DEditAsync(v => v.ReorientStageAsync(string.Equals(arg, "z", StringComparison.OrdinalIgnoreCase) ? UpAxis.Z : UpAxis.Y));
                        break;
                    case "add-camera" when Viewport3D is { } cameraViewport:
                        var kind = string.Equals(arg, "immersive", StringComparison.OrdinalIgnoreCase) ? CameraKind.Immersive : CameraKind.Standard;
                        var added = await view.AddCameraAtViewpointAsync(kind, cameraViewport.Aspect);
                        _logger.LogInformation("3D-STEP added camera {Path} ({Kind})", added, kind);
                        break;
                    default:
                        _logger.LogWarning("3D-STEP {Step}: unknown step.", raw);
                        continue;
                }

                _logger.LogInformation("3D-STEP {Step} done", raw);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "3D-STEP {Step} failed.", raw);
            }
        }

        _logger.LogInformation("3D-STEPS finished");
    }

    /// <summary>
    /// Clicks the projected centre of a prim (<c>click:/Prim/Path[:alt+shift]</c>) through the viewport's own press and release
    /// path, so the tool, the drag decision and the selection run exactly as with a real pointer.
    /// </summary>
    private static void ScriptedClick(Scene3DDocumentView view, Scene3D.Scene3DViewport viewport, string arg)
    {
        var parts = arg.Split(':');
        var bounds = view.BoundsOf([parts[0]]);
        if (!bounds.IsFinite || !view.Orbit.Camera.TryProject(bounds.Center, viewport.ViewportPixels, out var pixel, out _))
        {
            throw new InvalidOperationException($"{parts[0]} is not on screen.");
        }

        viewport.PressAt(view, pixel, ViewportButtons.Primary, ParseModifiers(parts.Length > 1 ? parts[1] : null));
        viewport.ReleaseAt(view, pixel);
    }

    /// <summary>Drags across the viewport (<c>swipe:left|right|middle:&lt;dx&gt;,&lt;dy&gt;[:shift]</c>, DIPs) from a point beside the scene centre.</summary>
    private static async Task ScriptedSwipeAsync(Scene3DDocumentView view, Scene3D.Scene3DViewport viewport, string arg)
    {
        if (arg.Split(':') is not [var button, var delta, .. var rest] || delta.Split(',') is not [var sx, var sy])
        {
            throw new ArgumentException($"Use swipe:<button>:<dx>,<dy>[:mods], not '{arg}'.");
        }

        var buttons = button.ToLowerInvariant() switch
        {
            "right" => ViewportButtons.Secondary,
            "middle" => ViewportButtons.Middle,
            _ => ViewportButtons.Primary,
        };
        var modifiers = ParseModifiers(rest is [var mods, ..] ? mods : null);
        var scale = viewport.CompositionScale;
        var dx = double.Parse(sx, CultureInfo.InvariantCulture) * scale;
        var dy = double.Parse(sy, CultureInfo.InvariantCulture) * scale;
        var size = viewport.ViewportPixels;
        var start = new PointD(size.Width * 0.12, size.Height * 0.8);
        const int Steps = 8;
        viewport.PressAt(view, start, buttons, modifiers);
        for (var i = 1; i <= Steps; i++)
        {
            await Task.Delay(30);
            viewport.MoveTo(view, new PointD(start.X + (dx * i / Steps), start.Y + (dy * i / Steps)), modifiers);
        }

        viewport.ReleaseAt(view, new PointD(start.X + dx, start.Y + dy));
    }

    private async Task<PointD?> ScriptedDragAsync(Scene3DDocumentView view, string arg, bool release)
    {
        var parts = arg.Split(':');
        double dx = 0, dy = 0;
        string? targetPrim = null;
        if (_gizmoTool is not { } tool || parts.Length < 2)
        {
            throw new ArgumentException($"Use drag:<handle>:<dx>,<dy>[:mods] or drag:<handle>:<prim path>[:mods], not '{arg}'.");
        }

        if (parts[1].StartsWith('/'))
        {
            targetPrim = parts[1]; // drag onto the top centre of a prim (surface snap tests)
        }
        else if (parts[1].Split(',') is not [var sx, var sy]
            || !double.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out dx)
            || !double.TryParse(sy, NumberStyles.Float, CultureInfo.InvariantCulture, out dy))
        {
            throw new ArgumentException($"Use drag:<handle>:<dx>,<dy>[:mods], not '{arg}'.");
        }

        var handle = ParseHandle(parts[0]);
        var modifiers = ParseModifiers(parts.Length > 2 ? parts[2] : null);
        if (!tool.TryGetHandlePixel(view, handle, out var start))
        {
            throw new InvalidOperationException($"The {parts[0]} handle is not visible.");
        }

        if (!tool.OnPressed(view, start, modifiers))
        {
            throw new InvalidOperationException($"The {parts[0]} handle did not take the press.");
        }

        var scale = Viewport3D?.CompositionScale ?? 1.0;
        if (targetPrim is not null && Viewport3D is { } viewport)
        {
            var bounds = view.BoundsOf([targetPrim]);
            var up = view.Snapshot.StageInfo.UpAxis == UpAxis.Z ? System.Numerics.Vector3.UnitZ : System.Numerics.Vector3.UnitY;
            var top = bounds.Center + (up * System.Numerics.Vector3.Dot(bounds.Size, up) * 0.5f);
            if (!bounds.IsFinite || !view.Orbit.Camera.TryProject(top, viewport.ViewportPixels, out var target, out _))
            {
                throw new InvalidOperationException($"{targetPrim} is not on screen.");
            }

            dx = (target.X - start.X) / scale;
            dy = (target.Y - start.Y) / scale;
        }

        var end = start;
        const int Steps = 16;
        for (var i = 1; i <= Steps; i++)
        {
            await Task.Delay(40);
            end = new PointD(start.X + (dx * scale * i / Steps), start.Y + (dy * scale * i / Steps));
            tool.OnMoved(view, end, modifiers);
        }

        if (!release)
        {
            return end;
        }

        await Task.Delay(150);
        tool.OnReleased(view, end, cancelled: false);
        await WaitForGizmoAsync();
        return null;
    }

    private async Task WaitForGizmoAsync()
    {
        for (var i = 0; i < 300 && _gizmoTool is { IsBusy: true }; i++)
        {
            await Task.Delay(50);
        }
    }

    private async Task Log3DStateAsync(Scene3DDocumentView view)
    {
        var culture = CultureInfo.InvariantCulture;
        string V(System.Numerics.Vector3 v) => string.Format(culture, "({0:0.###},{1:0.###},{2:0.###})", v.X, v.Y, v.Z);
        var doc = view.Document;
        var state = string.Format(
            culture,
            "3D-STATE selection=[{0}] prims={1} dirty={2} undo={3} forked={4} file={5}",
            string.Join(",", view.Selection),
            view.Snapshot.Prims.Count,
            doc.IsDirty,
            doc.UndoStack.UndoDescription ?? "-",
            view.Session.IsForked,
            doc.FilePath ?? "-");
        if (view.PrimaryTransformTarget is { } target)
        {
            var trs = await view.GetLocalTransformAsync(target);
            state += string.Format(culture, " target={0} t={1} r={2} s={3} pivot={4}", target, V(trs.Translate), V(trs.RotateXyzDegrees), V(trs.Scale), V(trs.Pivot));
        }

        var bound = view.Snapshot.Materials.Where(m => m.BoundChannels != MaterialChannels.None).Select(m => $"{m.Path}:{m.BoundChannels}");
        state += $" bound=[{string.Join(",", bound)}]";
        var camera = view.Orbit.Camera;
        state += string.Format(culture, " camera={0}->{1} fov={2:0.###}", V(camera.Position), V(camera.Target), camera.VerticalFovRadians);
        state += string.Format(
            culture,
            " time={0:0.##} playing={1} once={2} backend={3} photoreal={4} up={5} cameras=[{6}] active={7} locked={8} hidden=[{9}] policy={10} viewOnly={11}",
            view.TimeCode,
            view.Clock?.IsPlaying == true,
            view.Clock?.PlayOnce == true,
            view.Backend,
            view.Appearance.PhotorealRendering,
            view.Snapshot.StageInfo.UpAxis,
            string.Join(",", view.Snapshot.Cameras.Select(c => $"{c.Path}:{c.Kind}{(c.IsLocked ? ":locked" : string.Empty)}")),
            view.ActiveCameraPath ?? "viewport",
            view.IsCameraLocked,
            string.Join(",", view.Snapshot.Prims.Where(p => p.Visibility == PrimVisibility.Invisible).Select(p => p.Path)),
            view.Session.EditPolicy,
            view.ViewOnlyReason ?? "-");
        _logger.LogInformation("{State}", state);
    }
}
