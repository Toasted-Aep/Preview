using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D;

/// <summary>
/// What an external renderer (the OpenUSD Storm backend of the Scene3D layer) is asked to draw for one viewport frame.
/// </summary>
/// <param name="Width">The frame width in pixels.</param>
/// <param name="Height">The frame height in pixels.</param>
/// <param name="Camera">The viewing camera (eye, target, up, vertical field of view, clipping range).</param>
/// <param name="View">The right-handed view matrix (System.Numerics row-vector convention).</param>
/// <param name="Projection">
/// The reverse-Z Direct3D projection used by the 3D renderer (an off-axis one for stereo eyes); OpenGL engines usually
/// rebuild their own projection from <paramref name="Camera"/> or convert this one.
/// </param>
/// <param name="TimeCode">The time code.</param>
/// <param name="Settings">The viewport settings (exposure and gamma are applied by the 3D renderer, not the external one).</param>
/// <param name="Environment">The lighting environment preset.</param>
public sealed record ExternalFrameRequest(
    int Width,
    int Height,
    CameraState Camera,
    Matrix4x4 View,
    Matrix4x4 Projection,
    double TimeCode,
    Viewport3DSettings Settings,
    EnvironmentPreset Environment);

/// <summary>
/// One frame produced by an external renderer: premultiplied linear RGBA16F pixels (rows top-down, tightly packed,
/// 8 bytes per pixel) or an NT handle to a shared Direct3D 12 <c>R16G16B16A16_FLOAT</c> texture whose rendering is complete.
/// </summary>
public sealed class ExternalFrame
{
    /// <summary>Creates a frame from CPU pixels.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="rgba16F">The pixels: <c>width · height · 8</c> bytes, premultiplied linear RGBA half floats.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive or the buffer length does not match.</exception>
    public ExternalFrame(int width, int height, ReadOnlyMemory<byte> rgba16F)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba16F.Length != (long)width * height * 8)
        {
            throw new ArgumentOutOfRangeException(nameof(rgba16F), rgba16F.Length, $"Expected {(long)width * height * 8} bytes of RGBA16F pixels.");
        }

        Width = width;
        Height = height;
        Pixels = rgba16F;
    }

    /// <summary>Creates a frame from a shared texture.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="sharedTextureHandle">The NT handle of the shared texture (owned by the caller).</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive or the handle is 0.</exception>
    public ExternalFrame(int width, int height, nint sharedTextureHandle)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfZero(sharedTextureHandle);
        Width = width;
        Height = height;
        SharedTextureHandle = sharedTextureHandle;
    }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the CPU pixels, or <see langword="null"/> for a shared texture.</summary>
    public ReadOnlyMemory<byte>? Pixels { get; }

    /// <summary>Gets the shared texture handle, or 0 for CPU pixels.</summary>
    public nint SharedTextureHandle { get; }
}

/// <summary>
/// Supplies external frames (the Scene3D layer adapts <c>pv3d_storm_render</c> to it). Called off the UI thread; return
/// <see langword="null"/> when no frame can be produced.
/// </summary>
/// <param name="request">The frame to render.</param>
/// <param name="cancellationToken">Cancelled when the frame is no longer needed.</param>
/// <returns>The frame, or <see langword="null"/>.</returns>
public delegate Task<ExternalFrame?> ExternalFrameProvider(ExternalFrameRequest request, CancellationToken cancellationToken);
