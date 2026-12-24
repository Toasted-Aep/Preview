using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// Deterministic, inertia-free turntable navigation for the 3D viewport (M4-DESIGN §1, §6): orbit around the target about
/// the stage up axis with the pitch clamped short of the poles, pan in the screen plane, dolly toward the cursor, and frame
/// bounds (Zoom to Fit / Zoom to Selection). Clipping planes follow the framed scene bounds. A locked controller ignores
/// navigation.
/// </summary>
public sealed class OrbitCameraController
{
    /// <summary>The default orbit speed in radians per pixel.</summary>
    public const float DefaultOrbitRadiansPerPixel = 0.008f;

    /// <summary>The distance factor of one wheel notch (120 units): 0.85 = 15 % closer per notch.</summary>
    public const float DefaultWheelZoomFactor = 0.85f;

    /// <summary>The default margin applied by <see cref="FrameBounds"/> (1 = the bounding sphere touches the frame).</summary>
    public const float DefaultFrameMargin = 1.1f;

    /// <summary>The default vertical field of view of the free viewport camera: 40° (a 33 mm lens on a 24 mm-tall film back).</summary>
    public const float DefaultVerticalFovRadians = 40f * MathF.PI / 180f;

    private static readonly float s_maxPitch = 89f * MathF.PI / 180f;

    private CameraState _camera;
    private UpAxis _upAxis;
    private BoundingBox3D _sceneBounds = BoundingBox3D.Empty;

    /// <summary>Initializes a controller looking at the origin from the front.</summary>
    /// <param name="upAxis">The stage up axis.</param>
    public OrbitCameraController(UpAxis upAxis = UpAxis.Y)
    {
        _upAxis = upAxis;
        var up = WorldUp;
        var (_, back, _) = Basis(upAxis);
        _camera = new CameraState(back * 5f, Vector3.Zero, up, DefaultVerticalFovRadians, 0.05f, 500f);
    }

    /// <summary>Gets or sets the camera. Setting it does not change the locked state.</summary>
    public CameraState Camera
    {
        get => _camera;
        set => _camera = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets or sets the stage up axis; changing it re-levels the camera.</summary>
    public UpAxis UpAxis
    {
        get => _upAxis;
        set
        {
            if (_upAxis == value)
            {
                return;
            }

            _upAxis = value;
            var forward = _camera.Forward;
            var up = Vector3.Cross(forward, WorldUp).LengthSquared() < 1e-8f ? _camera.TrueUp : WorldUp;
            _camera = _camera.WithPose(_camera.Position, _camera.Target, up);
        }
    }

    /// <summary>Gets the world up vector of <see cref="UpAxis"/>.</summary>
    public Vector3 WorldUp => _upAxis == UpAxis.Z ? Vector3.UnitZ : Vector3.UnitY;

    /// <summary>Gets or sets a value indicating whether navigation is ignored (a locked camera).</summary>
    public bool IsLocked { get; set; }

    /// <summary>Gets or sets the orbit speed in radians per pixel.</summary>
    public float OrbitRadiansPerPixel { get; set; } = DefaultOrbitRadiansPerPixel;

    /// <summary>Gets the scene bounds the clipping planes follow (<see cref="BoundingBox3D.Empty"/> until set or framed).</summary>
    public BoundingBox3D SceneBounds => _sceneBounds;

    /// <summary>Sets the scene bounds used for clipping and updates the clipping planes.</summary>
    /// <param name="bounds">The world bounds of the scene.</param>
    public void SetSceneBounds(BoundingBox3D bounds)
    {
        _sceneBounds = bounds.IsFinite ? bounds : BoundingBox3D.Empty;
        _camera = UpdateClipping(_camera);
    }

    /// <summary>
    /// Orbits around the target: dragging right turns the scene to the right (yaw about the up axis), dragging down raises
    /// the eye (pitch, clamped to ±89°).
    /// </summary>
    /// <param name="deltaXPixels">The horizontal drag in pixels.</param>
    /// <param name="deltaYPixels">The vertical drag in pixels (down positive).</param>
    /// <returns><see langword="false"/> when locked.</returns>
    public bool Orbit(double deltaXPixels, double deltaYPixels)
    {
        if (IsLocked)
        {
            return false;
        }

        var (a, b, u) = Basis(_upAxis);
        var offset = _camera.Position - _camera.Target;
        var radius = offset.Length();
        var dir = offset / radius;
        var pitch = MathF.Asin(Math.Clamp(Vector3.Dot(dir, u), -1f, 1f));
        var yaw = MathF.Atan2(Vector3.Dot(dir, a), Vector3.Dot(dir, b));
        yaw -= (float)deltaXPixels * OrbitRadiansPerPixel;
        pitch = Math.Clamp(pitch + ((float)deltaYPixels * OrbitRadiansPerPixel), -s_maxPitch, s_maxPitch);
        var newOffset = radius * ((MathF.Cos(pitch) * MathF.Sin(yaw) * a) + (MathF.Cos(pitch) * MathF.Cos(yaw) * b) + (MathF.Sin(pitch) * u));
        _camera = UpdateClipping(_camera.WithPose(_camera.Target + newOffset, _camera.Target, u));
        return true;
    }

    /// <summary>Pans in the screen plane so the point under the cursor at the target depth follows the cursor.</summary>
    /// <param name="deltaXPixels">The horizontal drag in pixels.</param>
    /// <param name="deltaYPixels">The vertical drag in pixels (down positive).</param>
    /// <param name="viewportHeightPixels">The viewport height in pixels.</param>
    /// <returns><see langword="false"/> when locked.</returns>
    public bool Pan(double deltaXPixels, double deltaYPixels, double viewportHeightPixels)
    {
        if (IsLocked)
        {
            return false;
        }

        var unitsPerPixel = _camera.WorldUnitsPerPixel(_camera.Distance, viewportHeightPixels);
        var delta = ((-(float)deltaXPixels * _camera.Right) + ((float)deltaYPixels * _camera.TrueUp)) * unitsPerPixel;
        _camera = UpdateClipping(_camera.WithPose(_camera.Position + delta, _camera.Target + delta, _camera.Up));
        return true;
    }

    /// <summary>
    /// Dollies toward (factor &lt; 1) or away from (factor &gt; 1) the point under the cursor on the focus plane (the plane
    /// through the target facing the camera); that point stays under the cursor. The distance never drops below a tiny
    /// fraction of the scene size.
    /// </summary>
    /// <param name="distanceFactor">The factor applied to the eye-to-target distance (positive).</param>
    /// <param name="cursorPixels">The cursor position.</param>
    /// <param name="viewportPixels">The viewport size.</param>
    /// <returns><see langword="false"/> when locked.</returns>
    public bool Zoom(double distanceFactor, PointD cursorPixels, SizeD viewportPixels)
    {
        if (!(distanceFactor > 0) || !double.IsFinite(distanceFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(distanceFactor), distanceFactor, "The zoom factor must be positive.");
        }

        if (IsLocked)
        {
            return false;
        }

        var camera = _camera;
        var distance = camera.Distance;
        var minDistance = MinimumDistance();
        var k = (float)distanceFactor;
        if (distance * k < minDistance)
        {
            k = Math.Min(1f, minDistance / distance);
        }

        var ray = camera.GetRay(cursorPixels, viewportPixels);
        var forward = camera.Forward;
        var t = Vector3.Dot(camera.Target - camera.Position, forward) / Vector3.Dot(ray.Direction, forward);
        var anchor = ray.PointAt(t);
        var position = anchor + ((camera.Position - anchor) * k);
        var target = anchor + ((camera.Target - anchor) * k);
        _camera = UpdateClipping(camera.WithPose(position, target, camera.Up));
        return true;
    }

    /// <summary>Zooms by mouse-wheel notches (positive = toward the cursor), <see cref="DefaultWheelZoomFactor"/> per notch.</summary>
    /// <param name="wheelDelta">The wheel delta (120 per notch).</param>
    /// <param name="cursorPixels">The cursor position.</param>
    /// <param name="viewportPixels">The viewport size.</param>
    /// <returns><see langword="false"/> when locked.</returns>
    public bool ZoomByWheel(double wheelDelta, PointD cursorPixels, SizeD viewportPixels)
        => Zoom(Math.Pow(DefaultWheelZoomFactor, wheelDelta / 120.0), cursorPixels, viewportPixels);

    /// <summary>
    /// Frames bounds (Zoom to Fit / Zoom to Selection): keeps the view direction, aims at the centre and backs off until the
    /// bounding sphere fits the narrower field of view.
    /// </summary>
    /// <param name="bounds">The world bounds to frame.</param>
    /// <param name="aspect">The viewport aspect ratio (width / height).</param>
    /// <param name="margin">The margin factor (≥ 1).</param>
    /// <returns><see langword="false"/> when locked or the bounds are empty.</returns>
    public bool FrameBounds(BoundingBox3D bounds, double aspect, double margin = DefaultFrameMargin)
    {
        if (!(aspect > 0) || !double.IsFinite(aspect))
        {
            throw new ArgumentOutOfRangeException(nameof(aspect));
        }

        if (IsLocked || !bounds.IsFinite)
        {
            return false;
        }

        if (_sceneBounds.IsEmpty)
        {
            _sceneBounds = bounds;
        }

        var radius = Math.Max(bounds.Radius, 1e-4f * Math.Max(1f, bounds.Center.Length()));
        var halfFov = Math.Min(_camera.VerticalFovRadians, _camera.HorizontalFovRadians((float)aspect)) * 0.5f;
        var distance = radius / MathF.Sin(halfFov) * (float)Math.Max(1.0, margin);
        var forward = _camera.Forward;
        var up = Vector3.Cross(forward, WorldUp).LengthSquared() < 1e-8f ? _camera.TrueUp : WorldUp;
        var center = bounds.Center;
        _camera = UpdateClipping(_camera.WithPose(center - (forward * distance), center, up));
        return true;
    }

    /// <summary>Looks through a scene camera (its pose, field of view and clipping range).</summary>
    /// <param name="camera">The camera prim.</param>
    /// <param name="cameraToWorld">Its world matrix.</param>
    public void LookThrough(SceneCamera camera, Matrix4x4 cameraToWorld)
    {
        _camera = CameraState.FromSceneCamera(camera, cameraToWorld);
    }

    private float MinimumDistance()
        => _sceneBounds.IsFinite ? Math.Max(_sceneBounds.Radius * 1e-4f, 1e-6f) : 1e-4f;

    private CameraState UpdateClipping(CameraState camera)
    {
        float near;
        float far;
        if (_sceneBounds.IsFinite)
        {
            var radius = Math.Max(_sceneBounds.Radius, 1e-4f);
            var d = Vector3.Distance(camera.Position, _sceneBounds.Center);
            far = Math.Max((d + radius) * 1.5f, camera.Distance * 2f);
            near = Math.Max((d - radius) * 0.5f, far * 1e-5f);
        }
        else
        {
            far = camera.Distance * 1000f;
            near = camera.Distance * 0.001f;
        }

        return camera.WithClipping(near, Math.Max(far, near * 2f));
    }

    /// <summary>Returns (azimuth reference A, front direction B, up U) with <c>A × U = B</c>.</summary>
    private static (Vector3 A, Vector3 B, Vector3 U) Basis(UpAxis upAxis)
        => upAxis == UpAxis.Z ? (Vector3.UnitX, -Vector3.UnitY, Vector3.UnitZ) : (Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY);
}
