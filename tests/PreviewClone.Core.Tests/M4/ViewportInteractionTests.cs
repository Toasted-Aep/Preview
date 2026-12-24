using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Tests.M4;

public sealed class ViewportInteractionTests
{
    private const double Slop = 4;

    [Theory]
    [InlineData(ViewportModifiers.None, PickMode.Group, false)]
    [InlineData(ViewportModifiers.Shift, PickMode.Group, true)]
    [InlineData(ViewportModifiers.Alt, PickMode.SubMesh, false)]
    [InlineData(ViewportModifiers.Alt | ViewportModifiers.Shift, PickMode.Material, false)]
    public void LeftPressWithoutMovement_IsAClickWithEveryModifier(ViewportModifiers modifiers, PickMode mode, bool adds)
    {
        var gesture = new ViewportGesture();

        Assert.True(gesture.Press(new PointD(100, 100), ViewportButtons.Primary, modifiers, toolTookPress: false));
        Assert.False(gesture.Move(new PointD(103, 98), Slop, out _));

        Assert.Equal(ViewportReleaseAction.Click, gesture.Release());
        Assert.False(gesture.IsActive);
        Assert.Equal(mode, SceneSelection.GetPickMode(gesture.Modifiers));
        Assert.Equal(adds, SceneSelection.AddsToSelection(gesture.Modifiers));
    }

    [Theory]
    [InlineData(ViewportButtons.Primary, ViewportModifiers.None, ViewportDragKind.Orbit)]
    [InlineData(ViewportButtons.Primary, ViewportModifiers.Shift, ViewportDragKind.Pan)]
    [InlineData(ViewportButtons.Secondary, ViewportModifiers.None, ViewportDragKind.Pan)]
    [InlineData(ViewportButtons.Middle, ViewportModifiers.None, ViewportDragKind.Pan)]
    public void MovingPastTheSlop_DragsTheCameraAndIsNoClick(ViewportButtons buttons, ViewportModifiers modifiers, ViewportDragKind kind)
    {
        var gesture = new ViewportGesture();
        gesture.Press(new PointD(100, 100), buttons, modifiers, toolTookPress: false);

        Assert.Equal(kind, gesture.Kind);
        Assert.True(gesture.Move(new PointD(110, 95), Slop, out var first));
        Assert.True(gesture.Move(new PointD(111, 95), Slop, out var second)); // small steps still count once it is a drag
        Assert.Equal(new PointD(10, -5), first);
        Assert.Equal(new PointD(1, 0), second);
        Assert.Equal(ViewportReleaseAction.None, gesture.Release());
    }

    [Fact]
    public void RightClickOpensTheMenu_MiddleClickDoesNothing_AndToolPressesStayWithTheTool()
    {
        var gesture = new ViewportGesture();
        gesture.Press(default, ViewportButtons.Secondary, ViewportModifiers.None, toolTookPress: false);
        Assert.Equal(ViewportReleaseAction.ContextMenu, gesture.Release());

        gesture.Press(default, ViewportButtons.Middle, ViewportModifiers.None, toolTookPress: false);
        Assert.Equal(ViewportReleaseAction.None, gesture.Release());

        Assert.False(gesture.Press(default, ViewportButtons.None, ViewportModifiers.None, toolTookPress: false));

        gesture.Press(default, ViewportButtons.Primary, ViewportModifiers.Shift, toolTookPress: true);
        Assert.False(gesture.Move(new PointD(50, 50), Slop, out _));
        Assert.Equal(ViewportReleaseAction.Tool, gesture.Release());

        gesture.Press(default, ViewportButtons.Primary, ViewportModifiers.None, toolTookPress: true);
        Assert.True(gesture.Cancel());
        gesture.Press(default, ViewportButtons.Primary, ViewportModifiers.None, toolTookPress: false);
        Assert.False(gesture.Cancel());
    }

    [Fact]
    public void Click_SelectsTheObjectNotTheWorld_EvenBesideOtherRootPrims()
    {
        // The camera and the materials beside /World must not make a click select the whole scene.
        var scene = Scene("/World", [("/World", "Xform"), ("/World/Table", "Xform"), ("/World/Table/Leg", "Mesh"), ("/ImmersiveCamera1", "Camera"), ("/Materials", "Scope")], "/World/Table/Leg");
        var root = SceneSelection.FindEnclosingRoot(scene);

        Assert.Equal("/World", root);
        Assert.Equal("/World/Table", SceneSelection.ResolveClick("/World/Table/Leg", root, [], drillDown: false));
        Assert.Equal("/World/Table/Leg", SceneSelection.ResolveClick("/World/Table/Leg", root, ["/World/Table"], drillDown: true));
        Assert.Equal("/World/Table/Leg", SceneSelection.ResolveClick("/World/Table/Leg", root, ["/World/Table/Leg"], drillDown: true));
        Assert.Equal("/World/Table", SceneSelection.ResolveClick("/World/Table/Leg", root, ["/World/Ball"], drillDown: true));

        // Without a default prim the only root with geometry counts; with two of them a click selects one of the roots.
        var unnamed = Scene(null, [("/Car", "Xform"), ("/Car/Body", "Mesh"), ("/Cam", "Camera")], "/Car/Body");
        Assert.Equal("/Car", SceneSelection.FindEnclosingRoot(unnamed));
        var two = Scene(null, [("/A", "Xform"), ("/A/M", "Mesh"), ("/B", "Mesh")], "/A/M", "/B");
        Assert.Null(SceneSelection.FindEnclosingRoot(two));
        Assert.Equal("/A", SceneSelection.ResolveClick("/A/M", null, [], drillDown: false));

        // A mesh that is the root itself is still selectable.
        Assert.Equal("/Gear", SceneSelection.ResolveClick("/Gear", "/Gear", [], drillDown: false));
    }

    [Fact]
    public void NewCameras_GoUnderTheDefaultPrim_OrItsCamerasGroup()
    {
        var plain = Scene("/World", [("/World", "Xform"), ("/World/Ball", "Mesh"), ("/World/Camera1", "Camera")], "/World/Ball");
        Assert.Equal("/World/Camera2", SceneSelection.MakeCameraPath(plain, "Camera"));

        var grouped = Scene("/World", [("/World", "Xform"), ("/World/Cameras", "Scope"), ("/World/Ball", "Mesh")], "/World/Ball");
        Assert.Equal("/World/Cameras/ImmersiveCamera1", SceneSelection.MakeCameraPath(grouped, "ImmersiveCamera"));

        // A mesh or an instance cannot hold the camera.
        var mesh = Scene("/Gear", [("/Gear", "Mesh")], "/Gear");
        Assert.Equal("/Camera1", SceneSelection.MakeCameraPath(mesh, "Camera"));
        var instance = Scene("/World", [("/World", "Xform"), ("/World/Part", "Proxy")], "/World/Part");
        Assert.Equal("/Camera1", SceneSelection.MakeCameraPath(instance, "Camera"));
    }

    private static SceneSnapshot Scene(string? defaultPrim, (string Path, string Type)[] prims, params string[] meshes) => new(
        new SceneStageInfo(UpAxis.Y, 0.01, 0, 0, 24, defaultPrim, isMultiLayer: false, 1, Format3D.Usda),
        prims.Select(p => new ScenePrimInfo(p.Path, p.Type, string.Empty, 0, PrimVisibility.Inherited, isActive: true, isInstanceProxy: p.Type == "Proxy", isFileReferenceRoot: false)).ToArray(),
        meshes.Select(m => new SceneMesh(m, [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2])).ToArray(),
        [], [], [], [], [],
        StaticSceneTransforms.Identity,
        0);
}
