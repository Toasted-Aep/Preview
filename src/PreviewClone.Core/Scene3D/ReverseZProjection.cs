using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// Right-handed reverse-Z projection matrices in the <see cref="System.Numerics"/> row-vector convention: the near plane maps
/// to NDC depth 1 and the far plane to 0 (an infinite far plane maps to 0 at infinity). Use a <c>GREATER</c> depth test and
/// clear depth to 0.
/// </summary>
public static class ReverseZProjection
{
    /// <summary>Creates a symmetric perspective projection.</summary>
    /// <param name="verticalFovRadians">The vertical field of view in (0, π).</param>
    /// <param name="aspect">The width / height aspect ratio.</param>
    /// <param name="near">The near distance (positive).</param>
    /// <param name="far">The far distance (greater than near, or +∞).</param>
    /// <returns>The projection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is out of range.</exception>
    public static Matrix4x4 Perspective(float verticalFovRadians, float aspect, float near, float far)
    {
        if (!(verticalFovRadians > 0f && verticalFovRadians < MathF.PI))
        {
            throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), verticalFovRadians, "The field of view must lie in (0, π).");
        }

        if (!(aspect > 0f) || !float.IsFinite(aspect))
        {
            throw new ArgumentOutOfRangeException(nameof(aspect), aspect, "The aspect ratio must be positive.");
        }

        var top = near * MathF.Tan(verticalFovRadians * 0.5f);
        var right = top * aspect;
        return PerspectiveOffCenter(-right, right, -top, top, near, far);
    }

    /// <summary>Creates an asymmetric (off-axis) perspective projection; the window is given at the near plane.</summary>
    /// <param name="left">The left edge at the near plane.</param>
    /// <param name="right">The right edge at the near plane.</param>
    /// <param name="bottom">The bottom edge at the near plane.</param>
    /// <param name="top">The top edge at the near plane.</param>
    /// <param name="near">The near distance (positive).</param>
    /// <param name="far">The far distance (greater than near, or +∞).</param>
    /// <returns>The projection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is out of range.</exception>
    public static Matrix4x4 PerspectiveOffCenter(float left, float right, float bottom, float top, float near, float far)
    {
        if (!(near > 0f) || !float.IsFinite(near))
        {
            throw new ArgumentOutOfRangeException(nameof(near), near, "The near distance must be positive and finite.");
        }

        if (!(far > near))
        {
            throw new ArgumentOutOfRangeException(nameof(far), far, "The far distance must exceed the near distance.");
        }

        if (!(right > left) || !(top > bottom))
        {
            throw new ArgumentOutOfRangeException(nameof(right), "The window must have a positive size.");
        }

        var m = default(Matrix4x4);
        m.M11 = 2f * near / (right - left);
        m.M22 = 2f * near / (top - bottom);
        m.M31 = (left + right) / (right - left);
        m.M32 = (top + bottom) / (top - bottom);
        m.M34 = -1f;
        if (float.IsPositiveInfinity(far))
        {
            m.M33 = 0f;
            m.M43 = near;
        }
        else
        {
            m.M33 = near / (far - near);
            m.M43 = near * far / (far - near);
        }

        return m;
    }
}
