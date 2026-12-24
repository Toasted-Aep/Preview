using System.Numerics;
using PreviewClone.Core.Scene3D;
using static PreviewClone.Core.Tests.M4.CameraTests;
using static PreviewClone.Core.Tests.M4.SceneModelTests;

namespace PreviewClone.Core.Tests.M4;

public sealed class TransformTrsTests
{
    private static readonly TransformTrs Sample = new(new Vector3(1, 2, 3), new Vector3(10, -20, 30), new Vector3(2, 1, 0.5f), new Vector3(0.5f, 0, -1));

    [Fact]
    public void ToMatrix_FollowsTheUsdCommonOpOrder()
    {
        var p = new Vector3(0.3f, -1.2f, 2f);
        var expected = p - Sample.Pivot;
        expected *= Sample.Scale;
        expected = Vector3.Transform(expected, Matrix4x4.CreateRotationX(10f * MathF.PI / 180f));
        expected = Vector3.Transform(expected, Matrix4x4.CreateRotationY(-20f * MathF.PI / 180f));
        expected = Vector3.Transform(expected, Matrix4x4.CreateRotationZ(30f * MathF.PI / 180f));
        expected += Sample.Pivot + Sample.Translate;

        AssertNear(expected, Vector3.Transform(p, Sample.ToMatrix()));
    }

    [Fact]
    public void RotateXyz_RotatesAboutXFirst()
    {
        var m = new TransformTrs(Vector3.Zero, new Vector3(90, 90, 0), Vector3.One, Vector3.Zero).ToMatrix();

        AssertNear(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, m));
    }

    [Fact]
    public void FromMatrix_RoundTripsWithThePivot()
    {
        var back = TransformTrs.FromMatrix(Sample.ToMatrix(), Sample.Pivot);

        AssertNear(Sample.Translate, back.Translate);
        AssertNear(Sample.RotateXyzDegrees, back.RotateXyzDegrees, 1e-3f);
        AssertNear(Sample.Scale, back.Scale);
        Assert.Equal(Sample.Pivot, back.Pivot);
    }

    [Fact]
    public void Euler_GimbalLockAndNegativeScaleStillRecompose()
    {
        var gimbal = TransformTrs.RotationMatrix(new Vector3(30, 90, 0));
        Assert.True(IsNear(gimbal, TransformTrs.RotationMatrix(TransformTrs.EulerXyzFromRotation(gimbal))));
        var locked = TransformTrs.RotationMatrix(new Vector3(20, -90, 70));
        AssertNear(new Vector3(20, -90, 70), TransformTrs.EulerXyzFromRotation(locked, new Vector3(0, -90, 70)), 1e-2f);

        var mirrored = new TransformTrs(new Vector3(1, 0, 0), new Vector3(0, 45, 0), new Vector3(-1, 2, 1), Vector3.Zero).ToMatrix();
        Assert.True(IsNear(mirrored, TransformTrs.FromMatrix(mirrored).ToMatrix()));
    }

    [Fact]
    public void Euler_ReferenceKeepsAnglesContinuous()
    {
        var r = TransformTrs.RotationMatrix(new Vector3(190, 0, 0));

        Assert.Equal(-170f, TransformTrs.EulerXyzFromRotation(r).X, 2);
        Assert.Equal(190f, TransformTrs.EulerXyzFromRotation(r, new Vector3(185, 0, 0)).X, 2);
        AssertNear(new Vector3(10, 20, 30), TransformTrs.EulerXyzFromRotation(TransformTrs.RotationMatrix(new Vector3(190, 160, 210)), new Vector3(0, 0, 0)), 1e-3f);
    }

    [Fact]
    public void PivotChanges_PreservePlacement()
    {
        var moved = Sample.WithPivotPreservingPlacement(new Vector3(3, -2, 1));

        Assert.True(IsNear(Sample.ToMatrix(), moved.ToMatrix()));
        Assert.Equal(new Vector3(3, -2, 1), moved.Pivot);
        Assert.Equal(Vector3.Zero, Sample.WithPivotPreservingPlacement(Vector3.Zero).Pivot);
    }

    [Fact]
    public void TranslatedInWorld_MovesThePivotByTheWorldDeltaUnderAParent()
    {
        var parent = Matrix4x4.CreateScale(2) * Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(5, 0, 0);
        var delta = new Vector3(0, 2, 1);

        var moved = Sample.TranslatedInWorld(parent, delta);

        AssertNear(Sample.WorldPivot(parent) + delta, moved.WorldPivot(parent));
    }

    [Fact]
    public void RotatedAboutAxis_ParentAndLocalAxesCompose()
    {
        var rz = TransformTrs.Identity.RotatedAboutAxis(Vector3.UnitZ, 90);
        Assert.True(IsNear(Matrix4x4.CreateRotationZ(MathF.PI / 2), rz.ToMatrix()));

        var parentX = rz.RotatedAboutAxis(Vector3.UnitX, 90);
        AssertNear(Vector3.UnitZ, Vector3.Transform(Vector3.UnitX, parentX.ToMatrix()));

        var localX = rz.RotatedAboutAxis(Vector3.UnitX, 90, axisIsLocal: true);
        Assert.True(IsNear(Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateRotationY(MathF.PI / 2), localX.ToMatrix()));
        AssertNear(Vector3.UnitY, TransformTrs.WorldAxisToParent(Matrix4x4.CreateRotationZ(-MathF.PI / 2), Vector3.UnitX));
    }
}

public sealed class AnimationClockTests
{
    [Fact]
    public void Playback_LoopsByDefault()
    {
        var clock = new AnimationClock(0, 48, 24);

        Assert.True(clock.Play());
        Assert.True(clock.Advance(TimeSpan.FromSeconds(2.5)));

        Assert.Equal(12, clock.CurrentTimeCode, 9);
        Assert.True(clock.IsPlaying);
        Assert.False(clock.PlayOnce);
    }

    [Fact]
    public void PlayOnce_StopsAtTheEndAndRestartsFromTheStart()
    {
        var clock = new AnimationClock(0, 48, 24);
        clock.Play(once: true);

        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(48, clock.CurrentTimeCode);
        Assert.False(clock.IsPlaying);
        Assert.False(clock.Advance(TimeSpan.FromSeconds(1)));
        clock.Play(once: true);
        Assert.Equal(0, clock.CurrentTimeCode);
    }

    [Fact]
    public void SpaceTogglesAndStaticRangesNeverPlay()
    {
        var clock = new AnimationClock(0, 10, 24);
        Assert.True(clock.TogglePlayPause());
        Assert.False(clock.TogglePlayPause());
        Assert.False(clock.IsPlaying);

        var still = new AnimationClock(5, 5, 24);
        Assert.False(still.HasAnimation);
        Assert.False(still.Play());
        Assert.False(still.Advance(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ScrubStepAndConversions()
    {
        var clock = AnimationClock.FromStage(SceneModelTests.Stage(10, 58) with { TimeCodesPerSecond = 24 });
        clock.Play();

        Assert.Equal(34, clock.SecondsToTimeCode(1), 9);
        Assert.Equal(0.5, clock.TimeCodeToSeconds(22), 9);
        Assert.True(clock.Scrub(100));
        Assert.Equal(58, clock.CurrentTimeCode);
        Assert.True(clock.IsPlaying);
        Assert.True(clock.Step(-1));
        Assert.Equal(57, clock.CurrentTimeCode);
        Assert.False(clock.IsPlaying);
        Assert.Equal(new PreviewClone.Core.Documents.AnimationPlayback(57, 10, 58, false, false), clock.ToPlayback());
        Assert.Equal(2.0, clock.DurationSeconds, 9);
    }
}

public sealed class StereoCameraRigTests
{
    private static readonly CameraState Center = new(new Vector3(0, 1, 10), new Vector3(0, 1, 0), Vector3.UnitY, MathF.PI / 3, 0.1f, 1000f);

    [Fact]
    public void Eyes_AreSeparatedByTheIpdAndLookInParallel()
    {
        var (left, right) = StereoCameraRig.Compute(Center, 1.5f, 0.064f, 5f);

        AssertNear(new Vector3(-0.032f, 1, 10), left.Position);
        AssertNear(new Vector3(0.032f, 1, 10), right.Position);
        AssertNear(Vector3.TransformNormal(-Vector3.UnitZ, Inverse(left.View)), Vector3.TransformNormal(-Vector3.UnitZ, Inverse(right.View)));
        Assert.Equal(6.3f, StereoCameraRig.MillimetresToStageUnits(63, 0.01), 5);
    }

    [Fact]
    public void Frusta_ConvergeAtTheConvergencePlane()
    {
        var (left, right) = StereoCameraRig.Compute(Center, 1.5f, 0.064f, 5f);

        Assert.Equal(NdcX(left, new Vector3(0, 1, 5)), NdcX(right, new Vector3(0, 1, 5)), 5);
        Assert.True(NdcX(left, new Vector3(0, 1, 8)) > NdcX(right, new Vector3(0, 1, 8)), "Near points must cross (negative parallax).");
        Assert.True(NdcX(left, new Vector3(0, 1, -20)) < NdcX(right, new Vector3(0, 1, -20)), "Far points must diverge (positive parallax).");
    }

    private static float NdcX(StereoEyeView eye, Vector3 world)
    {
        var clip = Vector4.Transform(new Vector4(world, 1), eye.View * eye.Projection);
        return clip.X / clip.W;
    }

    private static Matrix4x4 Inverse(Matrix4x4 m) => Matrix4x4.Invert(m, out var inverse) ? inverse : throw new InvalidOperationException();
}
