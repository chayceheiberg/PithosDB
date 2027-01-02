# Changelog

All notable changes to PithosDB are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added
- `IgnoreMissingFiles` — opens a database that has lost data files, without the data they held
- A checksum over the bloom filter and index of each SSTable. Earlier versions can still read the new files

### Changed
- Opening a database with missing data files now fails with an error that names them, instead of silently continuing without their data

### Fixed
- A damaged bloom filter or index no longer hides keys. Both are rebuilt from the data when the file is opened. Files from earlier versions get a checksum when they are next compacted
- A failed open no longer keeps the database's files locked

---

## [2.2.0] - 2027-01-02

### Added
- `WalRecoveryMode` — what to do on open when a completed write in the write-ahead log is damaged. `FailIfDamaged` (the default) throws an error and leaves the files alone. `SkipDamaged` opens without the damaged writes and keeps the rest

### Changed
- The write-ahead log is now written in 8 KB blocks, so damage to one write no longer hides the ones after it. Logs from earlier versions are converted on open. Version 2.1.1 and earlier refuse to open a database with a log in the new format

### Fixed
- Damage in the middle of the write-ahead log no longer silently discards every write after it
- `WalSyncMode.Periodic` no longer loses writes when the background flush runs at the same time as a write
- After a failed write to the log, such as on a full disk, later writes are no longer lost on the next open

---

## [2.1.1] - 2027-01-01

### Fixed
- Changing an array after passing it to a write, or after getting it from a read, no longer changes the stored data. Changing a key this way could also make other keys unreadable. Writes, and reads of recently written data, are slower because the arrays are now copied, most noticeably with large values
- A `null` key or value is now rejected with `ArgumentNullException` before anything is written

---

## [2.1.0] - 2027-01-01

### Added
- Support for .NET 8 and .NET 9 alongside .NET 10. The `pithosdb` shell still needs .NET 10
- Group commit — concurrent writes share one WAL flush, so `Fsync` throughput grows with the number of writes in flight
- `WalSyncMode.Fsync` — forces every write, new SSTables and the manifest to the drive, so completed writes survive an OS crash or power loss. Off by default

### Changed
- Compaction removes tombstones once no older value can exist for the key
- Reads no longer wait while the WAL is being flushed
- Async writes no longer hold a thread while they wait, and are applied in the order they were called. Cancelling one has no effect once it is queued
- `Dispose` waits for queued writes to commit
- `WalSyncMode.Full` is now `OsBuffer` and `WalSyncMode.None` is now `AppBuffer`, so the names say where a write is when the call returns. The old names still work but are marked obsolete

### Fixed
- A failed manifest write during compaction no longer makes the merged data disappear, or lets the next open delete it
- Expired and filtered entries no longer uncover an older value for the same key once they are compacted away
- Scans running at the same time no longer return wrong results or throw
- Scans and compaction now verify block checksums. Scans used to return corrupt data, and compaction rewrote it with a valid checksum
- Moving, renaming or copying a database folder, or opening it by a different path, no longer deletes its data. Opening a copy no longer uses or deletes the original's files
- Writes made after recovering from a damaged WAL record are no longer lost on the next open
- A crash in the middle of a MemTable flush no longer loses the flushed data
- Some kinds of WAL damage no longer stop the database from opening

---

## [2.0.0] - 2026-12-30

### Changed
- **Breaking:** PithosDB and the `pithosdb` shell now target .NET 10. Projects on .NET 9 or earlier need to upgrade, or stay on 1.6.0

### Fixed
- MemTable size now counts tombstone keys, so delete-heavy workloads trigger flushes instead of growing the MemTable and WAL without bound

---

## [1.6.0] - 2026-06-25

### Added
- `BeginTransaction` — optimistic transactions with snapshot reads, `Commit`, and `Rollback`; `Commit` throws `TransactionConflictException` when a key that was read has since changed
- `GetStats` and `GetStatsAsync` — MemTable, SSTable, block cache, and WAL usage

---

## [1.5.0] - 2026-06-21

### Added
- `ScanPrefix` and `ScanPrefixAsync` — iterate all keys sharing a common byte prefix, with correct handling of 0xFF overflow in prefix upper-bound computation
- `DeleteRange` and `DeleteRangeAsync` — delete all live keys in an inclusive byte range in a single atomic `WriteBatch`
- `ApproximateCount` — fast block-level key count estimate for a range; exact for MemTable entries, one unit per overlapping SSTable block for on-disk entries
- `WalSyncMode` enum with three strategies: `Full` (flush after every write), `Periodic` (background timer flush), and `None` (OS-managed); configurable via `PithosOptions`
- Background compaction thread — SSTable merging now runs on a dedicated background thread, keeping the write path latency low
- `docs/architecture.md` and `docs/storage-format.md`

---

## [1.4.0] - 2026-06-20

### Added
- `CompareAndSwap` and `CompareAndSwapAsync` — atomic read-modify-write with "insert if absent" semantics when `expectedValue` is `null`
- `PutAsync`, `GetAsync`, `DeleteAsync`, `WriteAsync`, `ScanAsync` — full async API via `Task.Run` wrappers; compatible with ASP.NET and other async-first hosts
- `PithosDb.OpenInMemory()` and `PithosOptions.InMemory` — in-memory mode with no WAL, no SSTable flushes, and no disk I/O; useful for testing and ephemeral workloads
- `pithosdb` dotnet global tool — install and run the interactive shell from anywhere with `dotnet tool install`
- GitHub Actions CI/CD pipeline with build, test, and code coverage steps
- Codecov integration with README coverage badge

### Fixed
- `CompactIfNeeded` loop now correctly drains all pending compaction levels in a single pass

---

## [1.3.0] - 2026-06-20

### Added
- Per-entry TTL support (`PithosOptions.EnableTtl`) — expired entries are hidden at read time and physically removed during compaction
- `Put(key, value, TimeSpan ttl)` and TTL-aware `WriteBatch` entries
- `ICompactionFilter` — pluggable callback invoked at read time and during compaction to filter out entries by key or value
- `ValueCodec` — internal encoding layer that prepends a flag byte and optional 8-byte expiry timestamp to stored values
- Interactive shell with `scan`, `get`, `put`, `delete`, and `exit` commands; ASCII jar banner on startup
- `Manifest` file for durable SSTable level tracking across restarts
- `Scan(from, to)` range iteration on `PithosDb`

---

## [1.2.0] - 2026-06-19

### Added
- LZ4 block compression for SSTables (`PithosOptions.Compression = CompressionKind.Lz4`); blocks are transparently decompressed on read
- S3-FIFO block cache (`PithosOptions.BlockCacheKind = BlockCacheKind.S3Fifo`) — scan-resistant eviction policy based on the SOSP 2023 paper
- CRC32 checksums on individual WAL `Put` and `Delete` records, in addition to the existing batch-level checksum; partial-write truncation stops replay at the first corrupt record

### Changed
- `BlockCache` renamed to `LruBlockCache` to reflect that a second policy now exists

---

## [1.1.0] - 2026-06-19

### Added
- `WriteBatch` — group multiple puts and deletes into a single atomic operation; the entire batch is written to the WAL as one CRC32-guarded record before any MemTable mutation occurs
- CRC32 block checksums in SSTable data blocks; a checksum mismatch on read throws `InvalidDataException`

---

## [1.0.0] - 2026-06-19

### Added
- NuGet packaging with metadata, LICENSE, and `nupkg` output
- `PithosOptions` — runtime configuration for MemTable flush threshold, bloom filter false-positive rate, level count, level-size multiplier, block cache size and kind, compression, TTL, and compaction filter
- `ReaderWriterLockSlim` for thread safety — concurrent reads proceed in parallel while writes take an exclusive lock
- LRU block cache (`LruBlockCache`) — SSTable blocks are kept in memory after the first read to avoid repeated disk I/O on hot data
- `SSTableReader` instance cache — file handles are kept open and reused across lookups, eliminating per-read `open`/`close` overhead
- `RandomAccess`-based positional block reads — thread-safe I/O without advancing a shared stream position
- BenchmarkDotNet performance suite
- XML documentation on all public types and members
- Unit tests for `MemTable`, `BloomFilter`, `SSTableReader`, and `PithosDb` (31 tests)

### Fixed
- Tombstone reads, SSTable recovery, bloom filter integration, and compaction merge correctness

---

## [0.1.0] - 2026-06-19

### Added
- Initial LSM-tree storage engine: `MemTable` (sorted skip-list), `WriteAheadLog`, `SSTableWriter`, `SSTableReader`, `BloomFilter`, and leveled compaction via `LeveledCompactor`
- `Put`, `TryGet`, and `Delete` on `PithosDb`
- WAL replay for crash recovery
- SSTable sparse index and bloom filter loaded into memory on open
