using System.Numerics;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Scene3D;

/// <summary>The handles of the Move / Rotate / Scale gizmos (RGB axes plus the gray screen-space handles).</summary>
public enum GizmoHandleKind
{
    /// <summary>No handle.</summary>
    None,

    /// <summary>Move along X (red arrow).</summary>
    AxisX,

    /// <summary>Move along Y (green arrow).</summary>
    AxisY,

    /// <summary>Move along Z (blue arrow).</summary>
    AxisZ,

    /// <summary>Move in the screen plane (gray square at the centre).</summary>
    ScreenPlane,

    /// <summary>Rotate about X (red ring).</summary>
    RingX,

    /// <summary>Rotate about Y (green ring).</summary>
    RingY,

    /// <summary>Rotate about Z (blue ring).</summary>
    RingZ,

    /// <summary>Rotate about the view direction (gray outer ring).</summary>
    ViewRing,

    /// <summary>Scale along X (red cube).</summary>
    ScaleX,

    /// <summary>Scale along Y (green cube).</summary>
    ScaleY,

    /// <summary>Scale along Z (blue cube).</summary>
    ScaleZ,

    /// <summary>Uniform scale (gray centre).</summary>
    ScaleUniform,

    /// <summary>The pivot handle shown while adjusting the pivot.</summary>
    Pivot,
}

/// <summary>Screen-space sizes of the gizmo, in pixels (constant on screen whatever the distance).</summary>
/// <param name="AxisLengthPx">The length of the axis handles.</param>
/// <param name="HitRadiusPx">The pick tolerance around axis capsules and rings.</param>
/// <param name="RingRadiusPx">The radius of the X/Y/Z rotation rings.</param>
/// <param name="ViewRingRadiusPx">The radius of the gray view ring.</param>
/// <param name="CenterHalfSizePx">The half size of the gray centre square (move) and centre disc (scale).</param>
/// <param name="ScaleCubeHalfSizePx">The half size of the scale cubes at the axis ends.</param>
/// <param name="RingSegments">The number of segments used to hit-test rings.</param>
public sealed record GizmoLayout(
    float AxisLengthPx = 96f,
    float HitRadiusPx = 7f,
    float RingRadiusPx = 80f,
    float ViewRingRadiusPx = 96f,
    float CenterHalfSizePx = 10f,
    float ScaleCubeHalfSizePx = 7f,
    int RingSegments = 72)
{
    /// <summary>Gets the default layout.</summary>
    public static GizmoLayout Default { get; } = new();
}

/// <summary>Snapping increments applied while Ctrl is held during a gizmo drag.</summary>
/// <param name="TranslateIncrement">The move increment in stage units.</param>
/// <param name="RotateDegrees">The rotation increment in degrees.</param>
/// <param name="ScaleIncrement">The scale-factor increment.</param>
public sealed record GizmoSnapSettings(float TranslateIncrement = 0.1f, float RotateDegrees = 15f, float ScaleIncrement = 0.1f)
{
    /// <summary>Gets the default increments (0.1 units, 15°, 0.1).</summary>
    public static GizmoSnapSettings Default { get; } = new();
}

/// <summary>
/// Pure maths of the transform gizmos (M4-DESIGN §1, §7): axis, screen-plane, ring and scale drags; constant screen size;
/// handle hit-testing; Ctrl snapping. Rays come from <see cref="CameraState.GetRay"/>; all positions are world space.
/// </summary>
public static class GizmoMath
{
    /// <summary>Below this |sin| between the view direction and an axis, the axis faces the view and cannot be dragged.</summary>
    public const float FacingAxisSine = 0.05f;

    /// <summary>Below this |cos| between the view direction and a ring axis, the ring is edge-on and drags use its screen tangent.</summary>
    public const float EdgeOnRingCosine = 0.1f;

    /// <summary>Returns the world size that appears <paramref name="pixels"/> tall at the pivot (constant screen-size handles).</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="pivot">The gizmo pivot.</param>
    /// <param name="viewportHeightPixels">The viewport height in pixels.</param>
    /// <param name="pixels">The desired on-screen size.</param>
    /// <returns>The world size.</returns>
    public static float ScreenConstantScale(CameraState camera, Vector3 pivot, double viewportHeightPixels, float pixels)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var depth = Math.Max(Vector3.Dot(pivot - camera.Position, camera.Forward), camera.Near);
        return pixels * camera.WorldUnitsPerPixel(depth, viewportHeightPixels);
    }

    /// <summary>Intersects a ray with a plane (hits behind the origin are rejected).</summary>
    /// <param name="ray">The ray.</param>
    /// <param name="planePoint">A point on the plane.</param>
    /// <param name="planeNormal">The plane normal (any length).</param>
    /// <param name="hit">The hit point.</param>
    /// <returns>Whether the ray hits the plane in front of its origin.</returns>
    public static bool TryIntersectPlane(Ray3D ray, Vector3 planePoint, Vector3 planeNormal, out Vector3 hit)
    {
        var n = Vector3.Normalize(planeNormal);
        var denominator = Vector3.Dot(n, ray.Direction);
        if (MathF.Abs(denominator) < 1e-6f)
        {
            hit = default;
            return false;
        }

        var t = Vector3.Dot(planePoint - ray.Origin, n) / denominator;
        if (!(t >= 0f) || !float.IsFinite(t))
        {
            hit = default;
            return false;
        }

        hit = ray.PointAt(t);
        return true;
    }

    /// <summary>
    /// Returns the parameter along an axis line of the point closest to the ray: the ray is intersected with the plane that
    /// contains the axis and faces the camera most, then projected onto the axis. Fails (robustly) when the axis faces the
    /// view, where a closest-point solution degenerates.
    /// </summary>
    /// <param name="ray">The mouse ray.</param>
    /// <param name="origin">A point on the axis (the pivot).</param>
    /// <param name="axis">The axis direction.</param>
    /// <param name="parameter">The signed distance from <paramref name="origin"/> along the unit axis.</param>
    /// <returns>Whether the parameter is defined.</returns>
    public static bool TryAxisParameter(Ray3D ray, Vector3 origin, Vector3 axis, out float parameter)
    {
        parameter = 0f;
        var a = Vector3.Normalize(axis);
        var view = ray.Direction;
        var normal = view - (a * Vector3.Dot(view, a));
        if (normal.Length() < FacingAxisSine)
        {
            return false;
        }

        if (!TryIntersectPlane(ray, origin, normal, out var hit))
        {
            return false;
        }

        parameter = Vector3.Dot(hit - origin, a);
        return float.IsFinite(parameter);
    }

    /// <summary>Returns the move along an axis between two mouse rays (axis drag).</summary>
    /// <param name="startRay">The ray at drag start.</param>
    /// <param name="currentRay">The current ray.</param>
    /// <param name="origin">The pivot at drag start.</param>
    /// <param name="axis">The axis direction.</param>
    /// <param name="delta">The signed distance moved along the unit axis.</param>
    /// <returns><see langword="false"/> when the axis faces the view (no movement).</returns>
    public static bool TryAxisDrag(Ray3D startRay, Ray3D currentRay, Vector3 origin, Vector3 axis, out float delta)
    {
        delta = 0f;
        if (!TryAxisParameter(startRay, origin, axis, out var start) || !TryAxisParameter(currentRay, origin, axis, out var current))
        {
            return false;
        }

        delta = current - start;
        return true;
    }

    /// <summary>Returns the world move of a screen-plane (gray) drag: both rays meet the plane through the pivot facing the camera.</summary>
    /// <param name="startRay">The ray at drag start.</param>
    /// <param name="currentRay">The current ray.</param>
    /// <param name="pivot">The pivot at drag start.</param>
    /// <param name="viewDirection">The camera's forward direction.</param>
    /// <param name="delta">The world move.</param>
    /// <returns>Whether both rays hit the plane.</returns>
    public static bool TryScreenPlaneDrag(Ray3D startRay, Ray3D currentRay, Vector3 pivot, Vector3 viewDirection, out Vector3 delta)
    {
        delta = Vector3.Zero;
        if (!TryIntersectPlane(startRay, pivot, viewDirection, out var a) || !TryIntersectPlane(currentRay, pivot, viewDirection, out var b))
        {
            return false;
        }

        delta = b - a;
        return true;
    }

    /// <summary>
    /// Returns the signed rotation in degrees, in (−180, 180], of a ring drag about <paramref name="axis"/> through
    /// <paramref name="center"/> (right-handed: counter-clockwise when the axis points at the viewer). When the ring is edge-on
    /// the drag along its screen tangent is converted to an angle at the ring's screen radius instead.
    /// </summary>
    /// <param name="camera">The camera.</param>
    /// <param name="viewportPixels">The viewport size.</param>
    /// <param name="center">The ring centre (pivot).</param>
    /// <param name="axis">The rotation axis.</param>
    /// <param name="startPixel">The cursor at drag start.</param>
    /// <param name="currentPixel">The current cursor.</param>
    /// <param name="ringRadiusPixels">The ring's on-screen radius (used for edge-on rings).</param>
    /// <returns>The rotation in degrees.</returns>
    public static float RingDragDegrees(CameraState camera, SizeD viewportPixels, Vector3 center, Vector3 axis, PointD startPixel, PointD currentPixel, float ringRadiusPixels)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var a = Vector3.Normalize(axis);
        var startRay = camera.GetRay(startPixel, viewportPixels);
        var currentRay = camera.GetRay(currentPixel, viewportPixels);
        if (MathF.Abs(Vector3.Dot(camera.Forward, a)) >= EdgeOnRingCosine
            && TryRingAngle(startRay, center, a, out var start)
            && TryRingAngle(currentRay, center, a, out var current))
        {
            return WrapDegrees((current - start) * 180f / MathF.PI);
        }

        // Edge-on: the ring is a line on screen; a drag across the projected axis direction rolls the ring.
        if (!camera.TryProject(center, viewportPixels, out var c, out _) || !camera.TryProject(center + (a * camera.WorldUnitsPerPixel(Math.Max(Vector3.Dot(center - camera.Position, camera.Forward), camera.Near), viewportPixels.Height) * 50f), viewportPixels, out var e, out _))
        {
            return 0f;
        }

        var sx = e.X - c.X;
        var sy = e.Y - c.Y;
        var length = Math.Sqrt((sx * sx) + (sy * sy));
        if (length < 1e-6)
        {
            return 0f;
        }

        var tx = -sy / length;
        var ty = sx / length;
        var along = ((currentPixel.X - startPixel.X) * tx) + ((currentPixel.Y - startPixel.Y) * ty);
        return WrapDegrees((float)(along / Math.Max(1.0, ringRadiusPixels) * 180.0 / Math.PI));
    }

    /// <summary>Returns the angle in radians of the ray's hit on the ring plane, measured about the axis.</summary>
    /// <param name="ray">The ray.</param>
    /// <param name="center">The ring centre.</param>
    /// <param name="axis">The unit axis.</param>
    /// <param name="radians">The angle in (−π, π].</param>
    /// <returns>Whether the ray hits the ring plane.</returns>
    public static bool TryRingAngle(Ray3D ray, Vector3 center, Vector3 axis, out float radians)
    {
        radians = 0f;
        if (!TryIntersectPlane(ray, center, axis, out var hit))
        {
            return false;
        }

        var (u, v) = PerpendicularBasis(Vector3.Normalize(axis));
        var h = hit - center;
        if (h.LengthSquared() < 1e-20f)
        {
            return false;
        }

        radians = MathF.Atan2(Vector3.Dot(h, v), Vector3.Dot(h, u));
        return true;
    }

    /// <summary>Wraps an angle in degrees to (−180, 180].</summary>
    /// <param name="degrees">The angle.</param>
    /// <returns>The wrapped angle.</returns>
    public static float WrapDegrees(float degrees)
    {
        var wrapped = degrees % 360f;
        if (wrapped > 180f)
        {
            wrapped -= 360f;
        }
        else if (wrapped <= -180f)
        {
            wrapped += 360f;
        }

        return wrapped;
    }

    /// <summary>
    /// Accumulates a wrapped drag angle into a continuous total, so dragging around a ring more than half a turn keeps
    /// counting (the newest wrapped value is taken as the nearest equivalent of the previous total).
    /// </summary>
    /// <param name="previousTotalDegrees">The previous continuous total.</param>
    /// <param name="wrappedDegrees">The new wrapped angle since drag start.</param>
    /// <returns>The new continuous total.</returns>
    public static float UnwrapDegrees(float previousTotalDegrees, float wrappedDegrees)
        => previousTotalDegrees + WrapDegrees(wrappedDegrees - previousTotalDegrees);

    /// <summary>Returns the scale factor of an axis drag: the ratio of the current to the start axis parameter (at least 0.001).</summary>
    /// <param name="startParameter">The axis parameter at drag start (<see cref="TryAxisParameter"/>).</param>
    /// <param name="currentParameter">The current axis parameter.</param>
    /// <returns>The factor.</returns>
    public static float AxisScaleFactor(float startParameter, float currentParameter)
        => MathF.Abs(startParameter) < 1e-9f ? 1f : Math.Max(currentParameter / startParameter, 1e-3f);

    /// <summary>Returns the factor of a uniform (gray centre) scale drag: doubling per <paramref name="pixelsPerDoubling"/> right/up.</summary>
    /// <param name="startPixel">The cursor at drag start.</param>
    /// <param name="currentPixel">The current cursor.</param>
    /// <param name="pixelsPerDoubling">The drag distance that doubles the scale.</param>
    /// <returns>The factor (always positive).</returns>
    public static float UniformScaleFactor(PointD startPixel, PointD currentPixel, float pixelsPerDoubling = 100f)
    {
        var amount = (currentPixel.X - startPixel.X) - (currentPixel.Y - startPixel.Y);
        return (float)Math.Pow(2.0, amount / Math.Max(1f, pixelsPerDoubling));
    }

    /// <summary>
    /// Applies a scale factor: to one axis, or to all axes for a uniform drag or when Constrain Proportions is on.
    /// </summary>
    /// <param name="startScale">The scale at drag start.</param>
    /// <param name="axisIndex">0, 1 or 2 for an axis handle; <see langword="null"/> for the uniform handle.</param>
    /// <param name="factor">The factor.</param>
    /// <param name="constrainProportions">Whether every axis follows an axis drag.</param>
    /// <returns>The new scale.</returns>
    public static Vector3 ApplyScale(Vector3 startScale, int? axisIndex, float factor, bool constrainProportions)
    {
        if (axisIndex is null || constrainProportions)
        {
            return startScale * factor;
        }

        return axisIndex.Value switch
        {
            0 => startScale with { X = startScale.X * factor },
            1 => startScale with { Y = startScale.Y * factor },
            2 => startScale with { Z = startScale.Z * factor },
            _ => throw new ArgumentOutOfRangeException(nameof(axisIndex)),
        };
    }

    /// <summary>Rounds a value to the nearest multiple of an increment (Ctrl snapping; a non-positive increment disables it).</summary>
    /// <param name="value">The value.</param>
    /// <param name="increment">The increment.</param>
    /// <returns>The snapped value.</returns>
    public static float Snap(float value, float increment)
        => increment > 0f && float.IsFinite(increment) ? MathF.Round(value / increment, MidpointRounding.AwayFromZero) * increment : value;

    /// <summary>Snaps each component of a vector.</summary>
    /// <param name="value">The vector.</param>
    /// <param name="increment">The increment.</param>
    /// <returns>The snapped vector.</returns>
    public static Vector3 Snap(Vector3 value, float increment) => new(Snap(value.X, increment), Snap(value.Y, increment), Snap(value.Z, increment));

    /// <summary>Returns a "nice" move increment (1, 2 or 5 × 10ⁿ) close to a tenth of the gizmo's world size.</summary>
    /// <param name="gizmoWorldSize">The gizmo axis length in stage units.</param>
    /// <returns>The increment.</returns>
    public static float SuggestTranslateIncrement(float gizmoWorldSize)
    {
        if (!(gizmoWorldSize > 0f) || !float.IsFinite(gizmoWorldSize))
        {
            return GizmoSnapSettings.Default.TranslateIncrement;
        }

        var raw = gizmoWorldSize / 10.0;
        var exponent = Math.Floor(Math.Log10(raw));
        var magnitude = Math.Pow(10, exponent);
        var mantissa = raw / magnitude;
        var nice = mantissa < 1.5 ? 1 : mantissa < 3.5 ? 2 : mantissa < 7.5 ? 5 : 10;
        return (float)(nice * magnitude);
    }

    /// <summary>Returns the axis index (0–2) of an axis, ring or scale handle, or <see langword="null"/> for gray handles.</summary>
    /// <param name="handle">The handle.</param>
    /// <returns>The axis index.</returns>
    public static int? AxisIndex(GizmoHandleKind handle) => handle switch
    {
        GizmoHandleKind.AxisX or GizmoHandleKind.RingX or GizmoHandleKind.ScaleX => 0,
        GizmoHandleKind.AxisY or GizmoHandleKind.RingY or GizmoHandleKind.ScaleY => 1,
        GizmoHandleKind.AxisZ or GizmoHandleKind.RingZ or GizmoHandleKind.ScaleZ => 2,
        _ => null,
    };

    /// <summary>
    /// Hit-tests the gizmo of a mode at a cursor position in screen space: gray centre handles first (square for Move, disc
    /// for Scale), then the nearest axis capsule, scale cube or ring within <see cref="GizmoLayout.HitRadiusPx"/>, then the
    /// gray view ring. Axes that face the view (projected shorter than 15 % of their length) are not pickable.
    /// </summary>
    /// <param name="mode">The gizmo mode.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="viewportPixels">The viewport size.</param>
    /// <param name="pivot">The gizmo pivot (world).</param>
    /// <param name="orientation">The gizmo axes: rows 1–3 are the X, Y and Z directions (world or local orientation).</param>
    /// <param name="cursor">The cursor.</param>
    /// <param name="layout">The layout, or <see langword="null"/> for <see cref="GizmoLayout.Default"/>.</param>
    /// <returns>The handle under the cursor, or <see cref="GizmoHandleKind.None"/>.</returns>
    public static GizmoHandleKind HitTest(TransformGizmoMode mode, CameraState camera, SizeD viewportPixels, Vector3 pivot, Matrix4x4 orientation, PointD cursor, GizmoLayout? layout = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        layout ??= GizmoLayout.Default;
        if (mode == TransformGizmoMode.None || !camera.TryProject(pivot, viewportPixels, out var c, out _))
        {
            return GizmoHandleKind.None;
        }

        var dx = cursor.X - c.X;
        var dy = cursor.Y - c.Y;
        var centerDistance = Math.Sqrt((dx * dx) + (dy * dy));
        if (mode == TransformGizmoMode.Translate && Math.Abs(dx) <= layout.CenterHalfSizePx && Math.Abs(dy) <= layout.CenterHalfSizePx)
        {
            return GizmoHandleKind.ScreenPlane;
        }

        if (mode == TransformGizmoMode.Scale && centerDistance <= layout.CenterHalfSizePx)
        {
            return GizmoHandleKind.ScaleUniform;
        }

        var best = GizmoHandleKind.None;
        var bestDistance = double.MaxValue;
        var axes = AxesOf(orientation);
        if (mode is TransformGizmoMode.Translate or TransformGizmoMode.Scale)
        {
            var length = ScreenConstantScale(camera, pivot, viewportPixels.Height, layout.AxisLengthPx);
            for (var i = 0; i < 3; i++)
            {
                if (!camera.TryProject(pivot + (axes[i] * length), viewportPixels, out var e, out _))
                {
                    continue;
                }

                var projected = Distance(c, e);
                if (projected < 0.15 * layout.AxisLengthPx)
                {
                    continue;
                }

                var distance = DistanceToSegment(cursor, c, e);
                var tolerance = layout.HitRadiusPx;
                if (mode == TransformGizmoMode.Scale)
                {
                    var cube = Math.Max(Math.Abs(cursor.X - e.X), Math.Abs(cursor.Y - e.Y));
                    distance = Math.Min(distance, Math.Max(0, cube - layout.ScaleCubeHalfSizePx));
                }

                if (distance <= tolerance && distance < bestDistance)
                {
                    bestDistance = distance;
                    best = mode == TransformGizmoMode.Translate ? GizmoHandleKind.AxisX + i : GizmoHandleKind.ScaleX + i;
                }
            }

            return best;
        }

        // Rotate: three rings in world space, then the gray view ring in screen space.
        var radius = ScreenConstantScale(camera, pivot, viewportPixels.Height, layout.RingRadiusPx);
        for (var i = 0; i < 3; i++)
        {
            var (u, v) = PerpendicularBasis(axes[i]);
            PointD? previous = null;
            for (var s = 0; s <= layout.RingSegments; s++)
            {
                var angle = 2f * MathF.PI * s / layout.RingSegments;
                var point = pivot + (radius * ((MathF.Cos(angle) * u) + (MathF.Sin(angle) * v)));
                if (!camera.TryProject(point, viewportPixels, out var p, out _))
                {
                    previous = null;
                    continue;
                }

                if (previous is { } q)
                {
                    var distance = DistanceToSegment(cursor, q, p);
                    if (distance <= layout.HitRadiusPx && distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = GizmoHandleKind.RingX + i;
                    }
                }

                previous = p;
            }
        }

        if (best != GizmoHandleKind.None)
        {
            return best;
        }

        return Math.Abs(centerDistance - layout.ViewRingRadiusPx) <= layout.HitRadiusPx ? GizmoHandleKind.ViewRing : GizmoHandleKind.None;
    }

    /// <summary>Returns two unit vectors perpendicular to a unit axis and to each other, with <c>u × v = axis</c>.</summary>
    /// <param name="axis">The unit axis.</param>
    /// <returns>The basis.</returns>
    public static (Vector3 U, Vector3 V) PerpendicularBasis(Vector3 axis)
    {
        var helper = MathF.Abs(axis.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var u = Vector3.Normalize(Vector3.Cross(helper, axis));
        u = Vector3.Normalize(u - (axis * Vector3.Dot(u, axis)));
        var v = Vector3.Cross(axis, u);
        return (u, v);
    }

    private static Vector3[] AxesOf(Matrix4x4 orientation)
    {
        static Vector3 Unit(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-20f ? Vector3.Normalize(v) : fallback;
        return
        [
            Unit(new Vector3(orientation.M11, orientation.M12, orientation.M13), Vector3.UnitX),
            Unit(new Vector3(orientation.M21, orientation.M22, orientation.M23), Vector3.UnitY),
            Unit(new Vector3(orientation.M31, orientation.M32, orientation.M33), Vector3.UnitZ),
        ];
    }

    private static double Distance(PointD a, PointD b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private static double DistanceToSegment(PointD p, PointD a, PointD b)
    {
        var abx = b.X - a.X;
        var aby = b.Y - a.Y;
        var lengthSquared = (abx * abx) + (aby * aby);
        var t = lengthSquared < 1e-12 ? 0 : Math.Clamp((((p.X - a.X) * abx) + ((p.Y - a.Y) * aby)) / lengthSquared, 0, 1);
        return Distance(p, new PointD(a.X + (t * abx), a.Y + (t * aby)));
    }
}
