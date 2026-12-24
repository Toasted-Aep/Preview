using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class GainMapTests
{
    // Content boost 1×..4× (log2 0..2); map blends in between display headroom 2× and 8× (log2 1..3).
    private static readonly GainMapMetadata Meta = new(new GainMapChannel(0, 2), hdrCapacityMin: 1, hdrCapacityMax: 3);

    [Theory]
    [InlineData(1.0, 0.0)]
    [InlineData(2.0, 0.0)]
    [InlineData(4.0, 0.5)]
    [InlineData(8.0, 1.0)]
    [InlineData(16.0, 1.0)]
    [InlineData(0.5, 0.0)]
    public void Weight_InterpolatesLog2HeadroomBetweenCapacities(double headroom, double expected)
        => TestSupport.Near(expected, GainMapMath.Weight(headroom, Meta), 1e-12);

    [Fact]
    public void Weight_IsInvertedForHdrBase_AndStepsForEqualCapacities()
    {
        var hdrBase = new GainMapMetadata(new GainMapChannel(-2, 0), 1, 3, baseRenditionIsHdr: true);
        TestSupport.Near(1.0, GainMapMath.Weight(1, hdrBase));
        TestSupport.Near(0.0, GainMapMath.Weight(8, hdrBase));
        var step = new GainMapMetadata(new GainMapChannel(0, 1), 1, 1);
        Assert.Equal(0.0, GainMapMath.Weight(1.9, step));
        Assert.Equal(1.0, GainMapMath.Weight(2.0, step));
    }

    [Fact]
    public void Apply_AtHeadroomOneAndCapacityMin_ReturnsBaseExactly()
    {
        var sdr = new LinearRgb(0.5, 0.25, 1.0);
        var gain = new LinearRgb(1, 0.5, 0);
        Assert.Equal(sdr, GainMapMath.Apply(sdr, gain, GainMapMath.Weight(1, Meta), Meta));
        Assert.Equal(sdr, GainMapMath.Apply(sdr, gain, GainMapMath.Weight(2, Meta), Meta));
    }

    [Fact]
    public void Apply_AtCapacityMaxAndBeyond_UsesFullBoostWithOffsets_WithoutClipping()
    {
        const double o = GainMapChannel.DefaultOffset;
        var expected = ((1.0 + o) * 4.0) - o;
        foreach (var headroom in new[] { 8.0, 100.0 })
        {
            var hdr = GainMapMath.Apply(LinearRgb.White, new LinearRgb(1, 1, 1), GainMapMath.Weight(headroom, Meta), Meta);
            TestSupport.Near(expected, hdr.R, 1e-12);
            Assert.True(hdr.G > 1.0);
        }

        var halfway = GainMapMath.Apply(0.5, 1.0, 0.5, Meta.Red);
        TestSupport.Near(((0.5 + o) * 2.0) - o, halfway, 1e-12);
    }

    [Fact]
    public void LogBoost_InterpolatesInLog2DomainWithGamma()
    {
        TestSupport.Near(0.0, GainMapMath.LogBoost(0, Meta.Red));
        TestSupport.Near(2.0, GainMapMath.LogBoost(1, Meta.Red));
        TestSupport.Near(1.0, GainMapMath.LogBoost(0.5, Meta.Red));
        var gamma2 = new GainMapChannel(0, 2, Gamma: 2);
        TestSupport.Near(1.0, GainMapMath.LogBoost(0.25, gamma2), 1e-12);
        var negative = new GainMapChannel(-1, 1);
        TestSupport.Near(((0.5 + GainMapChannel.DefaultOffset) * 0.5) - GainMapChannel.DefaultOffset, GainMapMath.Apply(0.5, 0, 1, negative), 1e-12);
    }

    [Fact]
    public void Metadata_ValidatesAndExposesLinearValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapChannel(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapChannel(0, 1, Gamma: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapMetadata(new GainMapChannel(0, 1), 2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapMetadata(new GainMapChannel(0, 1), -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapMetadata(new GainMapChannel(0, 1), 0, 1024)); // 2^1024 = infinity
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapChannel(0, GainMapChannel.MaxLog2Boost + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainMapChannel(-GainMapChannel.MaxLog2Boost - 1, 0));
        TestSupport.Near(65536.0, new GainMapMetadata(new GainMapChannel(0, 16), 0, GainMapMetadata.MaxLog2Headroom).PeakHeadroom, 1e-9);
        TestSupport.Near(8.0, Meta.PeakHeadroom, 1e-12);
        TestSupport.Near(2.0, Meta.HdrCapacityMinLinear, 1e-12);
        TestSupport.Near(4.0, Meta.Red.MaxContentBoost, 1e-12);
        Assert.True(Meta.IsSingleChannel);
        Assert.Same(Meta.Blue, Meta.GetChannel(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Meta.GetChannel(3));
    }

    [Fact]
    public void Sample_IsBilinearWithClampedEdges()
    {
        var map = ImageFrameBuffer.Create(2, 1, PixelFormatKind.Gray8);
        map.Pixels[1] = 255;
        double[] expected = [0, 0.25, 0.75, 1];
        for (var x = 0; x < 4; x++)
        {
            TestSupport.Near(expected[x], GainMapMath.Sample(map, x, 0, 4, 1).G, 1e-12);
        }

        var image = new GainMapImage(map, Meta);
        Assert.False(image.IsMultiChannel);
        Assert.False(image.CanRemux);
        Assert.True((image with { EncodedMap = [1], EncodedMetadata = [2] }).CanRemux);
    }
}
