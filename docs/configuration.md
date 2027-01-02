# Configuration

Pass a `PithosOptions` when opening a database. Every option has a default, so you only set what you need.

```csharp
using var db = new PithosDb("path/to/data-directory", new PithosOptions
{
    MemTableSizeThreshold        = 8 * 1024 * 1024,
    BloomFilterFalsePositiveRate = 0.001,
    BlockCacheSizeBytes          = 32 * 1024 * 1024,
    BlockCacheKind               = BlockCacheKind.S3Fifo,
    Compression                  = CompressionKind.Lz4,
});
```

| Option | Default | Description |
|---|---|---|
| `MemTableSizeThreshold` | 4 MB | Raw data bytes buffered in memory before flushing to disk |
| `BloomFilterFalsePositiveRate` | 1% | Lower = fewer wasted disk reads, larger filters |
| `LevelCount` | 7 | Total number of compaction levels |
| `LevelZeroFileCountLimit` | 10 | L0 file count that triggers compaction |
| `LevelSizeMultiplier` | 10 | File-count limit multiplier per level |
| `BlockCacheSizeBytes` | 8 MB | Max bytes for the shared block cache; set to 0 to disable |
| `BlockCacheKind` | `Lru` | Eviction policy: `Lru` or `S3Fifo` |
| `Compression` | `None` | Block compression: `None` or `Lz4` |
| `EnableTtl` | `false` | Per-entry TTL. Must be set consistently on every open |
| `CompactionFilter` | `null` | Optional `ICompactionFilter` applied at read time and during compaction |
| `WalSyncMode` | `OsBuffer` | How far a write gets before the call returns: `Fsync`, `OsBuffer`, `Periodic` or `AppBuffer`. See [durability](architecture.md#write-ahead-log-wal--corewriteaheadlogcs) |
| `WalSyncIntervalMs` | 200 | Flush interval when `WalSyncMode` is `Periodic` |
| `WalRecoveryMode` | `FailIfDamaged` | What to do on open when a completed write in the log is damaged: `FailIfDamaged` throws an error, `SkipDamaged` opens without the damaged writes |
| `IgnoreMissingFiles` | `false` | Open the database even if data files are missing, and permanently give up on what they held |
| `InMemory` | `false` | Store everything in memory; no files written to disk |

## Choosing values

- **Write-heavy workloads:** raise `MemTableSizeThreshold` so flushes and compactions happen less often. The cost is more memory and a longer log replay after a crash.
- **Surviving power loss:** set `WalSyncMode` to `Fsync`. Every write then waits for the drive. Concurrent writes share fsyncs automatically, whether they come from several threads or from async calls you haven't awaited yet. Otherwise use a `WriteBatch`, which needs only one fsync.
- **Read-heavy workloads:** raise `BlockCacheSizeBytes`. Use `S3Fifo` if reads include large scans or a few very hot keys, since scans then don't push hot blocks out of the cache.
- **Disk space:** enable `Lz4` compression. In the [benchmarks](benchmarks.md) it adds about 3% to uncached read latency.
- **Many missing-key lookups:** lower `BloomFilterFalsePositiveRate` so fewer lookups touch disk.

How these options map to internals is covered in [Architecture](architecture.md).
