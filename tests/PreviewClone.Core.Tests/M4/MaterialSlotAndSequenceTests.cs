using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Tests.M4;

public sealed class MaterialSlotTests
{
    private static readonly SceneTexture s_packed = new("packed", "packed.png", () => default);
    private static readonly SceneTexture s_metal = new("metal", "metal.png", () => default);
    private static readonly SceneTexture s_rough = new("rough", "rough.png", () => default);

    [Fact]
    public void PackedMap_SuppliesRoughnessFromGreen_AndMetalnessFromBlue()
    {
        var material = new ScenePbrMaterial("/M") { MetallicRoughnessTexture = s_packed };

        Assert.Equal((s_packed, TextureChannel.Green), (material.EffectiveRoughnessTexture, material.EffectiveRoughnessChannel));
        Assert.Equal((s_packed, TextureChannel.Blue), (material.EffectiveMetallicTexture, material.EffectiveMetallicChannel));
    }

    [Fact]
    public void SeparateMaps_WinOverThePackedOne_EachWithItsChannel()
    {
        var material = new ScenePbrMaterial("/M")
        {
            MetallicRoughnessTexture = s_packed,
            MetallicTexture = s_metal,
            MetallicChannel = TextureChannel.Alpha,
            RoughnessTexture = s_rough,
        };

        Assert.Equal((s_metal, TextureChannel.Alpha), (material.EffectiveMetallicTexture, material.EffectiveMetallicChannel));
        Assert.Equal((s_rough, TextureChannel.Red), (material.EffectiveRoughnessTexture, material.EffectiveRoughnessChannel));
    }

    [Fact]
    public void OneMap_LeavesTheOtherInputToItsConstant()
    {
        var roughOnly = new ScenePbrMaterial("/M") { RoughnessTexture = s_rough, Metallic = 1f };

        Assert.Null(roughOnly.EffectiveMetallicTexture);
        Assert.Same(s_rough, roughOnly.EffectiveRoughnessTexture);
        Assert.True(roughOnly.BoundChannels.HasFlag(MaterialChannels.Specular));
        Assert.Same(s_rough, roughOnly.GetTexture(MaterialChannel.Specular));
    }

    [Fact]
    public void SpecularWorkflow_HasNoMetalness_ButKeepsItsRoughnessMap()
    {
        var material = new ScenePbrMaterial("/M") { UseSpecularWorkflow = true, MetallicTexture = s_metal, RoughnessTexture = s_rough };

        Assert.Null(material.EffectiveMetallicTexture);
        Assert.Same(s_rough, material.EffectiveRoughnessTexture);
    }

    [Fact]
    public void VertexBudget_ReportsTheLimit()
    {
        var budget = SceneBudget.Default with { MaxVertices = 10 };

        Assert.Null(budget.CheckVertices(10));
        Assert.Equal(SceneBudgetKind.Vertices, budget.CheckVertices(11)!.Kind);
    }
}

public sealed class SequenceFileTests
{
    private static readonly Scene3DImageExportOptions s_image
        = new("png", new Scene3DRenderSettings(new CameraState(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY, 1f, 0.1f, 100f), 8, 8));

    [Fact]
    public void FileNames_AreNumberedNextToTheTemplate()
    {
        var folder = Path.GetFullPath("out");
        var options = new Scene3DSequenceExportOptions(s_image, 0, 2) { FirstNumber = 9, Digits = 2 };

        Assert.False(options.OverwriteExisting);
        Assert.Equal(
            [Path.Combine(folder, "a.b_09.png"), Path.Combine(folder, "a.b_10.png"), Path.Combine(folder, "a.b_11.png")],
            options.GetFileNames(Path.Combine(folder, "a.b.png")));
    }

    [Fact]
    public void Conflict_NamesTheFiles()
    {
        var one = new Scene3DExportConflictException([@"C:\out\a_0001.png"]);
        var two = new Scene3DExportConflictException([@"C:\out\a_0001.png", @"C:\out\a_0002.png"]);

        Assert.StartsWith("1 file of this sequence already exists", one.Message, StringComparison.Ordinal);
        Assert.StartsWith("2 files of this sequence already exist,", two.Message, StringComparison.Ordinal);
        Assert.Equal(2, two.Files.Count);
        Assert.Throws<ArgumentException>(() => new Scene3DExportConflictException([]));
    }
}
