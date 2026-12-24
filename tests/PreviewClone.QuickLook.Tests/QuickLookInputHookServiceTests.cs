using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Input;
using static PreviewClone.Core.QuickLook.QuickLookModifiers;
using static PreviewClone.Core.QuickLook.QuickLookPresentation;

namespace PreviewClone.QuickLook.Tests;

/// <summary>The keys go straight to the code behind the hook: these tests press no real key and set no hook.</summary>
public sealed class QuickLookInputHookServiceTests : IDisposable
{
    private const uint Space = 0x20, Y = 0x59, Escape = 0x1B, M = 0x4D, Enter = 0x0D, O = 0x4F, Plus = 0xBB, Zero = 0x30;
    private readonly FakeWindow _window = new();
    private readonly FakeGuard _guard = new();
    private readonly List<QuickLookPresentation> _triggers = [];
    private readonly List<QuickLookWindowKey> _keys = [];
    private readonly QuickLookInputHookService _hook;
    private QuickLookState _state = new(Closed);
    private int _masks;
    private TimeSpan _now = TimeSpan.FromMinutes(1);

    public QuickLookInputHookServiceTests()
    {
        _hook = new QuickLookInputHookService(_window, _guard, () => _state, NullLogger.Instance, () => _masks++);
        _hook.Triggered += (_, t) =>
        {
            _triggers.Add(t.Presentation);
            _state = new(t.Presentation) { Target = t.Target };
        };
        _hook.WindowKeyPressed += (_, key) => _keys.Add(key);
    }

    public void Dispose() => _hook.Dispose();

    [Fact]
    public void Space_OpensAndCloses_AndTheProgramNeverSeesIt()
    {
        Assert.True(Press(Space));
        Assert.True(Press(Space));
        Assert.Equal([Windowed, Closed], _triggers);
        Assert.Equal(0, _masks);
    }

    [Fact]
    public void AHeldKey_TriggersOnce()
    {
        Assert.True(Down(Space));
        Assert.True(Down(Space));
        Assert.True(Down(Space));
        Assert.True(Up(Space));
        Assert.Equal([Windowed], _triggers);
        Assert.False(Up(Space)); // a release that belongs to no taken key passes
    }

    [Fact]
    public void AltSpace_OpensFullScreen_AndKeepsTheMenuClosed()
    {
        Assert.True(Press(Space, Alt));
        Assert.Equal([FullScreen], _triggers);
        Assert.Equal(1, _masks);
        Assert.True(Press(Y, Control | Alt));
        Assert.Equal([FullScreen, Closed], _triggers);
    }

    [Theory]
    [InlineData(TargetKind.None, false)] // a browser, a game, this App
    [InlineData(TargetKind.None, true)]
    [InlineData(TargetKind.Explorer, false)] // the address bar, the search box or a rename box
    [InlineData(TargetKind.FileDialog, false)] // the file name box
    public void OutsideAListOfFiles_EveryKeyPasses(TargetKind kind, bool isList)
    {
        _window.Target = new ForegroundTarget(1, kind, isList, 1);

        Assert.False(Press(Space));
        Assert.False(Press(Space, Alt));
        Assert.False(Press(Y, Control));
        Assert.Empty(_triggers);
        Assert.Equal(0, _guard.Questions);
    }

    [Fact]
    public void ATextFieldNamedByUiAutomation_KeepsItsSpace()
    {
        _guard.Answer = FocusedElement.TextField;

        Assert.False(Press(Space));
        Assert.False(Press(Y, Control));
        Assert.Empty(_triggers);
        Assert.Equal(2, _guard.Questions);
    }

    [Fact]
    public void WithoutAnAnswerInTime_TheFocusOfWindowsCounts()
    {
        _guard.Answer = FocusedElement.Unknown;
        Assert.True(Press(Space));
        Assert.Equal([Windowed], _triggers);
    }

    [Fact]
    public void Escape_ClosesWithoutAskingUiAutomation_AndOtherwisePasses()
    {
        Assert.False(Press(Escape));
        _state = new(FullScreen);
        Assert.True(Press(Escape));
        Assert.Equal([Closed], _triggers);
        Assert.Equal(0, _guard.Questions);
    }

    [Fact]
    public void WhileEditing_AllKeysPass()
    {
        _state = new(Windowed, IsEditing: true);
        Assert.False(Press(Space));
        Assert.False(Press(Escape));
        Assert.Empty(_triggers);
    }

    [Fact]
    public void ANameWithASpaceTypedToFindAFile_IsNotBroken()
    {
        Assert.False(Press(M));
        _now += TimeSpan.FromMilliseconds(300);
        Assert.False(Press(Space));
        _now += TimeSpan.FromMilliseconds(600);
        Assert.False(Press(Space)); // still the same name
        _now += TimeSpan.FromSeconds(1);
        Assert.True(Press(Space));
        Assert.Equal([Windowed], _triggers);
    }

    [Fact]
    public void ShortcutsWithALetter_AreNotTyping()
    {
        Assert.False(Press(M, Control));
        Assert.True(Press(Space));
    }

    [Fact]
    public void AKeyThatPassed_StaysPassedWhileItIsHeld()
    {
        // Space closes the Quick Look window, which had the keyboard. Its repeats then arrive in Explorer.
        _window.Target = default;
        Assert.False(Down(Space));
        _window.Target = new ForegroundTarget(1, TargetKind.Explorer, true, 1);
        for (var i = 0; i < 40; i++)
        {
            _now += TimeSpan.FromMilliseconds(i == 0 ? 1000 : 33);
            Assert.False(Down(Space));
        }

        Assert.False(Up(Space));
        Assert.True(Press(Space));
        Assert.Equal([Windowed], _triggers);
    }

    [Fact]
    public void ARelease_ThatTheHookDidNotSee_CostsNoFurtherSpace()
    {
        Assert.True(Down(Space)); // and then the PC is locked
        _now += TimeSpan.FromSeconds(30);
        _window.Target = default;
        Assert.False(Press(Space));
    }

    [Fact]
    public void WithoutASelection_TheKeysBelongToExplorer_ButAnOpenWindowCloses()
    {
        _guard.Answer = FocusedElement.ListWithoutSelection;
        Assert.False(Press(Space));
        Assert.False(Press(Space, Alt));
        Assert.False(Press(Y, Control));
        Assert.Empty(_triggers);
        Assert.Equal(0, _masks);

        _state = new(Windowed) { Target = _window.Target };
        _now += TimeSpan.FromSeconds(2);
        Assert.True(Press(Space));
        Assert.Equal([Closed], _triggers);
    }

    [Fact]
    public void InAnotherWindow_TheKeysOpenWhatIsSelectedThere()
    {
        Assert.True(Press(Space));
        _window.Target = new ForegroundTarget(2, TargetKind.FileDialog, true, 9);
        Assert.False(Press(Escape)); // cancels the dialog
        Assert.True(Press(Space));
        Assert.True(Press(Space));
        Assert.Equal([Windowed, Windowed, Closed], _triggers);
    }

    [Fact]
    public void TheDesktop_IsOneListInSeveralWindows()
    {
        _window.Target = new ForegroundTarget(5, TargetKind.Desktop, true, 1);
        Assert.True(Press(Space));
        _window.Target = new ForegroundTarget(6, TargetKind.Desktop, true, 1);
        Assert.True(Press(Escape));
        Assert.Equal([Windowed, Closed], _triggers);
    }

    [Fact]
    public void KeysOfTheOpenWindow_AreTakenFromItsOwnList()
    {
        Assert.False(Press(Enter));
        Assert.False(Press(O, Control));
        Assert.Equal(0, _window.Questions);

        Assert.True(Press(Space));
        Assert.True(Press(Enter));
        Assert.True(Press(O, Control));
        Assert.True(Press(Zero, Control));
        Assert.False(Press(O));
        Assert.False(Press(Enter, Control)); // one file has no index sheet
        Assert.Equal([new(Enter, None), new(O, Control), new(Zero, Control)], _keys);

        _state = _state with { HasSeveral = true, IsFolder = true };
        Assert.True(Press(Enter, Control));
        Assert.False(Press(Enter)); // Explorer goes into the folder
        _state = _state with { IsFolder = false };
        _guard.Answer = FocusedElement.TextField;
        Assert.False(Press(Enter)); // ends the new name of a file
        _guard.Answer = FocusedElement.Other;
        _window.Target = new ForegroundTarget(2, TargetKind.Explorer, true, 1);
        Assert.False(Press(Enter));
        _window.Target = new ForegroundTarget(1, TargetKind.Explorer, true, 1);
        _state = _state with { IsEditing = true };
        Assert.False(Press(Enter));
    }

    [Fact]
    public void ZoomKeys_RepeatWhileTheyAreHeld_AndEnterDoesNot()
    {
        Assert.True(Press(Space));
        Assert.True(Down(Plus, Control));
        Assert.True(Down(Plus, Control));
        Assert.True(Up(Plus));
        Assert.Equal(2, _keys.Count);
        Assert.True(Down(Enter));
        Assert.True(Down(Enter));
        Assert.Equal(3, _keys.Count);
    }

    [Fact]
    public void UnrelatedKeys_AskNobody()
    {
        for (uint key = 1; key < 255; key++)
        {
            if (key is not (Space or Y or Escape))
            {
                Assert.False(Press(key));
            }
        }

        Assert.Equal(0, _window.Questions);
        Assert.Equal(0, _guard.Questions);
    }

    [Theory]
    [InlineData("CabinetWClass", TargetKind.Explorer)]
    [InlineData("ExploreWClass", TargetKind.Explorer)]
    [InlineData("Progman", TargetKind.Desktop)]
    [InlineData("WorkerW", TargetKind.Desktop)]
    [InlineData("#32770", TargetKind.FileDialog)]
    [InlineData("Chrome_WidgetWin_1", TargetKind.None)]
    [InlineData("WinUIDesktopWin32WindowClass", TargetKind.None)]
    [InlineData("", TargetKind.None)]
    public void Windows_AreToldApartByTheirClass(string name, TargetKind kind) => Assert.Equal(kind, ForegroundInspector.GetKind(name));

    [Fact]
    public void TheHook_IsSetAndRemoved()
    {
        // Sets the real hook for a moment. It has no window to work with, so every key passes.
        _window.Target = default;
        _hook.Start();
        Assert.True(_hook.IsRunning);
        _hook.Start();
        _hook.Stop();
        Assert.False(_hook.IsRunning);
        _hook.Stop();
        _hook.Start();
        Assert.True(_hook.IsRunning);
    }

    private bool Press(uint key, QuickLookModifiers modifiers = None)
    {
        var taken = Down(key, modifiers);
        Assert.Equal(taken, Up(key));
        return taken;
    }

    private bool Down(uint key, QuickLookModifiers modifiers = None) => _hook.ProcessKey(key, true, modifiers, _now);

    private bool Up(uint key) => _hook.ProcessKey(key, false, None, _now);

    private sealed class FakeWindow : IForegroundInspector
    {
        public ForegroundTarget Target { get; set; } = new(1, TargetKind.Explorer, true, 1);

        public int Questions { get; private set; }

        public ForegroundTarget Inspect()
        {
            Questions++;
            return Target;
        }
    }

    private sealed class FakeGuard : ITypingGuard
    {
        public FocusedElement Answer { get; set; } = FocusedElement.Other;

        public int Questions { get; private set; }

        public FocusedElement GetFocused(TimeSpan limit)
        {
            Questions++;
            return Answer;
        }
    }
}
