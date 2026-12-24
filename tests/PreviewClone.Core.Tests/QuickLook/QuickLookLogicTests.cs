using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using static PreviewClone.Core.QuickLook.QuickLookModifiers;
using static PreviewClone.Core.QuickLook.QuickLookPresentation;

namespace PreviewClone.Core.Tests.QuickLook;

public sealed class QuickLookLogicTests
{
    private static readonly SizeD s_screen = new(1600, 1000);

    [Theory]
    [InlineData(QuickLookKey.Space, None, Closed, Windowed)]
    [InlineData(QuickLookKey.Space, None, Windowed, Closed)]
    [InlineData(QuickLookKey.Space, None, FullScreen, Closed)]
    [InlineData(QuickLookKey.Y, Control, Closed, Windowed)]
    [InlineData(QuickLookKey.Y, Control, Windowed, Closed)]
    [InlineData(QuickLookKey.Space, Alt, Closed, FullScreen)]
    [InlineData(QuickLookKey.Space, Alt, Windowed, FullScreen)]
    [InlineData(QuickLookKey.Space, Alt, FullScreen, Closed)]
    [InlineData(QuickLookKey.Y, Control | Alt, Closed, FullScreen)]
    [InlineData(QuickLookKey.Escape, None, Windowed, Closed)]
    [InlineData(QuickLookKey.Escape, None, FullScreen, Closed)]
    public void Triggers_OpenAndClose(QuickLookKey key, QuickLookModifiers modifiers, QuickLookPresentation now, QuickLookPresentation then)
        => Assert.Equal(then, QuickLookKeyPolicy.Decide(key, modifiers, new QuickLookKeyContext(now)));

    [Theory]
    [InlineData(QuickLookKey.Escape, None, Closed)] // Explorer's own Escape
    [InlineData(QuickLookKey.Y, None, Closed)]
    [InlineData(QuickLookKey.Y, Alt, Closed)]
    [InlineData(QuickLookKey.Y, Control | Shift, Closed)]
    [InlineData(QuickLookKey.Space, Control, Closed)] // selects a single file in Explorer
    [InlineData(QuickLookKey.Space, Shift, Closed)]
    [InlineData(QuickLookKey.Space, Windows, Closed)] // the keyboard layout
    [InlineData(QuickLookKey.Space, Control | Alt, Closed)]
    [InlineData(QuickLookKey.Other, None, Windowed)]
    public void OtherKeys_StayWithExplorer(QuickLookKey key, QuickLookModifiers modifiers, QuickLookPresentation now)
    {
        Assert.False(QuickLookKeyPolicy.IsCandidate(key, modifiers, now));
        Assert.Null(QuickLookKeyPolicy.Decide(key, modifiers, new QuickLookKeyContext(now)));
    }

    [Fact]
    public void Escape_GoesBackToTheWindow_WhenFullScreenCameFromIt()
    {
        Assert.Equal(Windowed, QuickLookKeyPolicy.Decide(QuickLookKey.Escape, None, new QuickLookKeyContext(FullScreen, CameFromWindow: true)));
        Assert.Equal(Closed, QuickLookKeyPolicy.Decide(QuickLookKey.Escape, None, new QuickLookKeyContext(Windowed, CameFromWindow: true)));
        Assert.Equal(Closed, QuickLookKeyPolicy.Decide(QuickLookKey.Space, None, new QuickLookKeyContext(FullScreen, CameFromWindow: true)));
    }

    [Fact]
    public void WhileEditing_NoKeyClosesTheWindow()
    {
        foreach (var key in Enum.GetValues<QuickLookKey>())
        {
            Assert.Null(QuickLookKeyPolicy.Decide(key, None, new QuickLookKeyContext(Windowed, IsEditing: true)));
        }
    }

    [Theory]
    [InlineData(100, null)] // "my file": the space is part of the name being typed to find the file
    [InlineData(699, null)]
    [InlineData(700, Windowed)]
    [InlineData(60000, Windowed)]
    public void SpaceWithinANameBeingTyped_IsNotATrigger(int milliseconds, QuickLookPresentation? expected)
        => Assert.Equal(expected, QuickLookKeyPolicy.Decide(QuickLookKey.Space, None, new QuickLookKeyContext(Closed, SinceTyping: TimeSpan.FromMilliseconds(milliseconds))));

    [Fact]
    public void Selection_StartsWithTheLastSelectedFile_AndKeepsTheOrder()
    {
        var selection = QuickLookSelection.Create(["a", "b", "c", "d"], "C")!;

        Assert.Equal(["c", "d", "a", "b"], selection.Items);
        Assert.Equal("c", selection.Current);
        Assert.False(selection.CanGoBack);
        Assert.Equal("b", selection.Move(100).Current);
        Assert.Same(selection, selection.Move(-1));
        Assert.Equal("c", selection.Move(3).Advance().Current); // the slide show starts again
        Assert.Equal("a", selection.GoTo(2).Current);
    }

    [Fact]
    public void Selection_WithoutOrWithUnknownFocus()
    {
        Assert.Null(QuickLookSelection.Create([]));
        Assert.Null(QuickLookSelection.Create(["", " "]));
        Assert.Equal("a", QuickLookSelection.Create(["a", "A", "b"], "gone")!.Current);
        Assert.Equal(2, QuickLookSelection.Create(["a", "A", "b"])!.Items.Count);
        Assert.False(QuickLookSelection.Create(["a"])!.HasSeveral);
        Assert.Throws<ArgumentOutOfRangeException>(() => QuickLookSelection.Create(["a"])!.GoTo(1));
    }

    [Theory]
    [InlineData(4000, 2000)]
    [InlineData(1000, 3000)]
    public void Window_HasTheShapeOfTheContent(double width, double height)
    {
        var size = new QuickLookWindowSizer().GetSize(new SizeD(width, height), s_screen);

        Assert.InRange(size.Width, QuickLookWindowSizer.Smallest.Width, s_screen.Width * 0.8);
        Assert.InRange(size.Height, QuickLookWindowSizer.Smallest.Height, s_screen.Height * 0.8);
        if (width > height)
        {
            Assert.Equal(width / height, size.Width / (size.Height - QuickLookWindowSizer.TitleBarHeight), 3);
        }
    }

    [Fact]
    public void Window_SmallPicturesAreNotEnlarged_ButPagesAre()
    {
        var sizer = new QuickLookWindowSizer();

        Assert.Equal(new SizeD(600, 400 + QuickLookWindowSizer.TitleBarHeight), sizer.GetSize(new SizeD(600, 400), s_screen));
        Assert.Equal(s_screen.Height * QuickLookWindowSizer.LargestShare, sizer.GetSize(new SizeD(595, 842), s_screen, canGrow: true).Height, 6);
        Assert.Equal(QuickLookWindowSizer.Smallest, sizer.GetSize(new SizeD(16, 16), s_screen));

        // A long text keeps its width: it scrolls.
        Assert.Equal(new SizeD(800, s_screen.Height * QuickLookWindowSizer.LargestShare), sizer.GetSize(new SizeD(800, 5000), s_screen, keepsShape: false));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(double.NaN, 10)]
    [InlineData(double.PositiveInfinity, 10)]
    public void Window_WithoutANaturalSize(double width, double height)
        => Assert.Equal(new SizeD(860, 640), new QuickLookWindowSizer().GetSize(new SizeD(width, height), s_screen));

    [Fact]
    public void Window_KeepsTheUsersSize_UntilItIsClosed()
    {
        var sizer = new QuickLookWindowSizer();
        sizer.OnUserResized(new SizeD(1000, 500));

        Assert.Equal(new SizeD(1000, 500), sizer.GetSize(new SizeD(100, 4000), s_screen));
        Assert.Equal(new SizeD(1000, 500), sizer.GetSize(new SizeD(8000, 100), s_screen));
        Assert.Equal(new SizeD(800, 500), sizer.GetSize(new SizeD(1, 1), new SizeD(800, 600))); // moved to a smaller screen

        sizer.Reset();
        Assert.NotEqual(new SizeD(1000, 500), sizer.GetSize(new SizeD(8000, 100), s_screen));
    }

    [Theory]
    [InlineData("a.PDF", QuickLookKind.Pdf)]
    [InlineData("a.heic", QuickLookKind.Image)]
    [InlineData("a.usdz", QuickLookKind.Scene3D)]
    [InlineData("a.mkv", QuickLookKind.Video)]
    [InlineData("a.flac", QuickLookKind.Audio)]
    [InlineData("a.markdown", QuickLookKind.Markdown)]
    [InlineData("a.csv", QuickLookKind.Spreadsheet)]
    [InlineData("a.rtf", QuickLookKind.Document)]
    [InlineData("a.pptx", QuickLookKind.Slides)]
    [InlineData("a.woff2", QuickLookKind.Font)]
    [InlineData("a.svg", QuickLookKind.Web)]
    [InlineData("a.zip", QuickLookKind.Archive)]
    [InlineData("a.cs", QuickLookKind.Code)]
    [InlineData("LICENSE", QuickLookKind.Code)]
    [InlineData("a.xyz", QuickLookKind.Unknown)]
    [InlineData("a", QuickLookKind.Unknown)]
    public void Files_GetTheirViewer(string name, QuickLookKind kind) => Assert.Equal(kind, QuickLookClassifier.Classify(@"C:\x\" + name));

    [Fact]
    public void Buttons_FollowTheKind()
    {
        Assert.Equal(QuickLookKind.Folder, QuickLookClassifier.Classify(@"C:\x\a.pdf", isFolder: true));
        foreach (var kind in Enum.GetValues<QuickLookKind>())
        {
            var buttons = QuickLookClassifier.GetButtons(kind);
            Assert.True(buttons.HasFlag(QuickLookButtons.Share));
            Assert.Equal(kind is QuickLookKind.Pdf or QuickLookKind.Image or QuickLookKind.Scene3D, buttons.HasFlag(QuickLookButtons.OpenWithPreview));
            Assert.NotEqual(buttons.HasFlag(QuickLookButtons.OpenWithPreview), buttons.HasFlag(QuickLookButtons.OpenWithDefault));
            Assert.Equal(kind is QuickLookKind.Pdf or QuickLookKind.Image, buttons.HasFlag(QuickLookButtons.Markup));
            Assert.Equal(kind is QuickLookKind.Video or QuickLookKind.Audio, buttons.HasFlag(QuickLookButtons.Trim));
        }
    }

    [Fact]
    public void Slideshow_GivesEveryFileItsTime()
    {
        var clock = new SlideshowClock();
        Assert.False(clock.Tick(TimeSpan.FromHours(1)));

        clock.Toggle(TimeSpan.FromSeconds(10));
        Assert.False(clock.Tick(TimeSpan.FromSeconds(13.9)));
        Assert.True(clock.Tick(TimeSpan.FromSeconds(14)));
        Assert.False(clock.Tick(TimeSpan.FromSeconds(14.1)));
        clock.OnItemShown(TimeSpan.FromSeconds(16)); // the user went on by hand
        Assert.False(clock.Tick(TimeSpan.FromSeconds(18)));
        Assert.True(clock.Tick(TimeSpan.FromSeconds(20)));
        clock.Toggle(TimeSpan.FromSeconds(21));
        Assert.False(clock.Tick(TimeSpan.FromSeconds(99)));
    }

    [Fact]
    public void Controls_HideTwoSecondsAfterTheLastMovement_UnlessInUse()
    {
        var hud = new HudVisibility();
        Assert.False(hud.IsVisible(TimeSpan.Zero));

        hud.OnActivity(TimeSpan.FromSeconds(5));
        Assert.True(hud.IsVisible(TimeSpan.FromSeconds(6.9)));
        Assert.False(hud.IsVisible(TimeSpan.FromSeconds(7)));
        hud.IsInUse = true;
        Assert.True(hud.IsVisible(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void Trim_HandlesNeverCross()
    {
        var range = new TrimRange(TimeSpan.FromSeconds(10));
        Assert.True(range.IsEverything);

        var cut = range.WithStart(TimeSpan.FromSeconds(2)).WithEnd(TimeSpan.FromSeconds(6));
        Assert.Equal(TimeSpan.FromSeconds(4), cut.Length);
        Assert.Equal(cut.End - TrimRange.Shortest, cut.WithStart(TimeSpan.FromSeconds(9)).Start);
        Assert.Equal(cut.Start + TrimRange.Shortest, cut.WithEnd(TimeSpan.Zero).End);
        Assert.Equal(TimeSpan.Zero, cut.WithStart(TimeSpan.FromSeconds(-1)).Start);
        Assert.Equal(TimeSpan.FromSeconds(10), cut.WithEnd(TimeSpan.FromSeconds(11)).End);
        Assert.Equal(TimeSpan.FromSeconds(2), cut.PlayFrom(TimeSpan.FromSeconds(6)));
        Assert.Equal(TimeSpan.FromSeconds(3), cut.PlayFrom(TimeSpan.FromSeconds(3)));
        Assert.True(cut.Revert().IsEverything);

        var tiny = new TrimRange(TimeSpan.FromMilliseconds(40)).WithStart(TimeSpan.FromSeconds(1));
        Assert.True(tiny.IsEverything); // shorter than the shortest part: nothing can be cut
    }

    [Fact]
    public void NewClip_NeverReplacesAFile()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\v\A (Trimmed).mp4", @"C:\v\a (trimmed 2).mp4" };

        Assert.Equal(@"C:\v\B (Trimmed).mov", TrimRange.GetClipPath(@"C:\v\B.mov", taken.Contains));
        Assert.Equal(@"C:\v\A (Trimmed 3).mp4", TrimRange.GetClipPath(@"C:\v\A.mp4", taken.Contains));
    }
}
