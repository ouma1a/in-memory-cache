using InMemoryCache;

namespace InMemoryCache.Tests;

public class LruCacheTests
{
    /// <summary>A manually-advanced clock so TTL behaviour is deterministic.</summary>
    private sealed class TestClock
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public Func<DateTimeOffset> Func => () => Now;
        public void Advance(TimeSpan by) => Now += by;
    }

    [Fact]
    public void Set_Then_TryGet_ReturnsValue()
    {
        var cache = new LruCache<string, int>(capacity: 2);
        cache.Set("a", 1);

        Assert.True(cache.TryGet("a", out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void TryGet_Miss_ReturnsFalse()
    {
        var cache = new LruCache<string, int>(2);
        Assert.False(cache.TryGet("missing", out var value));
        Assert.Equal(0, value);
    }

    [Fact]
    public void Set_OverwritesExistingKey_WithoutGrowing()
    {
        var cache = new LruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("a", 2);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("a", out var value));
        Assert.Equal(2, value);
    }

    [Fact]
    public void Eviction_RemovesLeastRecentlyUsed()
    {
        var cache = new LruCache<string, int>(capacity: 2);
        cache.Set("a", 1);
        cache.Set("b", 2);

        // Access "a" so "b" becomes least-recently-used.
        cache.TryGet("a", out _);

        cache.Set("c", 3); // capacity exceeded -> evict "b"

        Assert.True(cache.ContainsKey("a"));
        Assert.False(cache.ContainsKey("b"));
        Assert.True(cache.ContainsKey("c"));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Eviction_OnInsert_EvictsOldestWhenNoReads()
    {
        var cache = new LruCache<int, int>(capacity: 3);
        cache.Set(1, 1);
        cache.Set(2, 2);
        cache.Set(3, 3);
        cache.Set(4, 4); // evict 1

        Assert.False(cache.ContainsKey(1));
        Assert.True(cache.ContainsKey(2));
        Assert.True(cache.ContainsKey(4));
    }

    [Fact]
    public void Set_RefreshesRecency_SoItIsNotEvicted()
    {
        var cache = new LruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("a", 10); // re-set "a" -> now MRU, "b" is LRU
        cache.Set("c", 3);  // evict "b"

        Assert.True(cache.ContainsKey("a"));
        Assert.False(cache.ContainsKey("b"));
    }

    [Fact]
    public void Ttl_ExpiredEntry_IsAMiss()
    {
        var clock = new TestClock();
        var cache = new LruCache<string, int>(2, clock: clock.Func);
        cache.Set("a", 1, ttl: TimeSpan.FromSeconds(10));

        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.True(cache.TryGet("a", out _));

        clock.Advance(TimeSpan.FromSeconds(2)); // total 11s > 10s TTL
        Assert.False(cache.TryGet("a", out _));
    }

    [Fact]
    public void Ttl_DefaultApplied_WhenNoPerItemTtl()
    {
        var clock = new TestClock();
        var cache = new LruCache<string, int>(2, defaultTtl: TimeSpan.FromSeconds(5), clock: clock.Func);
        cache.Set("a", 1);

        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.False(cache.ContainsKey("a"));
    }

    [Fact]
    public void Ttl_PerItemOverridesDefault()
    {
        var clock = new TestClock();
        var cache = new LruCache<string, int>(2, defaultTtl: TimeSpan.FromSeconds(1), clock: clock.Func);
        cache.Set("a", 1, ttl: TimeSpan.FromMinutes(10));

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(cache.ContainsKey("a"));
    }

    [Fact]
    public void RemoveExpired_PurgesOnlyExpired()
    {
        var clock = new TestClock();
        var cache = new LruCache<string, int>(10, clock: clock.Func);
        cache.Set("short", 1, ttl: TimeSpan.FromSeconds(1));
        cache.Set("long", 2, ttl: TimeSpan.FromMinutes(10));
        cache.Set("forever", 3); // no TTL

        clock.Advance(TimeSpan.FromSeconds(2));
        var removed = cache.RemoveExpired();

        Assert.Equal(1, removed);
        Assert.False(cache.ContainsKey("short"));
        Assert.True(cache.ContainsKey("long"));
        Assert.True(cache.ContainsKey("forever"));
    }

    [Fact]
    public void ExpiredEntry_DoesNotCauseUnnecessaryEviction_OnAccess()
    {
        var clock = new TestClock();
        var cache = new LruCache<string, int>(2, clock: clock.Func);
        cache.Set("a", 1, ttl: TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(2));
        cache.TryGet("a", out _); // expired -> removed lazily

        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void GetOrAdd_RunsFactoryOnlyOnMiss()
    {
        var cache = new LruCache<string, int>(2);
        var calls = 0;

        var first = cache.GetOrAdd("a", _ => { calls++; return 42; });
        var second = cache.GetOrAdd("a", _ => { calls++; return 99; });

        Assert.Equal(42, first);
        Assert.Equal(42, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Remove_And_Clear_Work()
    {
        var cache = new LruCache<string, int>(4);
        cache.Set("a", 1);
        cache.Set("b", 2);

        Assert.True(cache.Remove("a"));
        Assert.False(cache.Remove("a"));
        Assert.Equal(1, cache.Count);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.ContainsKey("b"));
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LruCache<string, int>(0));
    }

    [Fact]
    public async Task ConcurrentAccess_StaysWithinCapacity_AndDoesNotCorrupt()
    {
        var cache = new LruCache<int, int>(capacity: 100);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                var key = (t * 5000 + i) % 500;
                cache.Set(key, key);
                cache.TryGet(key, out _);
                cache.GetOrAdd(key + 1000, k => k);
            }
        })));

        // The invariant under any interleaving: never more entries than capacity.
        Assert.True(cache.Count <= cache.Capacity);
    }
}
