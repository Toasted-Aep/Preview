using System.Numerics;
using PreviewClone.Core.Scene3D;
using static PreviewClone.Core.Tests.M4.SceneModelTests;

namespace PreviewClone.Core.Tests.M4;

public sealed class SplatMathTests
{
    [Fact]
    public void Covariance3D_IsDiagonalScaleSquaredWithoutRotation()
    {
        var c = SplatMath.Covariance3D(new Vector3(2, 3, 0.5f), Quaternion.Identity);

        Assert.Equal(new SymmetricMatrix3(4, 0, 0, 9, 0, 0.25f), c);
    }

    [Fact]
    public void Covariance3D_MatchesRotatedScaleProduct()
    {
        var q = Quaternion.Normalize(new Quaternion(0.2f, -0.4f, 0.1f, 0.9f));
        var scale = new Vector3(2, 1, 0.5f);
        var m = Matrix4x4.CreateFromQuaternion(q);
        var s2 = Matrix4x4.CreateScale(scale * scale);
        var expected = Matrix4x4.Transpose(m) * s2 * m;

        var c = SplatMath.Covariance3D(scale, q);

        Assert.Equal(expected.M11, c.XX, 4);
        Assert.Equal(expected.M12, c.XY, 4);
        Assert.Equal(expected.M13, c.XZ, 4);
        Assert.Equal(expected.M22, c.YY, 4);
        Assert.Equal(expected.M23, c.YZ, 4);
        Assert.Equal(expected.M33, c.ZZ, 4);
        var swapped = SplatMath.Covariance3D(new Vector3(2, 1, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2));
        Assert.Equal(1f, swapped.XX, 5);
        Assert.Equal(4f, swapped.YY, 5);
    }

    [Fact]
    public void ProjectCovariance_IsotropicSplatOnAxisProjectsToFocalScaledCircle()
    {
        const float focal = 500f;
        const float sigma = 0.1f;
        var cov = SplatMath.Covariance3D(new Vector3(sigma), Quaternion.Identity);

        var projected = SplatMath.ProjectCovariance(cov, Matrix4x4.Identity, new Vector3(0, 0, -4), focal, focal, 1f, 1f);

        var expected = (focal * sigma / 4f) * (focal * sigma / 4f);
        Assert.Equal(expected + SplatMath.DefaultLowPassPixels2, projected.A, 3);
        Assert.Equal(expected + SplatMath.DefaultLowPassPixels2, projected.C, 3);
        Assert.Equal(0f, projected.B, 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => SplatMath.ProjectCovariance(cov, Matrix4x4.Identity, new Vector3(0, 0, 1), focal, focal, 1f, 1f));
    }

    [Fact]
    public void ProjectCovariance_UsesTheViewRotation()
    {
        var cov = SplatMath.Covariance3D(new Vector3(0.3f, 0.1f, 0.1f), Quaternion.Identity);
        var view = Matrix4x4.CreateRotationZ(MathF.PI / 2);

        var projected = SplatMath.ProjectCovariance(cov, view, new Vector3(0, 0, -2), 100, 100, 1, 1, lowPassPixels2: 0);

        Assert.True(projected.C > projected.A * 8, $"A long X splat seen through a 90° view roll must be tall: {projected}.");
    }

    [Fact]
    public void Jacobian_HasYDownAndPerspectiveTerms()
    {
        var j = SplatMath.Jacobian(new Vector3(1, 2, -4), 100, 200);

        Assert.Equal(new[] { 25f, 0f, 6.25f, 0f, -50f, -25f }, j);
    }

    [Fact]
    public void Covariance2D_ConicRadiusAndGaussianAlpha()
    {
        var cov = new Covariance2D(4, 0, 9);

        Assert.Equal(0.25f, cov.Conic.A, 6);
        Assert.Equal(0f, cov.Conic.B, 6);
        Assert.Equal(1f / 9f, cov.Conic.C, 6);
        Assert.Equal(9, cov.Radius3Sigma);
        Assert.Equal(0.8f, SplatMath.GaussianAlpha(0.8f, cov.Conic, 0, 0), 6);
        Assert.Equal(SplatMath.MaxAlpha, SplatMath.GaussianAlpha(1f, cov.Conic, 0, 0), 6);
        Assert.Equal(0.8f * MathF.Exp(-0.5f), SplatMath.GaussianAlpha(0.8f, cov.Conic, 2, 0), 5);
        Assert.Equal(0f, SplatMath.GaussianAlpha(0.8f, cov.Conic, 20, 0));
    }

    [Fact]
    public void EvaluateSh_DegreeZeroAndOneFollowTheReferenceConvention()
    {
        Assert.Equal(new Vector3(0.5f + SplatMath.ShC0), SplatMath.EvaluateSh(0, [1, 1, 1], Vector3.UnitX));
        Assert.Equal(Vector3.Zero, SplatMath.EvaluateSh(0, [-5, -5, -5], Vector3.UnitX));
        float[] degree1 = [0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0, 0];
        Assert.Equal(new Vector3(0.5f - SplatMath.ShC1), SplatMath.EvaluateSh(1, degree1, Vector3.UnitY));
        Assert.Equal(new Vector3(0.5f + SplatMath.ShC1), SplatMath.EvaluateSh(1, degree1, -Vector3.UnitY));
        Assert.Equal(SplatMath.DcToColor(Vector3.One), new Vector3(0.5f + SplatMath.ShC0));
    }

    [Fact]
    public void EvaluateSh_DegreeThreeUsesTheReferenceConstantsAndNormalisesTheDirection()
    {
        var coefficients = new float[16 * 3];
        coefficients[15 * 3] = -1f;
        coefficients[(15 * 3) + 1] = -1f;
        coefficients[(15 * 3) + 2] = -1f;

        var color = SplatMath.EvaluateSh(3, coefficients, new Vector3(2, 0, 0));

        Assert.Equal(0.5f - SplatMath.ShC3[6], color.X, 6);
        Assert.Equal(-0.5900435899266435f, SplatMath.ShC3[6]);
        Assert.Equal(1.0925484305920792f, SplatMath.ShC2[0]);
        Assert.Throws<ArgumentException>(() => SplatMath.EvaluateSh(3, new float[12], Vector3.UnitX));
    }

    [Fact]
    public void ShHelpers_CountsDegreesAndActivation()
    {
        Assert.Equal(new[] { 1, 4, 9, 16 }, Enumerable.Range(0, 4).Select(SplatMath.ShCoefficientCount).ToArray());
        Assert.Equal(3, SplatMath.DegreeFromRestCount(45));
        Assert.Equal(0, SplatMath.DegreeFromRestCount(0));
        Assert.Null(SplatMath.DegreeFromRestCount(10));
        Assert.Equal(0.5f, SplatMath.Sigmoid(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => SplatMath.ShCoefficientCount(4));
    }
}

public sealed class SceneBudgetTests
{
    [Fact]
    public void Checks_AllowTheLimitAndReportBeyondIt()
    {
        var budget = SceneBudget.Default;

        Assert.Null(budget.CheckTriangles(50_000_000));
        var violation = budget.CheckTriangles(50_000_001);
        Assert.NotNull(violation);
        Assert.Equal(SceneBudgetKind.Triangles, violation.Kind);
        Assert.Contains("50,000,000", violation.Message, StringComparison.Ordinal);
        Assert.NotNull(budget.CheckSplats(10_000_001));
        Assert.NotNull(budget.CheckLayers(2001));
        Assert.NotNull(budget.CheckTextureDimension(16385, 10));
        Assert.Null(budget.CheckTextureBytes(1L << 30));
    }

    [Fact]
    public void VolumeDownsampling_MeetsTheAxisAndByteBudgets()
    {
        var budget = SceneBudget.Default;

        Assert.Equal(1, budget.VolumeDownsampleFactor(new VolumeDimensions(512, 512, 512)));
        Assert.Equal(2, budget.VolumeDownsampleFactor(new VolumeDimensions(1024, 1024, 1024)));
        Assert.Equal(3, budget.VolumeDownsampleFactor(new VolumeDimensions(1024, 1024, 1024), bytesPerVoxel: 8));
        Assert.Equal(2, budget.VolumeDownsampleFactor(new VolumeDimensions(600, 10, 10)));
        Assert.Equal(new VolumeDimensions(300, 5, 4), SceneBudget.DownsampledDimensions(new VolumeDimensions(600, 10, 7), 2));
    }

    [Fact]
    public void FitTexture_KeepsTheAspectWithinTheDimensionLimit()
    {
        Assert.Equal((16384, 4096), SceneBudget.Default.FitTexture(32768, 8192));
        Assert.Equal((100, 50), SceneBudget.Default.FitTexture(100, 50));
    }

    [Fact]
    public void Evaluate_ReportsOversizedVolumesWithoutLoadingThem()
    {
        var volume = new SceneVolume("/Big", new VolumeDimensions(600, 10, 10), () => throw new InvalidOperationException("must stay lazy"), Matrix4x4.Identity);
        var snapshot = Snapshot([Prim("/Big")], [], StaticSceneTransforms.Identity, [volume]);

        var violations = SceneBudget.Default.Evaluate(snapshot);

        Assert.Equal(SceneBudgetKind.VolumeVoxels, Assert.Single(violations).Kind);
    }
}
