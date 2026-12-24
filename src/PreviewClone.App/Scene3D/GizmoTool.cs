using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using Windows.System;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// The Move / Rotate / Scale gizmos of the 3D viewport (M4-DESIGN §7): RGB axis handles plus the Gray screen-plane handle,
/// view ring and uniform-scale centre, drawn at constant screen size by the renderer's gizmo pass from the
/// <see cref="GetOverlay"/> description. Hovering highlights a handle; a drag previews live (edits applied straight to the
/// session), shows a numeric readout, and commits one <see cref="Scene3DCommand"/> on release; Esc cancels and restores.
/// Alt+Drag duplicates the objects first (one undo step); Shift+Drag on the Gray move handle snaps the pivot onto the surface
/// under the cursor and aligns the object's up axis to its normal (Ctrl keeps the orientation); Ctrl snaps other drags.
/// With Adjust Pivot on, the pivot handle drags the pivot in the screen plane.
/// </summary>
internal sealed class GizmoTool : IScene3DViewportTool
{
    private const double PivotHitRadiusPx = 9;
    private const long RaycastTriangleBudget = 4_000_000;

    private readonly Scene3DViewport _viewport;
    private readonly ILogger _logger;
    private readonly Action<string> _notice;
    private GizmoHandleKind _hovered;
    private GizmoLayout? _layout;
    private float _layoutScale;
    private Drag? _drag;

    /// <summary>Initializes the tool.</summary>
    /// <param name="viewport">The viewport it serves (camera, picking, readout).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="notice">Shows a brief notice over the canvas (view-only reason, failures).</param>
    public GizmoTool(Scene3DViewport viewport, ILogger logger, Action<string> notice)
    {
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _notice = notice ?? throw new ArgumentNullException(nameof(notice));
    }

    /// <summary>Gets the gizmo layout in physical pixels (the default DIP sizes times the composition scale).</summary>
    public GizmoLayout Layout
    {
        get
        {
            var scale = (float)Math.Clamp(_viewport.CompositionScale, 0.5, 4.0);
            if (_layout is null || MathF.Abs(_layoutScale - scale) > 1e-3f)
            {
                var d = GizmoLayout.Default;
                _layout = new GizmoLayout(d.AxisLengthPx * scale, d.HitRadiusPx * scale, d.RingRadiusPx * scale, d.ViewRingRadiusPx * scale, d.CenterHalfSizePx * scale, d.ScaleCubeHalfSizePx * scale, d.RingSegments);
                _layoutScale = scale;
            }

            return _layout;
        }
    }

    /// <summary>Gets the snapping increments used while Ctrl is held.</summary>
    public GizmoSnapSettings Snap { get; } = GizmoSnapSettings.Default;

    /// <summary>Gets a value indicating whether a gizmo drag is in progress (Esc cancels it).</summary>
    public bool IsDragging => _drag is { Ended: false };

    /// <summary>Gets a value indicating whether a drag is in progress or still committing.</summary>
    public bool IsBusy => _drag is not null;

    /// <summary>Gets the handle under the cursor (hover highlight).</summary>
    public GizmoHandleKind HoveredHandle => _hovered;

    /// <summary>Describes the gizmo overlay of the frame (the viewport's <see cref="Scene3DViewport.GizmoProvider"/>).</summary>
    /// <param name="view">The document view.</param>
    /// <returns>The overlay, or <see langword="null"/> when nothing transformable is selected.</returns>
    public GizmoOverlay? GetOverlay(Scene3DDocumentView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var mode = view.ViewState.GizmoMode;
        if (mode == TransformGizmoMode.None && !view.IsAdjustingPivot)
        {
            return null;
        }

        if (!TryGetFrame(view, out var pivot, out var orientation))
        {
            return null;
        }

        var drag = _drag is { Ended: false } d && ReferenceEquals(d.View, view) ? d : null;
        if (drag is not null)
        {
            pivot = drag.CurrentPivot;
            orientation = drag.Orientation;
        }

        return new GizmoOverlay(mode, pivot, orientation, Layout, drag is null ? _hovered : GizmoHandleKind.None, drag?.Handle ?? GizmoHandleKind.None, view.IsAdjustingPivot);
    }

    /// <summary>
    /// Returns a viewport pixel that lies on a handle of the current gizmo (scripted test drags and hover screenshots; the
    /// point is verified with the same hit-test the pointer uses).
    /// </summary>
    /// <param name="view">The document view.</param>
    /// <param name="handle">The handle.</param>
    /// <param name="pixel">The pixel.</param>
    /// <returns>Whether the handle is visible and was found.</returns>
    public bool TryGetHandlePixel(Scene3DDocumentView view, GizmoHandleKind handle, out PointD pixel)
    {
        ArgumentNullException.ThrowIfNull(view);
        pixel = default;
        if (!TryGetFrame(view, out var pivot, out var orientation))
        {
            return false;
        }

        var camera = view.Orbit.Camera;
        var viewport = _viewport.ViewportPixels;
        var px = GizmoMath.ScreenConstantScale(camera, pivot, viewport.Height, 1f);
        var layout = Layout;
        var candidates = new List<Vector3>();
        var axisIndex = GizmoMath.AxisIndex(handle);
        switch (handle)
        {
            case GizmoHandleKind.AxisX or GizmoHandleKind.AxisY or GizmoHandleKind.AxisZ:
                foreach (var f in new[] { 0.75f, 0.6f, 0.9f, 0.45f })
                {
                    candidates.Add(pivot + (Row(orientation, axisIndex!.Value) * layout.AxisLengthPx * f * px));
                }

                break;
            case GizmoHandleKind.ScaleX or GizmoHandleKind.ScaleY or GizmoHandleKind.ScaleZ:
                foreach (var f in new[] { 1f, 0.97f, 0.9f, 0.75f })
                {
                    candidates.Add(pivot + (Row(orientation, axisIndex!.Value) * layout.AxisLengthPx * f * px));
                }

                break;
            case GizmoHandleKind.RingX or GizmoHandleKind.RingY or GizmoHandleKind.RingZ or GizmoHandleKind.ViewRing:
            {
                var axis = handle == GizmoHandleKind.ViewRing ? camera.Forward : SafeNormalize(Row(orientation, axisIndex!.Value), Vector3.UnitX);
                var (u, v) = GizmoMath.PerpendicularBasis(axis);
                var radius = (handle == GizmoHandleKind.ViewRing ? layout.ViewRingRadiusPx : layout.RingRadiusPx) * px;
                for (var degrees = 0; degrees < 360; degrees += 10)
                {
                    var a = degrees * MathF.PI / 180f;
                    candidates.Add(pivot + (((u * MathF.Cos(a)) + (v * MathF.Sin(a))) * radius));
                }

                break;
            }

            default:
                candidates.Add(pivot);
                break;
        }

        foreach (var point in candidates)
        {
            if (camera.TryProject(point, viewport, out var p, out _) && HitTest(view, p) == handle)
            {
                pixel = p;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public void OnHover(Scene3DDocumentView view, PointD pixel)
    {
        var handle = HitTest(view, pixel);
        if (handle != _hovered)
        {
            _hovered = handle;
            view.Invalidate();
        }
    }

    /// <inheritdoc />
    public bool OnPressed(Scene3DDocumentView view, PointD pixel, VirtualKeyModifiers modifiers)
    {
        if (_drag is { Ended: false })
        {
            return true;
        }

        var handle = HitTest(view, pixel);
        if (handle == GizmoHandleKind.None)
        {
            return false;
        }

        if (!view.CanEdit)
        {
            _notice(view.ViewOnlyReason ?? "This 3D document is view only.");
            return true;
        }

        if (!TryGetFrame(view, out var pivot, out var orientation) || view.PrimaryTransformTarget is not { } primary)
        {
            return false;
        }

        var alt = modifiers.HasFlag(VirtualKeyModifiers.Menu);
        var shift = modifiers.HasFlag(VirtualKeyModifiers.Shift);
        string[] targets = handle == GizmoHandleKind.Pivot ? [primary] : [.. view.TransformTargets];
        var drag = new Drag(view, handle, view.ViewState.GizmoMode, view.Orbit.Camera, _viewport.ViewportPixels, pixel, pivot, orientation)
        {
            Duplicate = alt && handle != GizmoHandleKind.Pivot,
            SurfaceSnap = shift && handle == GizmoHandleKind.ScreenPlane,
            CurrentPixel = pixel,
        };
        foreach (var path in targets)
        {
            drag.Targets.Add(new Target(path, view.ParentWorldOf(path), view.WorldOf(path)));
        }

        if (GizmoMath.AxisIndex(handle) is { } axis && handle is GizmoHandleKind.ScaleX or GizmoHandleKind.ScaleY or GizmoHandleKind.ScaleZ)
        {
            var ray = drag.Camera.GetRay(pixel, drag.Viewport);
            drag.ScaleStartParameter = GizmoMath.TryAxisParameter(ray, pivot, Row(orientation, axis), out var p) ? p : 0f;
        }

        _drag = drag;
        _hovered = GizmoHandleKind.None;
        drag.Ready = PrepareAsync(drag);
        view.Invalidate();
        return true;
    }

    /// <inheritdoc />
    public void OnMoved(Scene3DDocumentView view, PointD pixel, VirtualKeyModifiers modifiers)
    {
        if (_drag is not { Ended: false } drag || !ReferenceEquals(drag.View, view))
        {
            return;
        }

        drag.CurrentPixel = pixel;
        drag.Modifiers = modifiers;
        if (drag.Ready.IsCompletedSuccessfully)
        {
            Update(drag);
        }
    }

    /// <inheritdoc />
    public void OnReleased(Scene3DDocumentView view, PointD pixel, bool cancelled)
    {
        if (_drag is not { Ended: false } drag || !ReferenceEquals(drag.View, view))
        {
            return;
        }

        drag.Ended = true;
        drag.Cancelled |= cancelled;
        drag.CurrentPixel = pixel;
        _ = FinishAsync(drag);
    }

    /// <summary>Esc: cancels the drag in progress and restores the objects.</summary>
    /// <returns>Whether a drag was cancelled.</returns>
    public bool Cancel()
    {
        if (_drag is not { Ended: false } drag)
        {
            return false;
        }

        drag.Ended = true;
        drag.Cancelled = true;
        _ = FinishAsync(drag);
        return true;
    }

    private static Vector3 Row(Matrix4x4 m, int index) => index switch
    {
        0 => new Vector3(m.M11, m.M12, m.M13),
        1 => new Vector3(m.M21, m.M22, m.M23),
        _ => new Vector3(m.M31, m.M32, m.M33),
    };

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        var length = v.Length();
        return length > 1e-12f && float.IsFinite(length) ? v / length : fallback;
    }

    private static string F(float value) => value.ToString("0.###", CultureInfo.CurrentCulture);

    private static string AxisName(int? axis) => axis switch
    {
        0 => "X",
        1 => "Y",
        2 => "Z",
        _ => string.Empty,
    };

    private static bool RayBox(Ray3D ray, BoundingBox3D box, out float tNear)
    {
        tNear = 0f;
        var tMin = float.NegativeInfinity;
        var tMax = float.PositiveInfinity;
        for (var i = 0; i < 3; i++)
        {
            var o = i == 0 ? ray.Origin.X : i == 1 ? ray.Origin.Y : ray.Origin.Z;
            var d = i == 0 ? ray.Direction.X : i == 1 ? ray.Direction.Y : ray.Direction.Z;
            var min = i == 0 ? box.Min.X : i == 1 ? box.Min.Y : box.Min.Z;
            var max = i == 0 ? box.Max.X : i == 1 ? box.Max.Y : box.Max.Z;
            if (MathF.Abs(d) < 1e-12f)
            {
                if (o < min || o > max)
                {
                    return false;
                }

                continue;
            }

            var t1 = (min - o) / d;
            var t2 = (max - o) / d;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
            }

            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            if (tMin > tMax)
            {
                return false;
            }
        }

        tNear = MathF.Max(tMin, 0f);
        return tMax >= 0f;
    }

    private static bool RayTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        // Möller–Trumbore, double-sided.
        t = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f)
        {
            return false;
        }

        var inv = 1f / det;
        var s = origin - a;
        var u = Vector3.Dot(s, p) * inv;
        // A small tolerance keeps rays through a shared edge (e.g. the exact centre of a quad) from slipping between its triangles.
        const float Edge = 1e-5f;
        if (u < -Edge || u > 1f + Edge)
        {
            return false;
        }

        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(direction, q) * inv;
        if (v < -Edge || u + v > 1f + Edge)
        {
            return false;
        }

        t = Vector3.Dot(e2, q) * inv;
        return t > 1e-6f;
    }

    private GizmoHandleKind HitTest(Scene3DDocumentView view, PointD pixel)
    {
        var mode = view.ViewState.GizmoMode;
        if ((mode == TransformGizmoMode.None && !view.IsAdjustingPivot) || !TryGetFrame(view, out var pivot, out var orientation))
        {
            return GizmoHandleKind.None;
        }

        var camera = view.Orbit.Camera;
        var viewport = _viewport.ViewportPixels;
        if (view.IsAdjustingPivot && camera.TryProject(pivot, viewport, out var c, out _))
        {
            var dx = pixel.X - c.X;
            var dy = pixel.Y - c.Y;
            var radius = PivotHitRadiusPx * _viewport.CompositionScale;
            if ((dx * dx) + (dy * dy) <= radius * radius)
            {
                return GizmoHandleKind.Pivot;
            }
        }

        try
        {
            return GizmoMath.HitTest(mode, camera, viewport, pivot, orientation, pixel, Layout);
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "Gizmo hit-test failed.");
            return GizmoHandleKind.None;
        }
    }

    private bool TryGetFrame(Scene3DDocumentView view, out Vector3 pivot, out Matrix4x4 orientation)
    {
        pivot = default;
        orientation = Matrix4x4.Identity;
        if (view.PrimaryTransformTarget is not { } path)
        {
            return false;
        }

        var world = view.WorldOf(path);
        pivot = Vector3.Transform(view.CachedPivotOf(path), world);
        if (view.ViewState.GizmoMode == TransformGizmoMode.Scale)
        {
            // Scale handles follow the object's own axes (a local scale); Move and Rotate use the world axes.
            var x = SafeNormalize(Row(world, 0), Vector3.UnitX);
            var y = SafeNormalize(Row(world, 1), Vector3.UnitY);
            var z = SafeNormalize(Row(world, 2), Vector3.UnitZ);
            orientation = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        }

        return float.IsFinite(pivot.X) && float.IsFinite(pivot.Y) && float.IsFinite(pivot.Z);
    }

    private async Task PrepareAsync(Drag drag)
    {
        var view = drag.View;
        var reserved = new List<string>();
        foreach (var target in drag.Targets)
        {
            target.Start = await view.GetLocalTransformAsync(target.SourcePath).ConfigureAwait(true);
        }

        if (drag.Duplicate)
        {
            foreach (var target in drag.Targets)
            {
                if (drag.Ended)
                {
                    break;
                }

                var applied = (DuplicatePrimEdit)await view.PreviewAsync(new DuplicatePrimEdit(target.SourcePath, view.MakeCopyPath(target.SourcePath, reserved))).ConfigureAwait(true);
                drag.Applied.Add(applied);
                target.HasCopy = true;
                target.Path = applied.NewPath ?? target.SourcePath;
            }
        }

        if (!drag.Ended)
        {
            Update(drag);
        }
    }

    private void Update(Drag drag)
    {
        try
        {
            Compute(drag);
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "The gizmo drag could not be evaluated.");
            return;
        }

        var scale = _viewport.CompositionScale;
        _viewport.ShowReadout(drag.Readout, new PointD(drag.CurrentPixel.X / scale, drag.CurrentPixel.Y / scale));
        drag.View.Invalidate();
        if (drag.Handle != GizmoHandleKind.Pivot)
        {
            _ = PumpPreviewAsync(drag);
        }
    }

    private void Compute(Drag drag)
    {
        var camera = drag.Camera;
        var viewport = drag.Viewport;
        var startRay = camera.GetRay(drag.StartPixel, viewport);
        var ray = camera.GetRay(drag.CurrentPixel, viewport);
        var ctrl = drag.Modifiers.HasFlag(VirtualKeyModifiers.Control);
        var axisIndex = GizmoMath.AxisIndex(drag.Handle);
        var prefix = drag.Duplicate ? "Copy · " : string.Empty;
        var gizmoWorld = GizmoMath.ScreenConstantScale(camera, drag.StartPivot, viewport.Height, Layout.AxisLengthPx);

        switch (drag.Handle)
        {
            case GizmoHandleKind.Pivot:
            {
                var delta = GizmoMath.TryScreenPlaneDrag(startRay, ray, drag.StartPivot, camera.Forward, out var d) ? d : Vector3.Zero;
                drag.CurrentPivot = drag.StartPivot + delta;
                foreach (var target in drag.Targets)
                {
                    target.Current = target.Start;
                }

                drag.Readout = string.Format(CultureInfo.CurrentCulture, "Pivot {0}, {1}, {2}", F(drag.CurrentPivot.X), F(drag.CurrentPivot.Y), F(drag.CurrentPivot.Z));
                return;
            }

            case GizmoHandleKind.AxisX or GizmoHandleKind.AxisY or GizmoHandleKind.AxisZ:
            {
                var axis = SafeNormalize(Row(drag.Orientation, axisIndex!.Value), Vector3.UnitX);
                var amount = GizmoMath.TryAxisDrag(startRay, ray, drag.StartPivot, axis, out var a) ? a : 0f;
                if (ctrl)
                {
                    amount = GizmoMath.Snap(amount, GizmoMath.SuggestTranslateIncrement(gizmoWorld));
                }

                MoveAll(drag, axis * amount);
                drag.Readout = string.Format(CultureInfo.CurrentCulture, "{0}{1} {2}{3}", prefix, AxisName(axisIndex), amount >= 0 ? "+" : string.Empty, F(amount));
                return;
            }

            case GizmoHandleKind.ScreenPlane:
            {
                if (drag.SurfaceSnap && SurfaceSnap(drag, ray, align: !ctrl, prefix))
                {
                    return;
                }

                var delta = GizmoMath.TryScreenPlaneDrag(startRay, ray, drag.StartPivot, camera.Forward, out var d) ? d : Vector3.Zero;
                if (ctrl && !drag.SurfaceSnap)
                {
                    delta = GizmoMath.Snap(delta, GizmoMath.SuggestTranslateIncrement(gizmoWorld));
                }

                MoveAll(drag, delta);
                drag.Readout = string.Format(CultureInfo.CurrentCulture, "{0}Δ {1}, {2}, {3}", prefix, F(delta.X), F(delta.Y), F(delta.Z));
                return;
            }

            case GizmoHandleKind.RingX or GizmoHandleKind.RingY or GizmoHandleKind.RingZ or GizmoHandleKind.ViewRing:
            {
                var axis = drag.Handle == GizmoHandleKind.ViewRing ? camera.Forward : SafeNormalize(Row(drag.Orientation, axisIndex!.Value), Vector3.UnitX);
                var radius = drag.Handle == GizmoHandleKind.ViewRing ? Layout.ViewRingRadiusPx : Layout.RingRadiusPx;
                var wrapped = GizmoMath.RingDragDegrees(camera, viewport, drag.StartPivot, axis, drag.StartPixel, drag.CurrentPixel, radius);
                drag.TotalDegrees = GizmoMath.UnwrapDegrees(drag.TotalDegrees, wrapped);
                var degrees = ctrl ? GizmoMath.Snap(drag.TotalDegrees, Snap.RotateDegrees) : drag.TotalDegrees;
                foreach (var target in drag.Targets)
                {
                    target.Current = MathF.Abs(degrees) < 1e-6f
                        ? target.Start
                        : target.Start.RotatedAboutAxis(TransformTrs.WorldAxisToParent(target.ParentWorld, axis), degrees);
                }

                drag.CurrentPivot = drag.StartPivot;
                drag.Readout = string.Format(CultureInfo.CurrentCulture, "{0}{1} {2}°", prefix, drag.Handle == GizmoHandleKind.ViewRing ? "View" : AxisName(axisIndex), degrees.ToString("0.#", CultureInfo.CurrentCulture));
                return;
            }

            case GizmoHandleKind.ScaleX or GizmoHandleKind.ScaleY or GizmoHandleKind.ScaleZ or GizmoHandleKind.ScaleUniform:
            {
                float factor;
                if (drag.Handle == GizmoHandleKind.ScaleUniform)
                {
                    factor = GizmoMath.UniformScaleFactor(drag.StartPixel, drag.CurrentPixel, 100f * (float)_viewport.CompositionScale);
                }
                else
                {
                    var axis = SafeNormalize(Row(drag.Orientation, axisIndex!.Value), Vector3.UnitX);
                    factor = GizmoMath.TryAxisParameter(ray, drag.StartPivot, axis, out var p) ? GizmoMath.AxisScaleFactor(drag.ScaleStartParameter, p) : 1f;
                }

                if (ctrl)
                {
                    factor = Math.Max(Snap.ScaleIncrement, GizmoMath.Snap(factor, Snap.ScaleIncrement));
                }

                var constrain = drag.View.ConstrainProportions;
                foreach (var target in drag.Targets)
                {
                    target.Current = target.Start with { Scale = GizmoMath.ApplyScale(target.Start.Scale, drag.Handle == GizmoHandleKind.ScaleUniform ? null : axisIndex, factor, constrain) };
                }

                drag.CurrentPivot = drag.StartPivot;
                var label = drag.Handle == GizmoHandleKind.ScaleUniform || constrain ? string.Empty : AxisName(axisIndex) + " ";
                drag.Readout = string.Format(CultureInfo.CurrentCulture, "{0}{1}× {2}", prefix, label, factor.ToString("0.00", CultureInfo.CurrentCulture));
                return;
            }
        }
    }

    private void MoveAll(Drag drag, Vector3 worldDelta)
    {
        foreach (var target in drag.Targets)
        {
            target.Current = worldDelta == Vector3.Zero ? target.Start : target.Start.TranslatedInWorld(target.ParentWorld, worldDelta);
        }

        drag.CurrentPivot = drag.StartPivot + worldDelta;
    }

    private bool SurfaceSnap(Drag drag, Ray3D ray, bool align, string prefix)
    {
        var view = drag.View;
        var excluded = drag.Targets.SelectMany(t => new[] { t.SourcePath, t.Path }).Distinct(StringComparer.Ordinal).ToArray();
        if (!TryRaycast(view, ray, drag.CurrentPixel, excluded, out var hit, out var normal, out var hitPath))
        {
            return false;
        }

        var primary = drag.Targets[^1];
        foreach (var target in drag.Targets)
        {
            var trs = target.Start;
            if (align)
            {
                // Align the object's up axis (the stage up axis in its own frame) with the surface normal.
                var stageUp = view.Snapshot.StageInfo.UpAxis == UpAxis.Z ? Vector3.UnitZ : Vector3.UnitY;
                var up = SafeNormalize(Vector3.TransformNormal(stageUp, target.StartWorld), stageUp);
                var cos = Math.Clamp(Vector3.Dot(up, normal), -1f, 1f);
                var axis = Vector3.Cross(up, normal);
                if (axis.LengthSquared() < 1e-10f && cos < 0f)
                {
                    axis = GizmoMath.PerpendicularBasis(up).U;
                }

                if (axis.LengthSquared() > 1e-10f)
                {
                    var degrees = MathF.Acos(cos) * 180f / MathF.PI;
                    trs = trs.RotatedAboutAxis(TransformTrs.WorldAxisToParent(target.ParentWorld, axis), degrees);
                }
            }

            // Rotation is about the pivot, so the world pivot is unchanged: move it onto the hit point (the primary
            // object's pivot lands on the surface; other selected objects keep their offsets from it).
            var offset = target.StartWorldPivot - primary.StartWorldPivot;
            target.Current = trs.TranslatedInWorld(target.ParentWorld, hit + offset - target.StartWorldPivot);
        }

        drag.CurrentPivot = hit;
        var parent = ScenePath.GetParent(hitPath);
        var surface = parent is null || parent == ScenePath.Root || ScenePath.GetParent(parent) == ScenePath.Root
            ? ScenePath.GetName(hitPath)
            : ScenePath.GetName(parent) + " › " + ScenePath.GetName(hitPath);
        drag.Readout = string.Format(CultureInfo.CurrentCulture, "{0}On {1}{2}", prefix, surface, align ? string.Empty : " (orientation kept)");
        return true;
    }

    private bool TryRaycast(Scene3DDocumentView view, Ray3D ray, PointD pixel, IReadOnlyList<string> excluded, out Vector3 hit, out Vector3 normal, out string hitPath)
    {
        hit = default;
        normal = Vector3.UnitY;
        hitPath = string.Empty;
        var snapshot = view.Snapshot;
        var best = float.PositiveInfinity;
        long budget = RaycastTriangleBudget;
        var exhausted = false;
        foreach (var mesh in snapshot.Meshes)
        {
            if (excluded.Any(e => ScenePath.IsDescendantOf(mesh.PrimPath, e, includeSelf: true)) || !snapshot.IsEffectivelyVisible(mesh.PrimPath))
            {
                continue;
            }

            var world = view.WorldOf(mesh.PrimPath);
            var instances = mesh.InstanceTransforms ?? [Matrix4x4.Identity];
            foreach (var instance in instances)
            {
                var m = instance * world;
                if (!RayBox(ray, mesh.Bounds.Transform(m), out var near) || near >= best)
                {
                    continue;
                }

                if (!Matrix4x4.Invert(m, out var inverse))
                {
                    continue;
                }

                budget -= mesh.TriangleCount;
                if (budget < 0)
                {
                    exhausted = true;
                    break;
                }

                var origin = Vector3.Transform(ray.Origin, inverse);
                var direction = Vector3.TransformNormal(ray.Direction, inverse);
                var positions = mesh.Positions;
                var indices = mesh.Indices;
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var a = positions[indices[i]];
                    var b = positions[indices[i + 1]];
                    var c = positions[indices[i + 2]];
                    if (!RayTriangle(origin, direction, a, b, c, out var t))
                    {
                        continue;
                    }

                    var worldHit = Vector3.Transform(origin + (direction * t), m);
                    var distance = Vector3.Dot(worldHit - ray.Origin, ray.Direction);
                    if (distance <= 0f || distance >= best)
                    {
                        continue;
                    }

                    best = distance;
                    hit = worldHit;
                    hitPath = mesh.PrimPath;
                    var n = Vector3.Cross(b - a, c - a);
                    var worldNormal = Matrix4x4.Invert(m, out var inv) ? Vector3.TransformNormal(n, Matrix4x4.Transpose(inv)) : n;
                    normal = SafeNormalize(worldNormal, Vector3.UnitY);
                    if (Vector3.Dot(normal, ray.Direction) > 0f)
                    {
                        normal = -normal;
                    }
                }
            }

            if (exhausted)
            {
                break;
            }
        }

        if (float.IsFinite(best))
        {
            return true;
        }

        if (exhausted)
        {
            // Too much geometry for the CPU ray cast: use the renderer's ID-buffer pick when it lands on another object.
            var scale = _viewport.CompositionScale;
            if (_viewport.Pick(new Windows.Foundation.Point(pixel.X / scale, pixel.Y / scale), PickMode.SubMesh) is { } pick
                && !excluded.Any(e => ScenePath.IsDescendantOf(pick.PrimPath, e, includeSelf: true)))
            {
                hit = pick.WorldPosition;
                normal = SafeNormalize(pick.WorldNormal, Vector3.UnitY);
                hitPath = pick.PrimPath;
                return true;
            }
        }

        return false;
    }

    private async Task PumpPreviewAsync(Drag drag)
    {
        if (drag.PreviewBusy)
        {
            drag.PreviewPending = true;
            return;
        }

        drag.PreviewBusy = true;
        try
        {
            do
            {
                drag.PreviewPending = false;
                foreach (var target in drag.Targets)
                {
                    var value = target.Current;
                    if (value == target.Previewed)
                    {
                        continue;
                    }

                    drag.Applied.Add(await drag.View.PreviewAsync(new SetTransformEdit(target.Path, target.Previewed, value, "Preview")).ConfigureAwait(true));
                    target.Previewed = value;
                }
            }
            while (drag.PreviewPending && !drag.Ended);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Previewing the gizmo drag failed.");
        }
        finally
        {
            drag.PreviewBusy = false;
        }
    }

    private async Task FinishAsync(Drag drag)
    {
        _viewport.ShowReadout(null, default);
        var view = drag.View;
        try
        {
            try
            {
                await drag.Ready.ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Preparing the gizmo drag failed.");
                _notice(ex is InvalidOperationException ? ex.Message : "The objects couldn’t be prepared for editing.");
                drag.Cancelled = true;
            }

            while (drag.PreviewBusy)
            {
                await Task.Delay(10).ConfigureAwait(true);
            }

            if (!drag.Cancelled)
            {
                Compute(drag);
            }

            var changed = !drag.Cancelled && (drag.Handle == GizmoHandleKind.Pivot
                ? Vector3.DistanceSquared(drag.CurrentPivot, drag.StartPivot) > 1e-14f
                : drag.Targets.Any(t => t.Current != t.Start));
            if (!changed)
            {
                await RestoreAsync(drag).ConfigureAwait(true);
                return;
            }

            if (drag.Handle == GizmoHandleKind.Pivot)
            {
                var target = drag.Targets[0];
                if (Matrix4x4.Invert(target.StartWorld, out var inverse))
                {
                    var local = Vector3.Transform(drag.CurrentPivot, inverse);
                    await view.ExecuteAsync([new SetPivotEdit(target.Path, target.Start, local)], "Adjust Pivot").ConfigureAwait(true);
                    view.RememberPivot(target.Path, local);
                }

                return;
            }

            var description = drag.Duplicate ? "Duplicate" : drag.Mode switch
            {
                _ when drag.SurfaceSnap => "Move to Surface",
                TransformGizmoMode.Rotate => "Rotate",
                TransformGizmoMode.Scale => "Scale",
                _ => "Move",
            };
            // The live preview edits sit on the session's LIFO edit list: revert them (newest first), then apply the whole
            // gesture (copies + transforms) as one command so a single undo restores the start state.
            await RestoreAsync(drag).ConfigureAwait(true);
            var edits = new List<Scene3DEdit>();
            foreach (var target in drag.Targets.Where(t => t.HasCopy))
            {
                edits.Add(new DuplicatePrimEdit(target.SourcePath, target.Path));
            }

            foreach (var target in drag.Targets.Where(t => t.Current != t.Start))
            {
                edits.Add(new SetTransformEdit(target.Path, target.Start, target.Current, description));
            }

            if (edits.Count > 0)
            {
                var command = await view.ExecuteAsync(edits, description).ConfigureAwait(true);
                if (drag.Duplicate)
                {
                    var copies = command.AppliedEdits?.OfType<DuplicatePrimEdit>().Select(e => e.NewPath).OfType<string>().ToArray() ?? [];
                    if (copies.Length > 0)
                    {
                        view.Select(copies);
                    }
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            _notice(ex.Message);
            await RestoreAsync(drag).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Committing the gizmo drag failed.");
            _notice("The change couldn’t be made: " + ex.Message);
            await RestoreAsync(drag).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_drag, drag))
            {
                _drag = null;
            }

            view.Invalidate();
        }
    }

    private async Task RestoreAsync(Drag drag)
    {
        for (var i = drag.Applied.Count - 1; i >= 0; i--)
        {
            try
            {
                await drag.View.RevertPreviewAsync(drag.Applied[i]).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Reverting a gizmo preview edit failed.");
            }
        }

        drag.Applied.Clear();
        foreach (var target in drag.Targets)
        {
            target.Previewed = target.Start;
        }
    }

    /// <summary>One object moved by a drag.</summary>
    private sealed class Target(string sourcePath, Matrix4x4 parentWorld, Matrix4x4 startWorld)
    {
        public string SourcePath { get; } = sourcePath;

        public string Path { get; set; } = sourcePath;

        public Matrix4x4 ParentWorld { get; } = parentWorld;

        public Matrix4x4 StartWorld { get; } = startWorld;

        public TransformTrs Start
        {
            get;
            set
            {
                field = value;
                Current = value;
                Previewed = value;
                StartWorldPivot = value.WorldPivot(ParentWorld);
            }
        }

        public Vector3 StartWorldPivot { get; private set; }

        public TransformTrs Current { get; set; }

        public TransformTrs Previewed { get; set; }

        public bool HasCopy { get; set; }
    }

    /// <summary>The state of one gizmo drag.</summary>
    private sealed class Drag(Scene3DDocumentView view, GizmoHandleKind handle, TransformGizmoMode mode, CameraState camera, SizeD viewport, PointD startPixel, Vector3 startPivot, Matrix4x4 orientation)
    {
        public Scene3DDocumentView View { get; } = view;

        public GizmoHandleKind Handle { get; } = handle;

        public TransformGizmoMode Mode { get; } = mode;

        public CameraState Camera { get; } = camera;

        public SizeD Viewport { get; } = viewport;

        public PointD StartPixel { get; } = startPixel;

        public Vector3 StartPivot { get; } = startPivot;

        public Matrix4x4 Orientation { get; } = orientation;

        public List<Target> Targets { get; } = [];

        public List<Scene3DEdit> Applied { get; } = [];

        public Task Ready { get; set; } = Task.CompletedTask;

        public bool Duplicate { get; init; }

        public bool SurfaceSnap { get; init; }

        public PointD CurrentPixel { get; set; }

        public VirtualKeyModifiers Modifiers { get; set; }

        public Vector3 CurrentPivot { get; set; } = startPivot;

        public float ScaleStartParameter { get; set; }

        public float TotalDegrees { get; set; }

        public string Readout { get; set; } = string.Empty;

        public bool PreviewBusy { get; set; }

        public bool PreviewPending { get; set; }

        public bool Ended { get; set; }

        public bool Cancelled { get; set; }
    }
}
