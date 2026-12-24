using System.Numerics;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// A perspective viewing camera in stage space: eye, look-at target, up hint, vertical field of view and clipping range.
/// View matrices are right-handed look-at matrices; projections are reverse-Z (<see cref="ReverseZProjection"/>). Screen
/// coordinates are pixels with a top-left origin and y down.
/// </summary>
public sealed record CameraState
{
    /// <summary>The distance used for the target of a scene camera without a focus distance.</summary>
    public const float DefaultTargetDistance = 10f;

    /// <summary>Initializes and validates a camera.</summary>
    /// <param name="position">The eye position.</param>
    /// <param name="target">The look-at target (must differ from the position).</param>
    /// <param name="up">The up hint (must not be parallel to the view direction).</param>
    /// <param name="verticalFovRadians">The vertical field of view in (0, π).</param>
    /// <param name="near">The near distance (positive).</param>
    /// <param name="far">The far distance (greater than near; +∞ allowed).</param>
    /// <exception cref="ArgumentException">A parameter is out of range.</exception>
    public CameraState(Vector3 position, Vector3 target, Vector3 up, float verticalFovRadians, float near, float far)
    {
        if (!IsFinite(position) || !IsFinite(target) || !IsFinite(up))
        {
            throw new ArgumentException("Camera vectors must be finite.", nameof(position));
        }

        var forward = target - position;
        if (forward.LengthSquared() < 1e-20f)
        {
            throw new ArgumentException("The target must differ from the position.", nameof(target));
        }

        if (up.LengthSquared() < 1e-20f || Vector3.Cross(Vector3.Normalize(forward), Vector3.Normalize(up)).LengthSquared() < 1e-12f)
        {
            throw new ArgumentException("The up vector must not be zero or parallel to the view direction.", nameof(up));
        }

        if (!(verticalFovRadians > 0f && verticalFovRadians < MathF.PI))
        {
            throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), verticalFovRadians, "The field of view must lie in (0, π).");
        }

        if (!(near > 0f) || !float.IsFinite(near) || !(far > near))
        {
            throw new ArgumentOutOfRangeException(nameof(near), "Clipping requires 0 < near < far.");
        }

        Position = position;
        Target = target;
        Up = up;
        VerticalFovRadians = verticalFovRadians;
        Near = near;
        Far = far;
    }

    /// <summary>Gets the eye position.</summary>
    public Vector3 Position { get; }

    /// <summary>Gets the look-at target (orbit centre).</summary>
    public Vector3 Target { get; }

    /// <summary>Gets the up hint.</summary>
    public Vector3 Up { get; }

    /// <summary>Gets the vertical field of view in radians.</summary>
    public float VerticalFovRadians { get; }

    /// <summary>Gets the near distance.</summary>
    public float Near { get; }

    /// <summary>Gets the far distance.</summary>
    public float Far { get; }

    /// <summary>Gets the unit view direction.</summary>
    public Vector3 Forward => Vector3.Normalize(Target - Position);

    /// <summary>Gets the unit right vector (<c>Forward × Up</c>).</summary>
    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Forward, Up));

    /// <summary>Gets the unit up vector orthogonal to <see cref="Forward"/>.</summary>
    public Vector3 TrueUp => Vector3.Cross(Right, Forward);

    /// <summary>Gets the eye-to-target distance.</summary>
    public float Distance => Vector3.Distance(Position, Target);

    /// <summary>Returns a copy with new clipping distances.</summary>
    /// <param name="near">The near distance.</param>
    /// <param name="far">The far distance.</param>
    /// <returns>The camera.</returns>
    public CameraState WithClipping(float near, float far) => new(Position, Target, Up, VerticalFovRadians, near, far);

    /// <summary>Returns a copy with a new eye, target and up vector.</summary>
    /// <param name="position">The eye position.</param>
    /// <param name="target">The target.</param>
    /// <param name="up">The up hint.</param>
    /// <returns>The camera.</returns>
    public CameraState WithPose(Vector3 position, Vector3 target, Vector3 up) => new(position, target, up, VerticalFovRadians, Near, Far);

    /// <summary>Returns the horizontal field of view for an aspect ratio.</summary>
    /// <param name="aspect">Width / height.</param>
    /// <returns>The horizontal field of view in radians.</returns>
    public float HorizontalFovRadians(float aspect) => 2f * MathF.Atan(MathF.Tan(VerticalFovRadians * 0.5f) * aspect);

    /// <summary>Returns the right-handed view (world-to-camera) matrix.</summary>
    /// <returns>The view matrix.</returns>
    public Matrix4x4 GetViewMatrix() => Matrix4x4.CreateLookAt(Position, Target, TrueUp);

    /// <summary>Returns the camera-to-world matrix (the inverse of <see cref="GetViewMatrix"/>; −Z looks forward, +Y is up).</summary>
    /// <returns>The camera-to-world matrix.</returns>
    public Matrix4x4 GetCameraToWorld()
    {
        var r = Right;
        var u = TrueUp;
        var back = -Forward;
        return new Matrix4x4(
            r.X, r.Y, r.Z, 0f,
            u.X, u.Y, u.Z, 0f,
            back.X, back.Y, back.Z, 0f,
            Position.X, Position.Y, Position.Z, 1f);
    }

    /// <summary>Returns the reverse-Z projection matrix for an aspect ratio.</summary>
    /// <param name="aspect">Width / height.</param>
    /// <returns>The projection.</returns>
    public Matrix4x4 GetProjectionMatrix(float aspect) => ReverseZProjection.Perspective(VerticalFovRadians, aspect, Near, Far);

    /// <summary>Returns the size of one screen pixel in stage units at a view depth.</summary>
    /// <param name="depth">The distance along <see cref="Forward"/>.</param>
    /// <param name="viewportHeightPixels">The viewport height in pixels.</param>
    /// <returns>Stage units per pixel.</returns>
    public float WorldUnitsPerPixel(float depth, double viewportHeightPixels)
        => (float)(2.0 * depth * Math.Tan(VerticalFovRadians * 0.5) / Math.Max(1.0, viewportHeightPixels));

    /// <summary>Returns the ray from the eye through a screen pixel.</summary>
    /// <param name="pixel">The pixel (top-left origin, y down).</param>
    /// <param name="viewportPixels">The viewport size in pixels.</param>
    /// <returns>The ray (unit direction).</returns>
    public Ray3D GetRay(PointD pixel, SizeD viewportPixels)
    {
        var (ndcX, ndcY) = ToNdc(pixel, viewportPixels);
        var tanY = MathF.Tan(VerticalFovRadians * 0.5f);
        var aspect = (float)(viewportPixels.Width / viewportPixels.Height);
        var direction = Forward + (Right * (ndcX * tanY * aspect)) + (TrueUp * (ndcY * tanY));
        return new Ray3D(Position, Vector3.Normalize(direction));
    }

    /// <summary>Projects a world point to screen pixels.</summary>
    /// <param name="world">The point.</param>
    /// <param name="viewportPixels">The viewport size in pixels.</param>
    /// <param name="screen">The pixel position (top-left origin, y down).</param>
    /// <param name="depth">The distance along <see cref="Forward"/>.</param>
    /// <returns><see langword="false"/> when the point is not in front of the eye.</returns>
    public bool TryProject(Vector3 world, SizeD viewportPixels, out PointD screen, out float depth)
    {
        var v = world - Position;
        depth = Vector3.Dot(v, Forward);
        if (!(depth > 1e-12f))
        {
            screen = new PointD(double.NaN, double.NaN);
            return false;
        }

        var tanY = Math.Tan(VerticalFovRadians * 0.5);
        var aspect = viewportPixels.Width / viewportPixels.Height;
        var ndcX = Vector3.Dot(v, Right) / depth / (tanY * aspect);
        var ndcY = Vector3.Dot(v, TrueUp) / depth / tanY;
        screen = new PointD((ndcX + 1.0) * 0.5 * viewportPixels.Width, (1.0 - ndcY) * 0.5 * viewportPixels.Height);
        return true;
    }

    /// <summary>
    /// Creates the viewing camera of a scene camera prim: eye at the camera's world origin looking down its −Z axis with its
    /// +Y up, the vertical field of view from the film back and the prim's clipping range.
    /// </summary>
    /// <param name="camera">The camera prim.</param>
    /// <param name="cameraToWorld">The prim's world matrix (row-vector convention).</param>
    /// <param name="targetDistance">The orbit target distance, or <see langword="null"/> to use the focus distance (or <see cref="DefaultTargetDistance"/>).</param>
    /// <returns>The camera state.</returns>
    /// <exception cref="ArgumentException">The matrix is degenerate.</exception>
    public static CameraState FromSceneCamera(SceneCamera camera, Matrix4x4 cameraToWorld, float? targetDistance = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var position = cameraToWorld.Translation;
        var back = Vector3.TransformNormal(Vector3.UnitZ, cameraToWorld);
        var up = Vector3.TransformNormal(Vector3.UnitY, cameraToWorld);
        if (back.LengthSquared() < 1e-20f || up.LengthSquared() < 1e-20f)
        {
            throw new ArgumentException("The camera matrix is degenerate.", nameof(cameraToWorld));
        }

        var distance = targetDistance ?? (camera.FocusDistance > 0 ? (float)camera.FocusDistance : DefaultTargetDistance);
        if (!(distance > 0f) || !float.IsFinite(distance))
        {
            throw new ArgumentOutOfRangeException(nameof(targetDistance));
        }

        var near = (float)camera.ClippingNear;
        var far = double.IsPositiveInfinity(camera.ClippingFar) ? float.PositiveInfinity : (float)Math.Max(camera.ClippingFar, camera.ClippingNear * 1.0001);
        return new CameraState(position, position - (Vector3.Normalize(back) * distance), Vector3.Normalize(up), (float)camera.VerticalFovRadians, near, far);
    }

    private static (float X, float Y) ToNdc(PointD pixel, SizeD viewportPixels)
    {
        if (viewportPixels.IsEmpty)
        {
            throw new ArgumentException("The viewport must have a positive size.", nameof(viewportPixels));
        }

        return ((float)((pixel.X / viewportPixels.Width * 2.0) - 1.0), (float)(1.0 - (pixel.Y / viewportPixels.Height * 2.0)));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
