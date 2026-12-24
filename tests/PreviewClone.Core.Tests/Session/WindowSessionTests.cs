using System.ComponentModel;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Tests.Session;

public sealed class WindowSessionTests
{
    private static PreviewDocument Doc(string name) => new(new ImageDocState(), $@"C:\pictures\{name}.png");

    private static DocumentGroup GroupWith(params PreviewDocument[] docs)
    {
        var group = new DocumentGroup();
        foreach (var doc in docs)
        {
            group.Add(doc);
        }

        return group;
    }

    [Fact]
    public void NewSession_HasDefaults()
    {
        var id = Guid.NewGuid();
        var session = new WindowSession(id);

        Assert.Equal(id, session.WindowId);
        Assert.Empty(session.Tabs);
        Assert.Null(session.ActiveGroup);
        Assert.Null(session.ActiveDocument);
        Assert.Equal(SidebarMode.Hidden, session.SidebarMode);
        Assert.False(session.IsMarkupToolbarOpen);
        Assert.False(session.IsFormFillingToolbarOpen);
        Assert.False(session.IsInspectorOpen);
        Assert.NotNull(session.Compositor);
        Assert.Equal(nint.Zero, session.Hwnd);
    }

    [Fact]
    public void AddGroup_ActivatesItAndExposesActiveDocument()
    {
        var session = new WindowSession();
        var doc = Doc("a");
        var group = GroupWith(doc);

        session.AddGroup(group);

        Assert.Same(group, session.ActiveGroup);
        Assert.Equal(group.GroupId, session.ActiveGroupId);
        Assert.Same(doc, session.ActiveDocument);
    }

    [Fact]
    public void FirstGroupAddedToTabsDirectly_IsActivated()
    {
        var session = new WindowSession();
        var group = GroupWith(Doc("a"));

        session.Tabs.Add(group);

        Assert.Same(group, session.ActiveGroup);
    }

    [Fact]
    public void AddGroup_WithoutActivate_KeepsCurrentTab()
    {
        var session = new WindowSession();
        var first = GroupWith(Doc("a"));
        var second = GroupWith(Doc("b"));
        session.AddGroup(first);

        session.AddGroup(second, activate: false);

        Assert.Same(first, session.ActiveGroup);
        Assert.Equal(2, session.Tabs.Count);
    }

    [Fact]
    public void AddingSameGroupTwice_Throws()
    {
        var session = new WindowSession();
        var group = GroupWith(Doc("a"));
        session.AddGroup(group);

        Assert.Throws<ArgumentException>(() => session.AddGroup(group));
    }

    [Fact]
    public void SettingUnknownActiveGroup_Throws()
    {
        var session = new WindowSession();

        Assert.Throws<ArgumentException>(() => session.ActiveGroupId = Guid.NewGuid());
    }

    [Fact]
    public void RemovingActiveGroup_ActivatesNeighbourAndRemovingAllClears()
    {
        var session = new WindowSession();
        var a = GroupWith(Doc("a"));
        var b = GroupWith(Doc("b"));
        var c = GroupWith(Doc("c"));
        session.AddGroup(a);
        session.AddGroup(b);
        session.AddGroup(c);
        session.ActiveGroupId = b.GroupId;

        Assert.True(session.RemoveGroup(b.GroupId));
        Assert.Same(c, session.ActiveGroup);

        session.RemoveGroup(c.GroupId);
        Assert.Same(a, session.ActiveGroup);

        session.RemoveGroup(a.GroupId);
        Assert.Null(session.ActiveGroupId);
        Assert.False(session.RemoveGroup(a.GroupId));
    }

    [Fact]
    public void ActiveDocumentChange_InActiveGroup_RaisesPropertyChanged()
    {
        var session = new WindowSession();
        var first = Doc("a");
        var second = Doc("b");
        var group = GroupWith(first, second);
        session.AddGroup(group);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)session).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        group.Select(first.Id);

        Assert.Contains(nameof(WindowSession.ActiveDocument), changed);
        Assert.Same(first, session.ActiveDocument);
    }

    [Fact]
    public void InactiveGroupChanges_DoNotRaiseActiveDocument()
    {
        var session = new WindowSession();
        var oldDoc = Doc("a");
        var otherDoc = Doc("b");
        var oldGroup = GroupWith(oldDoc, otherDoc);
        var newGroup = GroupWith(Doc("c"));
        session.AddGroup(oldGroup);
        session.AddGroup(newGroup);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)session).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        oldGroup.Select(oldDoc.Id);

        Assert.DoesNotContain(nameof(WindowSession.ActiveDocument), changed);
    }

    [Fact]
    public void FindDocument_SearchesAllTabs()
    {
        var session = new WindowSession();
        var a = Doc("a");
        var b = Doc("b");
        session.AddGroup(GroupWith(a));
        session.AddGroup(GroupWith(b));

        Assert.Same(a, session.FindDocument(a.Id));
        Assert.Same(b, session.FindDocument(b.Id));
        Assert.Null(session.FindDocument(Guid.NewGuid()));
        Assert.Equal([a, b], session.AllDocuments);
    }

    [Fact]
    public void ChromeFlags_RaisePropertyChanged()
    {
        var session = new WindowSession();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)session).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        session.SidebarMode = SidebarMode.Thumbnails;
        session.IsInspectorOpen = true;
        session.IsMarkupToolbarOpen = true;
        session.IsFormFillingToolbarOpen = true;
        session.Hwnd = 42;

        Assert.Equal(
            [nameof(WindowSession.SidebarMode), nameof(WindowSession.IsInspectorOpen), nameof(WindowSession.IsMarkupToolbarOpen), nameof(WindowSession.IsFormFillingToolbarOpen), nameof(WindowSession.Hwnd)],
            changed);
    }
}

public sealed class CompositorAndGlassPolicyTests
{
    [Theory]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, true, true, false, true)]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, true, true, false, true)]
    public void Policy_DerivesRefractionAndSolidFallback(bool transparency, bool highContrast, bool energySaver, bool refraction, bool solid)
    {
        var policy = new LiquidGlassPolicy(transparency, highContrast, energySaver, 0.5f);

        Assert.Equal(refraction, policy.UseRefraction);
        Assert.Equal(solid, policy.UseSolidFallback);
    }

    [Theory]
    [InlineData(-1f, 0f)]
    [InlineData(0.25f, 0.25f)]
    [InlineData(3f, 1f)]
    [InlineData(float.NaN, 0.5f)]
    public void Policy_ClampsIntensity(float requested, float expected)
    {
        Assert.Equal(expected, new LiquidGlassPolicy(true, false, false, requested).Intensity);
        Assert.Equal(expected, (LiquidGlassPolicy.Default with { Intensity = requested }).Intensity);
    }

    [Fact]
    public void Policy_DefaultAllowsRefraction()
    {
        Assert.True(LiquidGlassPolicy.Default.UseRefraction);
        Assert.Equal(0.5f, LiquidGlassPolicy.Default.Intensity);
    }

    [Fact]
    public void Compositor_AllowedHeadroomRequiresForeground()
    {
        var state = new CompositorState { DisplayMaxHeadroom = 4.0 };

        Assert.Equal(1.0, state.AllowedHeadroom);
        state.IsForegroundActive = true;
        Assert.Equal(4.0, state.AllowedHeadroom);
    }

    [Fact]
    public void Compositor_HeadroomChangesRaiseAllowedHeadroom()
    {
        var state = new CompositorState();
        var changed = new List<string?>();
        state.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        state.IsForegroundActive = true;
        state.DisplayMaxHeadroom = 2.5;

        Assert.Equal(
            [nameof(CompositorState.IsForegroundActive), nameof(CompositorState.AllowedHeadroom), nameof(CompositorState.DisplayMaxHeadroom), nameof(CompositorState.AllowedHeadroom)],
            changed);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Compositor_RejectsInvalidHeadroom(double headroom)
    {
        var state = new CompositorState();

        Assert.Throws<ArgumentOutOfRangeException>(() => state.DisplayMaxHeadroom = headroom);
    }

    [Fact]
    public void Compositor_ScrollOffsetDrivesIsScrolledFromTop()
    {
        var state = new CompositorState();
        Assert.False(state.IsScrolledFromTop);

        state.CanvasScrollOffsetY = 12;

        Assert.True(state.IsScrolledFromTop);
    }

    [Fact]
    public void Compositor_GlassPolicyRejectsNull()
    {
        var state = new CompositorState();

        Assert.Same(LiquidGlassPolicy.Default, state.GlassPolicy);
        Assert.Throws<ArgumentNullException>(() => state.GlassPolicy = null!);
    }
}
