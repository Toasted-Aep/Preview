using System.Numerics;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// Projects right-handed 3D stage space (metres) through a camera to screen pixels and back (used by Milestone 4;
/// pure math). Matrices follow <see cref="System.Numerics"/> conventions (row vectors:
/// <c>clip = world · View · Projection</c>), e.g. <see cref="Matrix4x4.CreateLookAt(Vector3, Vector3, Vector3)"/> and
/// <see cref="Matrix4x4.CreatePerspectiveFieldOfView(float, float, float, float)"/>, whose NDC depth runs from 0 (near
/// plane) to 1 (far plane).
/// </summary>
public sealed class SceneCoordinateMapper
{
    /// <summary>Initializes a new mapper.</summary>
    /// <param name="view">The world-to-camera matrix.</param>
    /// <param name="projection">The camera-to-clip matrix.</param>
    /// <param name="viewportPixels">The viewport size in screen pixels.</param>
    /// <exception cref="ArgumentException">The viewport is empty or the combined matrix is singular.</exception>
    public SceneCoordinateMapper(Matrix4x4 view, Matrix4x4 projection, SizeD viewportPixels)
    {
        if (viewportPixels.IsEmpty)
        {
            throw new ArgumentException("The viewport must have a positive size.", nameof(viewportPixels));
        }

        View = view;
        Projection = projection;
        ViewportPixels = viewportPixels;
        ViewProjection = view * projection;
        if (!Matrix4x4.Invert(ViewProjection, out var inverse))
        {
            throw new ArgumentException("The view-projection matrix is singular.", nameof(projection));
        }

        InverseViewProjection = inverse;
    }

    /// <summary>Gets the coordinate space (always <see cref="CoordinateSpaceKind.SceneWorldMeters"/>).</summary>
    public CoordinateSpaceKind Space => CoordinateSpaceKind.SceneWorldMeters;

    /// <summary>Gets the view matrix.</summary>
    public Matrix4x4 View { get; }

    /// <summary>Gets the projection matrix.</summary>
    public Matrix4x4 Projection { get; }

    /// <summary>Gets the viewport size in pixels.</summary>
    public SizeD ViewportPixels { get; }

    /// <summary>Gets <c>View · Projection</c>.</summary>
    public Matrix4x4 ViewProjection { get; }

    /// <summary>Gets the inverse of <see cref="ViewProjection"/>.</summary>
    public Matrix4x4 InverseViewProjection { get; }

    /// <summary>Projects a world point to screen pixels (top-left origin, y-down).</summary>
    /// <param name="world">The world-space point.</param>
    /// <returns>The screen point; meaningless when the point is behind the camera (see <see cref="TryProject"/>).</returns>
    public PointD Project(Vector3 world)
    {
        TryProject(world, out var screen, out _);
        return screen;
    }

    /// <summary>Projects a world point and reports its normalized device depth.</summary>
    /// <param name="world">The world-space point.</param>
    /// <param name="screen">The screen point in pixels.</param>
    /// <param name="depth">The NDC depth (0 = near plane, 1 = far plane for standard projections).</param>
    /// <returns><see langword="false"/> when the point is on or behind the camera plane (clip w ≤ 0).</returns>
    public bool TryProject(Vector3 world, out PointD screen, out double depth)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), ViewProjection);
        if (clip.W == 0)
        {
            screen = new PointD(double.NaN, double.NaN);
            depth = double.NaN;
            return false;
        }

        var ndcX = (double)clip.X / clip.W;
        var ndcY = (double)clip.Y / clip.W;
        depth = (double)clip.Z / clip.W;
        screen = new PointD((ndcX + 1.0) * 0.5 * ViewportPixels.Width, (1.0 - ndcY) * 0.5 * ViewportPixels.Height);
        return clip.W > 0;
    }

    /// <summary>Returns the world-space point under a screen pixel at normalized device depth <paramref name="depth"/>.</summary>
    /// <param name="screen">The screen point in pixels.</param>
    /// <param name="depth">The NDC depth (0 = near plane, 1 = far plane).</param>
    /// <returns>The world-space point.</returns>
    public Vector3 UnprojectPoint(PointD screen, double depth)
    {
        var ndcX = (screen.X / ViewportPixels.Width * 2.0) - 1.0;
        var ndcY = 1.0 - (screen.Y / ViewportPixels.Height * 2.0);
        var world = Vector4.Transform(new Vector4((float)ndcX, (float)ndcY, (float)depth, 1f), InverseViewProjection);
        return new Vector3(world.X, world.Y, world.Z) / world.W;
    }

    /// <summary>
    /// Returns the world ray through a screen pixel: it starts at the point at NDC <paramref name="depth"/>
    /// (0 = near plane) and points away from the camera (towards the far plane).
    /// </summary>
    /// <param name="screen">The screen point in pixels.</param>
    /// <param name="depth">The NDC depth of the ray origin.</param>
    /// <returns>The pick ray.</returns>
    public Ray3D Unproject(PointD screen, double depth = 0)
    {
        var near = UnprojectPoint(screen, 0);
        var far = UnprojectPoint(screen, 1);
        var direction = Vector3.Normalize(far - near);
        var origin = depth == 0 ? near : UnprojectPoint(screen, depth);
        return new Ray3D(origin, direction);
    }
}
