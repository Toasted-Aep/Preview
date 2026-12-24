namespace PreviewClone.Scene3D.Tests;

/// <summary>Hand-written USDA fixtures (M4-DESIGN §4 tests). Every fixture is written into a <see cref="TempDirectory"/>.</summary>
internal static class UsdFixtures
{
    /// <summary>
    /// A single-layer scene: a textured quad with a GeomSubset, an implicit cube, a cube inheriting its size from a class,
    /// two instanceable internal references, a PointInstancer, a subdivision surface, a time-sampled Xform, a hidden mesh,
    /// a camera and two lights.
    /// </summary>
    public const string SceneUsda = """
        #usda 1.0
        (
            defaultPrim = "World"
            upAxis = "Y"
            metersPerUnit = 0.01
            startTimeCode = 0
            endTimeCode = 10
            timeCodesPerSecond = 24
        )

        class Xform "_Proto"
        {
            def Mesh "Tri"
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
            }
        }

        class "_Big"
        {
            double size = 3
        }

        def Xform "World" (
            kind = "assembly"
        )
        {
            def Mesh "Quad" (
                prepend apiSchemas = ["MaterialBindingAPI"]
            )
            {
                int[] faceVertexCounts = [4, 4]
                int[] faceVertexIndices = [0, 1, 4, 3, 1, 2, 5, 4]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (2, 0, 0), (0, 1, 0), (1, 1, 0), (2, 1, 0)]
                texCoord2f[] primvars:st = [(0, 0), (0.5, 0), (1, 0), (0, 1), (0.5, 1), (1, 1)] (
                    interpolation = "vertex"
                )
                uniform token subdivisionScheme = "none"
                rel material:binding = </World/Looks/Red>

                def GeomSubset "Right" (
                    prepend apiSchemas = ["MaterialBindingAPI"]
                )
                {
                    uniform token elementType = "face"
                    uniform token familyName = "materialBind"
                    int[] indices = [1]
                    rel material:binding = </World/Looks/Textured>
                }
            }

            def Cube "Box"
            {
                double size = 2
                double3 xformOp:translate = (5, 0, 0)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def Cube "Inherited" (
                inherits = </_Big>
            )
            {
                double3 xformOp:translate = (0, -5, 0)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def Xform "InstanceA" (
                instanceable = true
                prepend references = </_Proto>
            )
            {
                double3 xformOp:translate = (-5, 0, 0)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def Xform "InstanceB" (
                instanceable = true
                prepend references = </_Proto>
            )
            {
                double3 xformOp:translate = (-8, 0, 0)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def PointInstancer "Scatter"
            {
                rel prototypes = [</World/Scatter/Protos/Tri>]
                int[] protoIndices = [0, 0, 0]
                point3f[] positions = [(0, 10, 0), (10, 10, 0), (20, 10, 0)]

                def Scope "Protos"
                {
                    def Mesh "Tri"
                    {
                        int[] faceVertexCounts = [3]
                        int[] faceVertexIndices = [0, 1, 2]
                        point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                        uniform token subdivisionScheme = "none"
                    }
                }
            }

            def Mesh "Subdiv"
            {
                int[] faceVertexCounts = [4]
                int[] faceVertexIndices = [0, 1, 2, 3]
                point3f[] points = [(0, 0, -3), (1, 0, -3), (1, 1, -3), (0, 1, -3)]
            }

            def Xform "Animated"
            {
                double3 xformOp:translate.timeSamples = {
                    0: (0, 0, 0),
                    10: (10, 0, 0),
                }
                uniform token[] xformOpOrder = ["xformOp:translate"]

                def Mesh "Tri"
                {
                    int[] faceVertexCounts = [3]
                    int[] faceVertexIndices = [0, 1, 2]
                    point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                    uniform token subdivisionScheme = "none"
                }
            }

            def Mesh "Hidden"
            {
                token visibility = "invisible"
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
            }

            def Camera "Cam"
            {
                float focalLength = 35
                float horizontalAperture = 36
                float verticalAperture = 24
                float2 clippingRange = (0.1, 1000)
                double3 xformOp:translate = (0, 0, 20)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def SphereLight "Bulb"
            {
                float inputs:intensity = 10
                float inputs:radius = 0.5
            }

            def DistantLight "Sun"
            {
                float inputs:intensity = 3
                float inputs:angle = 1
            }

            def Scope "Looks"
            {
                def Material "Red"
                {
                    token outputs:surface.connect = </World/Looks/Red/Surface.outputs:surface>

                    def Shader "Surface"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        color3f inputs:diffuseColor = (1, 0, 0)
                        float inputs:metallic = 0.5
                        float inputs:roughness = 0.25
                        token outputs:surface
                    }
                }

                def Material "Textured"
                {
                    token outputs:surface.connect = </World/Looks/Textured/Surface.outputs:surface>

                    def Shader "Surface"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        color3f inputs:diffuseColor = (0.5, 0.5, 0.5)
                        color3f inputs:diffuseColor.connect = </World/Looks/Textured/Tex.outputs:rgb>
                        token outputs:surface
                    }

                    def Shader "Tex"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./tex.png@
                        float2 inputs:st.connect = </World/Looks/Textured/St.outputs:result>
                        token inputs:wrapS = "repeat"
                        token inputs:wrapT = "clamp"
                        float3 outputs:rgb
                    }

                    def Shader "St"
                    {
                        uniform token info:id = "UsdPrimvarReader_float2"
                        string inputs:varname = "st"
                        float2 outputs:result
                    }
                }
            }
        }
        """;

    /// <summary>The root of a composed stage: a sublayer, a reference with a variant selection and a payload.</summary>
    /// <param name="variant">The selected <c>shape</c> variant ("cube" or "sphere").</param>
    /// <returns>The USDA text.</returns>
    public static string ComposedRoot(string variant) => $$"""
        #usda 1.0
        (
            defaultPrim = "Root"
            upAxis = "Z"
            metersPerUnit = 1
            subLayers = [
                @./sub.usda@
            ]
        )

        def Xform "Root"
        {
            def "Ref" (
                prepend references = @./ref.usda@</Asset>
                variants = {
                    string shape = "{{variant}}"
                }
            )
            {
            }

            def "Payloaded" (
                prepend payload = @./payload.usda@</Thing>
            )
            {
                double3 xformOp:translate = (0, 0, 4)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }
        }
        """;

    /// <summary>The sublayer of <see cref="ComposedRoot"/>.</summary>
    public const string ComposedSub = """
        #usda 1.0

        over "Root"
        {
            def Cube "FromSub"
            {
                double3 xformOp:translate = (3, 0, 0)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }
        }
        """;

    /// <summary>The referenced asset with a <c>shape</c> variant set.</summary>
    public const string ComposedRef = """
        #usda 1.0

        def Xform "Asset" (
            variantSets = "shape"
        )
        {
            variantSet "shape" = {
                "cube" {
                    def Cube "Geo"
                    {
                    }
                }
                "sphere" {
                    def Sphere "Geo"
                    {
                    }
                }
            }
        }
        """;

    /// <summary>The payload of <see cref="ComposedRoot"/>.</summary>
    public const string ComposedPayload = """
        #usda 1.0

        def Xform "Thing"
        {
            def Cone "Geo"
            {
            }
        }
        """;

    /// <summary>
    /// UsdPreviewSurface materials whose scalar inputs read single channels: a separate map per input, a roughness map with a
    /// constant metalness, and one packed occlusion-roughness-metalness map.
    /// </summary>
    public const string ScalarMapsUsda = """
        #usda 1.0
        (
            defaultPrim = "World"
        )

        def Xform "World"
        {
            def Mesh "A" (
                prepend apiSchemas = ["MaterialBindingAPI"]
            )
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
                rel material:binding = </World/Looks/Separate>
            }

            def Mesh "B" (
                prepend apiSchemas = ["MaterialBindingAPI"]
            )
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
                rel material:binding = </World/Looks/RoughOnly>
            }

            def Mesh "C" (
                prepend apiSchemas = ["MaterialBindingAPI"]
            )
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
                rel material:binding = </World/Looks/Packed>
            }

            def Scope "Looks"
            {
                def Material "Separate"
                {
                    token outputs:surface.connect = </World/Looks/Separate/Preview.outputs:surface>

                    def Shader "Preview"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        float inputs:roughness.connect = </World/Looks/Separate/Rough.outputs:r>
                        float inputs:metallic.connect = </World/Looks/Separate/Metal.outputs:r>
                        float inputs:opacity.connect = </World/Looks/Separate/Alpha.outputs:r>
                        float inputs:occlusion.connect = </World/Looks/Separate/Ao.outputs:g>
                        token outputs:surface
                    }

                    def Shader "Rough"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./rough.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }

                    def Shader "Metal"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./metal.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }

                    def Shader "Alpha"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./alpha.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }

                    def Shader "Ao"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./ao.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }
                }

                def Material "RoughOnly"
                {
                    token outputs:surface.connect = </World/Looks/RoughOnly/Preview.outputs:surface>

                    def Shader "Preview"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        float inputs:metallic = 1
                        float inputs:roughness.connect = </World/Looks/RoughOnly/Rough.outputs:r>
                        token outputs:surface
                    }

                    def Shader "Rough"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./rough.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }
                }

                def Material "Packed"
                {
                    token outputs:surface.connect = </World/Looks/Packed/Preview.outputs:surface>

                    def Shader "Preview"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        float inputs:roughness.connect = </World/Looks/Packed/Orm.outputs:g>
                        float inputs:metallic.connect = </World/Looks/Packed/Orm.outputs:b>
                        token outputs:surface
                    }

                    def Shader "Orm"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./orm.png@
                        token inputs:sourceColorSpace = "raw"
                        float outputs:r
                        float outputs:g
                        float outputs:b
                        float outputs:a
                    }
                }
            }
        }
        """;

    /// <summary>A UsdSkel rig whose tip joint rotates 90° about Z between time 0 and 1.</summary>
    public const string SkelUsda = """
        #usda 1.0
        (
            defaultPrim = "Rig"
            startTimeCode = 0
            endTimeCode = 1
            upAxis = "Y"
        )

        def SkelRoot "Rig"
        {
            def Skeleton "Skel" (
                prepend apiSchemas = ["SkelBindingAPI"]
            )
            {
                uniform token[] joints = ["root", "root/tip"]
                uniform matrix4d[] bindTransforms = [((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1)), ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 1, 0, 1))]
                uniform matrix4d[] restTransforms = [((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1)), ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 1, 0, 1))]
                rel skel:animationSource = </Rig/Skel/Anim>

                def SkelAnimation "Anim"
                {
                    uniform token[] joints = ["root", "root/tip"]
                    float3[] translations = [(0, 0, 0), (0, 1, 0)]
                    quatf[] rotations.timeSamples = {
                        0: [(1, 0, 0, 0), (1, 0, 0, 0)],
                        1: [(1, 0, 0, 0), (0.70710677, 0, 0, 0.70710677)],
                    }
                    half3[] scales = [(1, 1, 1), (1, 1, 1)]
                }
            }

            def Mesh "Arm" (
                prepend apiSchemas = ["SkelBindingAPI"]
            )
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 1, 0), (1, 1, 0), (1, 1.5, 0)]
                uniform token subdivisionScheme = "none"
                int[] primvars:skel:jointIndices = [1, 1, 1] (
                    elementSize = 1
                    interpolation = "vertex"
                )
                float[] primvars:skel:jointWeights = [1, 1, 1] (
                    elementSize = 1
                    interpolation = "vertex"
                )
                matrix4d primvars:skel:geomBindTransform = ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1))
                rel skel:skeleton = </Rig/Skel>
            }

            def Xform "Static"
            {
                def Cube "Box"
                {
                }
            }
        }
        """;

    /// <summary>
    /// A stage whose references point at a UNC share and an http URL (hosts under the reserved <c>.invalid</c> TLD, so
    /// nothing could ever be reached), plus a local mesh.
    /// </summary>
    public const string GuardUsda = """
        #usda 1.0

        def Xform "Root"
        {
            def "Unc" (
                prepend references = @\\pv3d-guard-test.invalid\share\asset.usda@
            )
            {
            }

            def "Web" (
                prepend references = @http://pv3d-guard-test.invalid/asset.usda@
            )
            {
            }

            def Mesh "Local"
            {
                int[] faceVertexCounts = [3]
                int[] faceVertexIndices = [0, 1, 2]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
                uniform token subdivisionScheme = "none"
            }
        }
        """;

    /// <summary>A plain grid of <paramref name="quads"/> × 1 quads (2 triangles each) for budget tests.</summary>
    /// <param name="quads">The quad count.</param>
    /// <returns>The USDA text.</returns>
    public static string GridUsda(int quads)
    {
        var points = string.Join(", ", Enumerable.Range(0, quads + 1).SelectMany(i => new[] { $"({i}, 0, 0)", $"({i}, 1, 0)" }));
        var counts = string.Join(", ", Enumerable.Repeat("4", quads));
        var indices = string.Join(", ", Enumerable.Range(0, quads).Select(i => $"{2 * i}, {2 * i + 2}, {2 * i + 3}, {2 * i + 1}"));
        return $$"""
            #usda 1.0

            def Mesh "GridA"
            {
                int[] faceVertexCounts = [{{counts}}]
                int[] faceVertexIndices = [{{indices}}]
                point3f[] points = [{{points}}]
                uniform token subdivisionScheme = "none"
            }

            def Mesh "GridB"
            {
                int[] faceVertexCounts = [{{counts}}]
                int[] faceVertexIndices = [{{indices}}]
                point3f[] points = [{{points}}]
                uniform token subdivisionScheme = "none"
            }
            """;
    }

    /// <summary>Writes <see cref="SceneUsda"/> and its texture into a folder.</summary>
    /// <param name="temp">The folder.</param>
    /// <param name="name">The file name.</param>
    /// <returns>The scene path.</returns>
    public static string WriteScene(TempDirectory temp, string name = "scene.usda")
    {
        temp.Write("tex.png", Fixtures.Png(8, 8));
        return temp.Write(name, SceneUsda);
    }

    /// <summary>Writes the composed stage into a folder.</summary>
    /// <param name="temp">The folder.</param>
    /// <param name="variant">The selected variant.</param>
    /// <returns>The root path.</returns>
    public static string WriteComposed(TempDirectory temp, string variant = "sphere")
    {
        temp.Write("sub.usda", ComposedSub);
        temp.Write("ref.usda", ComposedRef);
        temp.Write("payload.usda", ComposedPayload);
        return temp.Write("root.usda", ComposedRoot(variant));
    }
}
