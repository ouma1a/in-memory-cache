using BenchmarkDotNet.Attributes;

namespace InMemoryCache.Benchmarks;

/// <summary>
/// Micro-benchmarks for <see cref="LruCache{TKey,TValue}"/>. Run with:
/// <c>dotnet run -c Release --project benchmarks/InMemoryCache.Benchmarks</c>
/// </summary>
[MemoryDiagnoser]
public class CacheBenchmarks
{
    private const int Capacity = 10_000;

    [Params(100_000)]
    public int Operations { get; set; }

    private LruCache<int, int> _full = null!;
    private int[] _keys = null!;

    [GlobalSetup]
    public void Setup()
    {
        _full = new LruCache<int, int>(Capacity);
        for (var i = 0; i < Capacity; i++)
            _full.Set(i, i);

        // Keys that mostly hit the warm cache.
        _keys = new int[Operations];
        var rng = new Random(42);
        for (var i = 0; i < Operations; i++)
            _keys[i] = rng.Next(Capacity);
    }

    [Benchmark]
    public long TryGet_Hits()
    {
        long sum = 0;
        foreach (var key in _keys)
            if (_full.TryGet(key, out var v))
                sum += v;
        return sum;
    }

    [Benchmark]
    public void Set_WithEviction()
    {
        var cache = new LruCache<int, int>(Capacity);
        for (var i = 0; i < Operations; i++)
            cache.Set(i, i); // i >= Capacity triggers LRU eviction
    }

    [Benchmark]
    public long GetOrAdd_Mixed()
    {
        long sum = 0;
        foreach (var key in _keys)
            sum += _full.GetOrAdd(key, k => k);
        return sum;
    }
}
