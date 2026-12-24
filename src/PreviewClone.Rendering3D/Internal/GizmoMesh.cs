using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>A gizmo overlay vertex (28 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GizmoVertex
{
    public Vector3 Position;
    public Vector4 Color;
}

/// <summary>
/// Builds the RGB + Gray transform gizmo triangles in world space with the same screen-constant geometry that
/// <see cref="GizmoMath.HitTest"/> uses (axis length, ring radii, centre square, scale cubes), so what is drawn is what is hit.
/// </summary>
internal static class GizmoMesh
{
    public static readonly Vector4 ColorX = new(0.86f, 0.13f, 0.15f, 1f);
    public static readonly Vector4 ColorY = new(0.25f, 0.70f, 0.18f, 1f);
    public static readonly Vector4 ColorZ = new(0.10f, 0.36f, 0.92f, 1f);
    public static readonly Vector4 ColorGray = new(0.55f, 0.55f, 0.55f, 0.9f);
    public static readonly Vector4 ColorHighlight = new(1.0f, 0.78f, 0.10f, 1f);
    public static readonly Vector4 ColorPivot = new(1.0f, 0.45f, 0.05f, 1f);
    private const float LineWidthPx = 3f;

    public static GizmoVertex[] Build(GizmoOverlay gizmo, CameraState camera, SizeD viewport)
    {
        var vertices = new List<GizmoVertex>(1024);
        var layout = gizmo.Layout ?? GizmoLayout.Default;
        var pivot = gizmo.Pivot;
        var px = GizmoMath.ScreenConstantScale(camera, pivot, viewport.Height, 1f);
        if (!(px > 0f) || !float.IsFinite(px))
        {
            return [];
        }

        var right = camera.Right;
        var up = camera.TrueUp;
        Vector3[] axes =
        [
            Normalize(new Vector3(gizmo.Orientation.M11, gizmo.Orientation.M12, gizmo.Orientation.M13), Vector3.UnitX),
            Normalize(new Vector3(gizmo.Orientation.M21, gizmo.Orientation.M22, gizmo.Orientation.M23), Vector3.UnitY),
            Normalize(new Vector3(gizmo.Orientation.M31, gizmo.Orientation.M32, gizmo.Orientation.M33), Vector3.UnitZ),
        ];
        Vector4[] colors = [ColorX, ColorY, ColorZ];

        switch (gizmo.Mode)
        {
            case TransformGizmoMode.Translate:
            case TransformGizmoMode.Scale:
                var length = layout.AxisLengthPx * px;
                for (var i = 0; i < 3; i++)
                {
                    if (!Visible(camera, viewport, pivot, axes[i] * length, layout.AxisLengthPx))
                    {
                        continue;
                    }

                    var handle = gizmo.Mode == TransformGizmoMode.Translate ? GizmoHandleKind.AxisX + i : GizmoHandleKind.ScaleX + i;
                    var color = Pick(gizmo, handle, colors[i]);
                    var end = pivot + (axes[i] * length);
                    if (gizmo.Mode == TransformGizmoMode.Translate)
                    {
                        Ribbon(vertices, camera, pivot + (axes[i] * length * 0.12f), pivot + (axes[i] * length * 0.8f), LineWidthPx * px, color);
                        Arrow(vertices, camera, pivot + (axes[i] * length * 0.8f), end, 7f * px, color);
                    }
                    else
                    {
                        Ribbon(vertices, camera, pivot + (axes[i] * length * 0.12f), end, LineWidthPx * px, color);
                        Square(vertices, end, right, up, layout.ScaleCubeHalfSizePx * px, color);
                    }
                }

                var center = gizmo.Mode == TransformGizmoMode.Translate ? GizmoHandleKind.ScreenPlane : GizmoHandleKind.ScaleUniform;
                var centerColor = Pick(gizmo, center, ColorGray);
                if (gizmo.Mode == TransformGizmoMode.Translate)
                {
                    Square(vertices, pivot, right, up, layout.CenterHalfSizePx * px, centerColor * 0.55f);
                    SquareOutline(vertices, pivot, right, up, layout.CenterHalfSizePx * px, 2f * px, centerColor);
                }
                else
                {
                    Disc(vertices, pivot, right, up, layout.CenterHalfSizePx * px, 24, centerColor);
                }

                break;
            case TransformGizmoMode.Rotate:
                var radius = layout.RingRadiusPx * px;
                for (var i = 0; i < 3; i++)
                {
                    var (u, v) = GizmoMath.PerpendicularBasis(axes[i]);
                    Ring(vertices, camera, pivot, u, v, radius, layout.RingSegments, LineWidthPx * px, Pick(gizmo, GizmoHandleKind.RingX + i, colors[i]));
                }

                Ring(vertices, camera, pivot, right, up, layout.ViewRingRadiusPx * px, layout.RingSegments, LineWidthPx * px, Pick(gizmo, GizmoHandleKind.ViewRing, ColorGray));
                break;
        }

        if (gizmo.ShowPivotHandle)
        {
            var color = Pick(gizmo, GizmoHandleKind.Pivot, ColorPivot);
            var s = 6f * px;
            Triangle(vertices, pivot + (up * s), pivot + (right * s), pivot - (up * s), color);
            Triangle(vertices, pivot - (up * s), pivot - (right * s), pivot + (up * s), color);
        }

        return [.. vertices];
    }

    private static Vector4 Pick(GizmoOverlay gizmo, GizmoHandleKind handle, Vector4 color)
        => gizmo.ActiveHandle == handle || gizmo.HoveredHandle == handle ? ColorHighlight : color;

    private static bool Visible(CameraState camera, SizeD viewport, Vector3 pivot, Vector3 offset, float axisPx)
    {
        if (!camera.TryProject(pivot, viewport, out var a, out _) || !camera.TryProject(pivot + offset, viewport, out var b, out _))
        {
            return false;
        }

        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy)) >= 0.15 * axisPx;
    }

    private static Vector3 Normalize(Vector3 v, Vector3 fallback)
    {
        var length = v.Length();
        return length > 1e-12f ? v / length : fallback;
    }

    private static void Triangle(List<GizmoVertex> list, Vector3 a, Vector3 b, Vector3 c, Vector4 color)
    {
        var premultiplied = new Vector4(color.X * color.W, color.Y * color.W, color.Z * color.W, color.W);
        list.Add(new GizmoVertex { Position = a, Color = premultiplied });
        list.Add(new GizmoVertex { Position = b, Color = premultiplied });
        list.Add(new GizmoVertex { Position = c, Color = premultiplied });
    }

    private static void Ribbon(List<GizmoVertex> list, CameraState camera, Vector3 a, Vector3 b, float width, Vector4 color)
    {
        var view = Vector3.Normalize(((a + b) * 0.5f) - camera.Position);
        var side = Vector3.Cross(b - a, view);
        var length = side.Length();
        side = length > 1e-12f ? side / length * (width * 0.5f) : camera.Right * (width * 0.5f);
        Triangle(list, a - side, a + side, b + side, color);
        Triangle(list, a - side, b + side, b - side, color);
    }

    private static void Arrow(List<GizmoVertex> list, CameraState camera, Vector3 baseCenter, Vector3 tip, float halfWidth, Vector4 color)
    {
        var view = Vector3.Normalize(baseCenter - camera.Position);
        var side = Vector3.Cross(tip - baseCenter, view);
        var length = side.Length();
        side = length > 1e-12f ? side / length * halfWidth : camera.Right * halfWidth;
        Triangle(list, baseCenter - side, baseCenter + side, tip, color);
    }

    private static void Square(List<GizmoVertex> list, Vector3 center, Vector3 right, Vector3 up, float half, Vector4 color)
    {
        var r = right * half;
        var u = up * half;
        Triangle(list, center - r - u, center + r - u, center + r + u, color);
        Triangle(list, center - r - u, center + r + u, center - r + u, color);
    }

    private static void SquareOutline(List<GizmoVertex> list, Vector3 center, Vector3 right, Vector3 up, float half, float width, Vector4 color)
    {
        var r = right * half;
        var u = up * half;
        var w = width * 0.5f;
        Strip(list, center - r - u, center + r - u, up * w, color);
        Strip(list, center - r + u, center + r + u, up * w, color);
        Strip(list, center - r - u, center - r + u, right * w, color);
        Strip(list, center + r - u, center + r + u, right * w, color);
    }

    private static void Strip(List<GizmoVertex> list, Vector3 a, Vector3 b, Vector3 side, Vector4 color)
    {
        Triangle(list, a - side, a + side, b + side, color);
        Triangle(list, a - side, b + side, b - side, color);
    }

    private static void Disc(List<GizmoVertex> list, Vector3 center, Vector3 right, Vector3 up, float radius, int segments, Vector4 color)
    {
        for (var s = 0; s < segments; s++)
        {
            var a0 = 2f * MathF.PI * s / segments;
            var a1 = 2f * MathF.PI * (s + 1) / segments;
            Triangle(list, center, center + (radius * ((MathF.Cos(a0) * right) + (MathF.Sin(a0) * up))), center + (radius * ((MathF.Cos(a1) * right) + (MathF.Sin(a1) * up))), color);
        }
    }

    private static void Ring(List<GizmoVertex> list, CameraState camera, Vector3 center, Vector3 u, Vector3 v, float radius, int segments, float width, Vector4 color)
    {
        segments = Math.Max(segments, 8);
        for (var s = 0; s < segments; s++)
        {
            var a0 = 2f * MathF.PI * s / segments;
            var a1 = 2f * MathF.PI * (s + 1) / segments;
            Ribbon(list, camera, center + (radius * ((MathF.Cos(a0) * u) + (MathF.Sin(a0) * v))), center + (radius * ((MathF.Cos(a1) * u) + (MathF.Sin(a1) * v))), width, color);
        }
    }
}
