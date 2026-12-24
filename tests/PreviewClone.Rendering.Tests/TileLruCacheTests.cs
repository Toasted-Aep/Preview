using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering.Tests;

public sealed class TileLruCacheTests
{
    private static TileKey Key(int column) => new(Guid.Empty, 0, 0, column, 0);

    [Fact]
    public void RemoveSources_RemovesOnlyTheTilesOfThatDocument()
    {
        var (closed, open) = (Guid.NewGuid(), Guid.NewGuid());
        var cache = new TileLruCache<string>(budgetBytes: 1000);
        cache.Add(new TileKey(closed, 0, 0, 0, 0), "closed 1", 100, useStamp: 1);
        cache.Add(new TileKey(open, 0, 0, 0, 0), "open", 50, useStamp: 1);
        cache.Add(new TileKey(closed, 1, 0, 0, 0), "closed 2", 100, useStamp: 2);

        var removed = new List<string>();
        cache.RemoveSources(new HashSet<Guid> { closed, Guid.NewGuid() }, removed);

        Assert.Equal(["closed 1", "closed 2"], removed.Order());
        Assert.Equal((1, 50L), (cache.Count, cache.TotalBytes));
        Assert.True(cache.ContainsKey(new TileKey(open, 0, 0, 0, 0)));
    }

    [Fact]
    public void EvictToBudget_RemovesLeastRecentlyUsedButNeverTilesUsedInTheProtectedFrame()
    {
        var cache = new TileLruCache<string>(budgetBytes: 200);
        cache.Add(Key(0), "a", 100, useStamp: 1);
        cache.Add(Key(1), "b", 100, useStamp: 1);
        Assert.True(cache.TryGet(Key(0), useStamp: 2, out _)); // a becomes most recently used.
        cache.Add(Key(2), "c", 100, useStamp: 2);

        var evicted = new List<string>();
        Assert.Equal(1, cache.EvictToBudget(protectedStamp: 2, evicted));
        Assert.Equal(["b"], evicted);
        Assert.Equal(200, cache.TotalBytes);

        // Everything left was used in frame 2: over budget, but nothing in flight may be evicted.
        cache.BudgetBytes = 50;
        Assert.Equal(0, cache.EvictToBudget(protectedStamp: 2, evicted));
        Assert.Equal(2, cache.EvictToBudget(protectedStamp: 3, evicted));
        Assert.Equal(["b", "a", "c"], evicted);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.TotalBytes);
    }
}
