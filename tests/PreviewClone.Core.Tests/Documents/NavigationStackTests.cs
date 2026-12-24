using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.Documents;

public sealed class NavigationStackTests
{
    [Fact]
    public void Empty_HasNoCurrentAndCannotNavigate()
    {
        var stack = new NavigationStack<int>();

        Assert.False(stack.HasCurrent);
        Assert.Equal(0, stack.Current);
        Assert.Equal(-1, stack.CurrentIndex);
        Assert.False(stack.CanGoBack);
        Assert.False(stack.CanGoForward);
        Assert.Equal(0, stack.BackCount);
        Assert.Equal(0, stack.ForwardCount);
        Assert.Equal(NavigationStack<int>.DefaultCapacity, stack.Capacity);
    }

    [Fact]
    public void Push_MakesItemCurrent()
    {
        var stack = new NavigationStack<string>();

        stack.Push("p1");
        stack.Push("p5");

        Assert.Equal("p5", stack.Current);
        Assert.True(stack.CanGoBack);
        Assert.False(stack.CanGoForward);
        Assert.Equal(2, stack.Count);
    }

    [Fact]
    public void BackAndForward_WalkTheHistory()
    {
        var stack = new NavigationStack<int>();
        stack.Push(1);
        stack.Push(2);
        stack.Push(3);

        Assert.Equal(2, stack.GoBack());
        Assert.Equal(1, stack.GoBack());
        Assert.False(stack.CanGoBack);
        Assert.Equal(2, stack.ForwardCount);
        Assert.Equal(2, stack.GoForward());
        Assert.Equal(2, stack.Current);
        Assert.Equal(1, stack.BackCount);
        Assert.Equal(1, stack.ForwardCount);
    }

    [Fact]
    public void PushAfterGoingBack_TruncatesForwardHistory()
    {
        var stack = new NavigationStack<int>();
        stack.Push(1);
        stack.Push(2);
        stack.Push(3);
        stack.GoBack();
        stack.GoBack();

        stack.Push(9);

        Assert.Equal([1, 9], stack.Entries);
        Assert.False(stack.CanGoForward);
        Assert.Equal(9, stack.Current);
    }

    [Fact]
    public void Capacity_DropsOldestEntries()
    {
        var stack = new NavigationStack<int>(capacity: 3);
        for (var i = 1; i <= 5; i++)
        {
            stack.Push(i);
        }

        Assert.Equal([3, 4, 5], stack.Entries);
        Assert.Equal(5, stack.Current);
        Assert.Equal(2, stack.BackCount);
    }

    [Fact]
    public void NavigatingPastTheEnds_ThrowsOrReturnsFalse()
    {
        var stack = new NavigationStack<int>();
        stack.Push(1);

        Assert.Throws<InvalidOperationException>(() => stack.GoBack());
        Assert.Throws<InvalidOperationException>(() => stack.GoForward());
        Assert.False(stack.TryGoBack(out _));
        Assert.False(stack.TryGoForward(out _));
        Assert.Equal(1, stack.Current);
    }

    [Fact]
    public void TryGoBack_ReturnsItem()
    {
        var stack = new NavigationStack<string>();
        stack.Push("a");
        stack.Push("b");

        Assert.True(stack.TryGoBack(out var item));
        Assert.Equal("a", item);
        Assert.True(stack.TryGoForward(out item));
        Assert.Equal("b", item);
    }

    [Fact]
    public void ReplaceCurrent_ReplacesOrPushesWhenEmpty()
    {
        var stack = new NavigationStack<int>();
        stack.ReplaceCurrent(4);
        Assert.Equal([4], stack.Entries);

        stack.Push(5);
        stack.GoBack();
        stack.ReplaceCurrent(7);

        Assert.Equal([7, 5], stack.Entries);
        Assert.True(stack.CanGoForward);
    }

    [Fact]
    public void Clear_ResetsAndRaisesChangedOnlyWhenNotEmpty()
    {
        var stack = new NavigationStack<int>();
        var raised = 0;
        stack.Changed += (_, _) => raised++;
        stack.Clear();
        Assert.Equal(0, raised);

        stack.Push(1);
        stack.Push(2);
        stack.GoBack();
        stack.Clear();

        Assert.Equal(4, raised);
        Assert.False(stack.HasCurrent);
        Assert.Empty(stack.Entries);
    }

    [Fact]
    public void Capacity_BelowOneThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NavigationStack<int>(0));
    }

    [Fact]
    public void PdfViewState_HasNavigationHistoryOfDestinations()
    {
        var view = new PdfViewState();
        view.NavigationHistory.Push(new PdfDestination(0));
        view.NavigationHistory.Push(new PdfDestination(12, new(72, 700), 1.5));

        Assert.Equal(new PdfDestination(0), view.NavigationHistory.GoBack());
    }
}
