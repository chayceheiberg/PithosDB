# Usage Guide

A tour of the PithosDB API. For the options referenced here, see [Configuration](configuration.md). For how it works internally, see [Architecture](architecture.md).

All public operations are thread-safe.

PithosDB keeps its own copy of every key and value. You can reuse or change an array as soon as the call you passed it to returns, even if you have not awaited an async write yet. Arrays returned by reads are yours to change too.

---

## Opening a Database

```csharp
using PithosDB.Core;

using var db = new PithosDb("path/to/data-directory");
```

The directory is created if it does not exist. On open, any unflushed write-ahead log entries are replayed and existing SSTable files are recovered.

## In-Memory Mode

For testing or ephemeral workloads. No files are written to disk and the API is identical.

```csharp
using var db = PithosDb.OpenInMemory();
```

## Writing

```csharp
byte[] key   = Encoding.UTF8.GetBytes("hello");
byte[] value = Encoding.UTF8.GetBytes("world");

db.Put(key, value);
```

## Reading

```csharp
if (db.TryGet(key, out byte[]? value))
    Console.WriteLine(Encoding.UTF8.GetString(value!));
```

## Deleting

```csharp
db.Delete(key);
```

The delete takes effect immediately. The space is reclaimed later by background compaction.

## Atomic Write Batches

```csharp
var batch = new WriteBatch()
    .Put(Encoding.UTF8.GetBytes("user:1"), Encoding.UTF8.GetBytes("alice"))
    .Put(Encoding.UTF8.GetBytes("user:2"), Encoding.UTF8.GetBytes("bob"))
    .Delete(Encoding.UTF8.GetBytes("user:0"));

db.Write(batch);
```

Either every operation in the batch survives a crash, or none do.

## Range Scanning

Keys are stored in byte order, so scans return sorted results.

```csharp
// Bounded scan
foreach (var (key, value) in db.Scan(from: Encoding.UTF8.GetBytes("b"),
                                      to:   Encoding.UTF8.GetBytes("d")))
{
    Console.WriteLine($"{Encoding.UTF8.GetString(key)} = {Encoding.UTF8.GetString(value)}");
}

// Full scan
foreach (var (key, value) in db.Scan()) { ... }
```

## TTL (Time-To-Live)

```csharp
using var db = new PithosDb("path/to/data-directory", new PithosOptions { EnableTtl = true });

db.Put(key, value, TimeSpan.FromSeconds(30));

// TTL works in write batches too
var batch = new WriteBatch()
    .Put(sessionKey, sessionData, TimeSpan.FromHours(1))
    .Put(cacheKey,   cachedValue, TimeSpan.FromMinutes(5));
db.Write(batch);
```

Expired entries are invisible to reads immediately and are removed from disk during compaction.

> `EnableTtl` must be set consistently on every open of the same database. Toggling it on an existing database corrupts reads.

## Compaction Filter

Drop entries during compaction with your own rule:

```csharp
public sealed class PrefixFilter : ICompactionFilter
{
    public bool ShouldKeep(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        => !key.StartsWith("tmp:"u8);
}

using var db = new PithosDb("path/to/data-directory", new PithosOptions
{
    CompactionFilter = new PrefixFilter(),
});
```

Filtered entries are hidden at read time and physically removed on the next compaction.

## Async API

Every operation has an async counterpart that frees the caller's thread during disk I/O:

```csharp
await db.PutAsync(key, value);
byte[]? value = await db.GetAsync(key);   // null = not found / deleted / expired
await db.DeleteAsync(key);
await db.WriteAsync(batch);

await foreach (var (key, value) in db.ScanAsync(from: start, to: end))
    Console.WriteLine(Encoding.UTF8.GetString(key));
```

Writes started without awaiting each one share log flushes, which is much faster in `Fsync` mode. They are applied in the order you called them:

```csharp
var writes = items.Select(item => db.PutAsync(item.Key, item.Value)).ToList();
await Task.WhenAll(writes);   // every write is committed once this completes
```

Await in chunks if you have a lot of items, since queued writes are held in memory.
