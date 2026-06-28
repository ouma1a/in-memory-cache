namespace InMemoryCache;

/// <summary>
/// A thread-safe, fixed-capacity in-memory cache with <b>LRU eviction</b> and optional
/// <b>TTL expiry</b>.
///
/// <para>Both reads and writes are O(1): a <see cref="Dictionary{TKey,TValue}"/> gives key lookup
/// and an intrusive <see cref="LinkedList{T}"/> tracks recency (most-recently-used at the front,
/// the eviction victim at the back). When the cache is full, inserting a new key evicts the
/// least-recently-used entry.</para>
///
/// <para>Expiry is lazy: an expired entry is treated as a miss and removed on the next access.
/// Call <see cref="RemoveExpired"/> to purge proactively. All operations are guarded by a single
/// lock, which keeps the implementation simple and correct under concurrency.</para>
/// </summary>
/// <typeparam name="TKey">Key type; compared with the default equality comparer.</typeparam>
/// <typeparam name="TValue">Cached value type.</typeparam>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private sealed class Entry
    {
        public required TKey Key { get; init; }
        public required TValue Value { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    private readonly int _capacity;
    private readonly TimeSpan? _defaultTtl;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _recency = new(); // First = MRU, Last = LRU
    private readonly object _gate = new();

    /// <param name="capacity">Maximum number of live entries before LRU eviction kicks in.</param>
    /// <param name="defaultTtl">Default time-to-live applied when an item is added without an explicit TTL. Null = no expiry.</param>
    /// <param name="clock">Time source; inject for deterministic tests. Defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public LruCache(int capacity, TimeSpan? defaultTtl = null, Func<DateTimeOffset>? clock = null)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");

        _capacity = capacity;
        _defaultTtl = defaultTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity);
    }

    /// <summary>Maximum number of entries the cache will hold.</summary>
    public int Capacity => _capacity;

    /// <summary>Current number of entries (may include expired entries not yet purged).</summary>
    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    /// <summary>Adds or updates an entry, marking it most-recently-used. Evicts the LRU entry if full.</summary>
    public void Set(TKey key, TValue value, TimeSpan? ttl = null)
    {
        lock (_gate)
            SetLocked(key, value, ttl);
    }

    /// <summary>
    /// Tries to read a live entry. On a hit the entry becomes most-recently-used; an expired
    /// entry is removed and reported as a miss.
    /// </summary>
    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (IsExpired(node.Value))
                {
                    RemoveNode(node);
                }
                else
                {
                    _recency.Remove(node);
                    _recency.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }
    }

    /// <summary>Returns the cached value, or creates it with <paramref name="factory"/>, caches it, and returns it.</summary>
    /// <remarks>
    /// The factory runs outside the lock to avoid blocking other callers (and re-entrancy deadlocks).
    /// Under a race two threads may both invoke the factory, but all callers observe the single value
    /// that wins insertion.
    /// </remarks>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (TryGet(key, out var existing))
            return existing;

        var created = factory(key);

        lock (_gate)
        {
            // Another thread may have inserted a live value while the factory ran.
            if (_map.TryGetValue(key, out var node) && !IsExpired(node.Value))
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
                return node.Value.Value;
            }

            SetLocked(key, created, ttl);
            return created;
        }
    }

    /// <summary>Removes an entry. Returns true if it existed.</summary>
    public bool Remove(TKey key)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
                return false;
            RemoveNode(node);
            return true;
        }
    }

    /// <summary>True if a live (non-expired) entry exists for the key. Does not change recency.</summary>
    public bool ContainsKey(TKey key)
    {
        lock (_gate)
            return _map.TryGetValue(key, out var node) && !IsExpired(node.Value);
    }

    /// <summary>Removes all expired entries. Returns the number removed.</summary>
    public int RemoveExpired()
    {
        lock (_gate)
        {
            var removed = 0;
            var node = _recency.First;
            while (node is not null)
            {
                var next = node.Next;
                if (IsExpired(node.Value))
                {
                    RemoveNode(node);
                    removed++;
                }
                node = next;
            }
            return removed;
        }
    }

    /// <summary>Empties the cache.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _recency.Clear();
        }
    }

    private void SetLocked(TKey key, TValue value, TimeSpan? ttl)
    {
        var expiresAt = ResolveExpiry(ttl);

        if (_map.TryGetValue(key, out var existing))
        {
            existing.Value.Value = value;
            existing.Value.ExpiresAt = expiresAt;
            _recency.Remove(existing);
            _recency.AddFirst(existing);
            return;
        }

        if (_map.Count >= _capacity)
            EvictLeastRecentlyUsed();

        var node = new LinkedListNode<Entry>(new Entry { Key = key, Value = value, ExpiresAt = expiresAt });
        _recency.AddFirst(node);
        _map[key] = node;
    }

    private DateTimeOffset? ResolveExpiry(TimeSpan? ttl)
    {
        var effective = ttl ?? _defaultTtl;
        return effective.HasValue ? _clock() + effective.Value : null;
    }

    private bool IsExpired(Entry entry) =>
        entry.ExpiresAt.HasValue && _clock() >= entry.ExpiresAt.Value;

    private void EvictLeastRecentlyUsed()
    {
        var lru = _recency.Last;
        if (lru is not null)
            RemoveNode(lru);
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        _recency.Remove(node);
        _map.Remove(node.Value.Key);
    }
}
