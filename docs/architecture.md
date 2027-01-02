# Architecture

PithosDB is an embedded key-value store built on an [LSM-tree](https://en.wikipedia.org/wiki/Log-structured_merge-tree) (Log-Structured Merge-Tree). The core idea of an LSM-tree is to convert random writes into sequential I/O: every write lands in an in-memory buffer and an append-only log, then is periodically flushed to disk as an immutable sorted file. This makes writes very fast (append-only) at the cost of reads requiring a search across multiple layers.

---

## Data Flow

### Write path

![Write path: a write is logged to the WAL, buffered in the MemTable, flushed to an L0 SSTable and compacted into deeper levels](images/write-path.svg)

### Read path

![Read path: a lookup checks the MemTable, then L0 SSTables, then deeper levels; inside each file the bloom filter, sparse index and one data block are consulted](images/read-path.svg)

### Scan path

![Scan path: the MemTable and every SSTable level are merged with a priority queue into sorted, deduplicated output](images/scan-path.svg)

---

## Thread Safety

All public operations are thread-safe via a single `ReaderWriterLockSlim` and a write queue:

- **Reads** (`TryGet`, `Scan`) acquire a shared read lock — multiple readers proceed concurrently.
- **Writes** (`Put`, `Delete`, `Write`, compare-and-swap, transaction commits) go through a queue (`Core/WriteQueue.cs`). One thread at a time acts as leader: it logs the queued writes (up to 1 MB per group), flushes the log once, then takes the exclusive write lock to apply them. Readers are blocked while writes are applied and during a MemTable flush, but not while the log is flushed.
- **Async API** — async writes join the same queue and return a task that completes when their group is committed. No thread is held while they wait, so one thread can have many writes in flight, and they are applied in the order they were called. `ReaderWriterLockSlim` has thread affinity and cannot span an `await`, so async reads offload to the thread pool via `Task.Run` instead.

---

## Components

### MemTable — `Core/MemTable.cs`

**What it is:** The active write buffer. All incoming writes land here first.

**How it works:**  
Internally a `SortedDictionary<byte[], byte[]?>` keyed by `ByteArrayComparer` (lexicographic byte order). Deleted keys are stored as `null` (tombstone) rather than being removed, so that a delete in the MemTable shadows older values that may exist in SSTables below.

Keys and values are copied when a write is called, before it is queued, and again when a read returns data straight from the MemTable. Otherwise a caller reusing a buffer could change stored data or break the sort order. Scans copy each entry as the caller reaches it, outside the lock.

`SizeBytes` tracks the approximate in-memory footprint. When it exceeds `PithosOptions.MemTableSizeThreshold` (default 4 MB), `MaybeFlushMemTable` in `PithosDb` triggers a flush to a new L0 SSTable.

**Use case:**  
Absorbs writes at in-memory speed. Because it is sorted, `GetSortedEntries()` produces the flush input in the exact order the `SSTableWriter` requires — no external sort step needed.

**In-memory mode:** When `PithosOptions.InMemory = true`, the MemTable is the entire store. The flush threshold is ignored and data accumulates in memory for the lifetime of the instance.

---

### Write-Ahead Log (WAL) — `Core/WriteAheadLog.cs`

**What it is:** The crash-recovery log. Every write is appended here before touching the MemTable.

**How it works:**  
An append-only file divided into 8 KB blocks. Each write becomes one record, split into fragments so that none crosses a block boundary, and each fragment has its own CRC32. On startup, the records are replayed in order into the MemTable. A write that a crash cut short is removed from the end, so new records are appended straight after the last valid one. The exact layout is in [Storage Format](storage-format.md#write-ahead-log-wal).

**Damage:** if part of the log is damaged, reading resumes at the next intact record, so one flipped bit doesn't hide everything after it. By default, opening the database fails with an error if a completed write is damaged, and the files are left unchanged. Setting `WalRecoveryMode` to `SkipDamaged` opens it without the damaged writes and keeps every other one. Damage to the very last write is not reported, because it looks the same as a write that was cut short.

The log file is deleted and recreated after every successful MemTable flush to SSTable. This keeps the WAL small: it only ever needs to cover the unflushed MemTable.

**Durability:** `WalSyncMode` sets how far a write gets before the call returns. The default, `OsBuffer`, hands it to the operating system but does not force it to the drive. `Fsync` does both:

| Failure | `Fsync` | `OsBuffer` (default) | `Periodic` | `AppBuffer` |
|---|---|---|---|---|
| Application crashes | Completed writes survive | Completed writes survive | Can lose up to one interval of writes | Can lose recent writes |
| OS crash or power loss | Completed writes survive | Can lose recent writes | Can lose recent writes | Can lose recent writes |

In `Fsync` mode, new SSTables and the manifest are fsynced as well, before the old log or source files are deleted. In the other modes a power loss soon after a flush or compaction can lose those files too. `Fsync` relies on the drive honoring flush requests, which some consumer drives do not.

If an fsync of the log fails, the database refuses further writes until it is reopened, because the operating system may already have discarded the unwritten data. In the other modes, a failed write is removed from the log and later writes carry on.

**Group commit:** writers that arrive while a log flush is running wait in the queue and share the next flush. In `Fsync` mode, concurrent writers therefore share one fsync instead of paying for one each. A lone writer never waits for others to join. On a single thread, starting several async writes before awaiting them has the same effect. Writes become visible to readers only after their flush succeeds. If it fails, every write in the group fails.

**Flush order:** the new SSTable is written first, then the manifest, and only then is the log deleted. A crash at any point leaves either the log or a listed SSTable holding the data.

**Batch atomicity:** `WriteBatch` operations are written as a single record, which is replayed only if every fragment of it is intact. Either all operations in a batch survive a crash or none do — there is no partial-batch recovery.

**Use case:**  
Crash recovery. Without the WAL, any unflushed MemTable contents would be lost on process crash. The WAL lets the engine replay up to `MemTableSizeThreshold` bytes of writes on the next open with no data loss.

**In-memory mode:** No WAL is created. `_wal` is `null` and all WAL call sites use `?.` (null-conditional), making them no-ops.

---

### SSTable — `Storage/SSTableWriter.cs`, `Storage/SSTableReader.cs`

**What it is:** The on-disk storage unit. Immutable once written.

**How it works:**  
`SSTableWriter` accepts a sorted entry sequence and writes it in fixed-size blocks (≤ 4 KB each). Each block is optionally compressed (LZ4), then written with a CRC32 checksum. After all data blocks, the file ends with a bloom filter section, a sparse index section, a checksum over both, and a 16-byte footer pointing to them. If that checksum doesn't match on open, the filter and index are rebuilt from the data blocks.

`SSTableReader` loads the bloom filter and sparse index into memory on open. For a point lookup:
1. Check the bloom filter — a definite miss skips all I/O for this file.
2. Binary-search the sparse index to find the block whose first key is ≤ the target key.
3. Read that one block via `RandomAccess.Read` (positional, does not advance the stream — safe for concurrent callers sharing the same handle).
4. Verify the CRC, decompress, then scan the block entries linearly.

**Block cache integration:** On a cache miss the block is decompressed, checksum-verified, and stored in the shared cache. Subsequent reads for the same block offset serve from memory with no I/O.

**Use case:**  
The persistence layer. Each SSTable is an immutable snapshot of one flush or compaction output. Immutability means files can be read concurrently, shared safely across threads, and deleted atomically once superseded by a compaction.

---

### Bloom Filter — `Core/BloomFilter.cs`

**What it is:** A probabilistic set membership structure that eliminates most unnecessary SSTable reads.

**How it works:**  
A bit-array with `k` independent hash functions derived from MurmurHash3 double-hashing. `MightContain` returns `false` with certainty on a miss (no false negatives), but may return `true` for keys not in the set (false positives at the configured rate, default 1%).

Each SSTable gets its own bloom filter, sized to the number of keys it contains. The filter is serialized into the SSTable file and deserialized into memory when the `SSTableReader` opens.

**Use case:**  
Skipping files during point lookups. For a key not present in an SSTable, the bloom filter rejects it without any block I/O in 99% of cases. At 1% FPR with 10 SSTable files, on average only 0.1 files require a disk read for a missing key. This is why a key miss (1,761 ns) costs only ~19% more than a hit (1,479 ns) rather than 10×.

---

### Block Cache — `Core/LruBlockCache.cs`, `Core/S3FifoBlockCache.cs`

**What it is:** A shared in-memory cache for decompressed SSTable blocks, keyed by `(filePath, blockOffset)`.

**How it works:**  
Both implementations satisfy `IBlockCache`. `Put(path, offset, bytes)` stores a decompressed block. `TryGet(path, offset)` returns it on a hit. `EvictFile(path)` removes all entries for a given file (called before the compactor deletes a source SSTable).

- **`LruBlockCache`** — `LinkedList<CacheEntry>` + `Dictionary<key, LinkedListNode>`. On a hit, the node is moved to the head. On eviction (when the byte budget is exceeded), the tail is removed. Simple and predictable.

- **`S3FifoBlockCache`** — Three-queue structure (small queue ~10%, main queue ~90%, ghost set). New blocks enter the small queue. If accessed again while in the small queue, they are promoted to the main queue. The ghost set tracks recently evicted keys: a re-admitted block skips the small queue and goes directly to main. On eviction from the main queue, a block with frequency > 1 gets one more chance (moved to the tail of main); one with frequency = 1 is evicted.

**Use case:**  
Eliminating repeated I/O for hot blocks. With an 8 MB cache (default), frequently-read SSTable blocks stay in memory. S3-FIFO is preferred for workloads with scan patterns or high key skew, because cold-key scans land in the small probation queue and are evicted without displacing hot blocks from main. LRU is simpler and performs comparably on uniform access patterns.

---

### Leveled Compactor — `Compaction/LeveledCompactor.cs`

**What it is:** The background process that merges SSTables across levels to bound read amplification and reclaim space from deleted/expired entries.

**How it works:**  
`CompactIfNeeded` is called after every MemTable flush. It checks each level against its file-count limit. When a level is full, `Compact` k-way merges all SSTables at that level into a single new SSTable at the level below, then deletes the source files.

The merge uses a `PriorityQueue` ordered by `(key asc, readerIndex desc)`. For duplicate keys across source files, the highest-indexed reader (newest file) wins. A tombstone is kept only while a deeper level might hold an older value for the key, which the bloom filters answer without disk reads. Expired and filtered entries are replaced by a tombstone under the same rule, so dropping them never makes an older value visible again.

**Failures:** The in-memory state changes only after the new manifest is saved. If a compaction fails, the source files stay in use and it is retried after the next flush. Every block's CRC is verified as it is read, so a compaction stops at a corrupt block instead of copying it.

**Crash safety:** The manifest is updated (new file added, source files removed) *before* source files are deleted. If the process crashes between those two steps, the source files become orphans that are cleaned up on the next open. The merged file is already in the manifest and usable.

**Level sizing:**  
With defaults (`LevelZeroFileCountLimit = 10`, `LevelSizeMultiplier = 10`, `LevelCount = 7`):

| Level | File limit |
|-------|-----------|
| L0 | 10 |
| L1 | 100 |
| L2 | 1,000 |
| L3 | 10,000 |
| … | … |

**Use case:**  
Bounding read amplification. Without compaction, reads would need to search an ever-growing pile of L0 files. Compaction merges them progressively into larger levels, so reads only ever scan a bounded number of files. Compaction also physically removes tombstones and expired TTL entries, reclaiming disk space.

---

### Manifest — `Storage/Manifest.cs`

**What it is:** A durable record of which SSTable files exist and which level they belong to.

**How it works:**  
Written as a simple serialized list of per-level file name lists. Names are stored without a folder, so a closed database can be moved, renamed or copied. Read on startup to reconstruct the `_levels` structure without scanning the directory. If a listed file is missing, opening the database fails with an error, unless `IgnoreMissingFiles` is set. If the manifest is missing, `PithosDb` falls back to scanning for `*.sst` files and inferring their level from the filename prefix (`L0_`, `L1_`, etc.).

**Use case:**  
Crash-safe level tracking. The compactor writes a new manifest after creating the merged file but before deleting source files. This ordering means the manifest always represents a consistent view of the level structure, even if the process crashes mid-compaction.

---

### ValueCodec — `Core/ValueCodec.cs`

**What it is:** The encoding layer for per-entry TTL metadata. Only active when `PithosOptions.EnableTtl = true`.

**How it works:**  
Every value stored on disk is prefixed with a 1-byte flag:

| Flag | Layout | Meaning |
|------|--------|---------|
| `0x00` | `[0x00][value…]` | Plain value, no expiry |
| `0x01` | `[0x01][expiry: 8 bytes LE][value…]` | Expires at the given Unix millisecond timestamp |

At read time, `Decode` strips the flag, checks the expiry timestamp against `DateTimeOffset.UtcNow`, and returns `null` for expired entries. At compaction time, `DecodeForCompaction` does the same but distinguishes "expired, drop it" from "live, re-emit the original encoded bytes" — the TTL header must be preserved so future reads and compactions can still evaluate it.

**Use case:**  
Session stores, rate-limit counters, ephemeral cache entries — any use case where entries should automatically disappear after a fixed duration. The flag byte adds 1 byte overhead per value (plain) or 9 bytes (TTL). Because the codec operates uniformly on all values when `EnableTtl = true`, the flag byte is present even for non-TTL puts, which is why the option must be set consistently on every open.

---

## Startup and Recovery

On every `new PithosDb(directory)`:

1. **WAL replay** — `WriteAheadLog.Replay` reads `wal.log` and re-applies all records to the MemTable. Stops at the first truncated or corrupt record.
2. **SSTable recovery** — `Manifest.TryRead` reconstructs `_levels` from the manifest. If the manifest is absent (first open, or manual deletion), the directory is scanned for `*.sst` files and levels are inferred from filenames.
3. **Orphan cleanup** — Any `.sst` files not listed in the manifest are deleted (left over from a crash mid-compaction). Files are matched by name, not by full path.
4. **Reader cache warm-up** — An `SSTableReader` is opened for every known SSTable, loading its bloom filter and sparse index into memory.

This sequence ensures the database is always in a consistent, fully-indexed state before the first operation is served.
