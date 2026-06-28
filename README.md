# In-Memory Cache

[![CI](https://github.com/ouma1a/in-memory-cache/actions/workflows/ci.yml/badge.svg)](https://github.com/ouma1a/in-memory-cache/actions/workflows/ci.yml)

A thread-safe, fixed-capacity in-memory cache for **.NET 8** with **LRU eviction** and **TTL expiry** —
benchmarked with BenchmarkDotNet and fully unit-tested.

## Features
- **O(1) get and set** — a `Dictionary` for lookup plus an intrusive doubly-linked list for recency.
- **LRU eviction** — when full, inserting a new key evicts the least-recently-used entry.
- **TTL expiry** — a default TTL and/or a per-item TTL; expired entries are a miss and are removed
  lazily on access, with `RemoveExpired()` for proactive purging.
- **Thread-safe** — all operations are safe under concurrent access.
- **Testable clock** — the time source is injectable, so TTL behaviour is tested deterministically
  (no `Thread.Sleep`).

## Usage

```csharp
using InMemoryCache;

// Capacity 1000, default TTL of 5 minutes.
var cache = new LruCache<string, User>(capacity: 1000, defaultTtl: TimeSpan.FromMinutes(5));

cache.Set("u:42", user);                                   // uses the default TTL
cache.Set("u:7", vip, ttl: TimeSpan.FromHours(1));         // per-item TTL override

if (cache.TryGet("u:42", out var u))
    Use(u);

// Compute-on-miss; the factory runs only when the key is absent.
var loaded = cache.GetOrAdd("u:99", key => Database.LoadUser(key));

cache.Remove("u:7");
var purged = cache.RemoveExpired();
```

## API

| Member | Description |
|--------|-------------|
| `Set(key, value, ttl?)`         | Add/update an entry; marks it most-recently-used; evicts LRU if full |
| `TryGet(key, out value)`        | Read a live entry (refreshes recency); expired → miss |
| `GetOrAdd(key, factory, ttl?)`  | Return cached value, or create, cache, and return it |
| `Remove(key)` / `Clear()`       | Remove one / all entries |
| `ContainsKey(key)`              | Live-entry check without touching recency |
| `RemoveExpired()`               | Purge expired entries, returns count removed |
| `Count` / `Capacity`            | Current size / maximum size |

## Design notes
- **Why a single lock?** It keeps every operation atomic and the invariants obvious (`Count` never
  exceeds `Capacity` under any interleaving — covered by a concurrency stress test). A sharded /
  striped-lock variant would scale further under heavy contention; this implementation favours
  correctness and clarity.
- **Lazy expiry.** Expired entries are removed when accessed or via `RemoveExpired()`, avoiding a
  background timer and the disposal/lifecycle complexity it brings.

## Tests

```bash
dotnet test
```

Covers LRU eviction order, recency refresh on read and re-set, default vs. per-item TTL, lazy
expiry, `RemoveExpired`, `GetOrAdd` factory semantics, and a 16-thread concurrency stress test
asserting the capacity invariant.

## Benchmarks

```bash
dotnet run -c Release --project benchmarks/InMemoryCache.Benchmarks
```

`CacheBenchmarks` measures `TryGet` hits, `Set` with eviction, and `GetOrAdd` (with `[MemoryDiagnoser]`
for allocations).

## Tech
.NET 8 · `System.Collections.Generic` · BenchmarkDotNet · xUnit
