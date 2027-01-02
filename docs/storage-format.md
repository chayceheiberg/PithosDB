# Storage Format

This document describes the exact binary layout of every file PithosDB writes to disk. All multi-byte integers are **little-endian** unless noted.

---

## SSTable File

SSTables are immutable files written by `SSTableWriter` and read by `SSTableReader`. Every flush and every compaction output produces one new SSTable.

![SSTable file layout: data blocks, bloom filter section, sparse index section a metadata checksum and a 16-byte footer](images/sstable-layout.svg)

### Data block payload layout

After decompression, each block payload is:

```
entryCount   : int32
entries      : (repeated entryCount times)
  keyLen     : int32
  key        : byte[]
  isTombstone: bool (1 byte — 0x00 = value follows, non-zero = tombstone)
  [if not tombstone]
    valLen   : int32
    value    : byte[]
```

Entries within a block are sorted in byte-lexicographic key order. Blocks within a file are also sorted by their first key.

### CRC32

The CRC32 covers `[compression byte][payloadLen bytes][payload bytes]` — everything in the block record except the 4-byte CRC itself. Computed with `System.IO.Hashing.Crc32`. It is verified whenever a block is read from disk, by lookups, scans and compaction. A mismatch throws `InvalidDataException`.

### Metadata checksum

The 8 bytes before the footer protect the bloom filter, the index and the footer:

```
CRC32        : uint32  — over the bloom filter section, the index section and the footer
magic        : uint32  = 0x4B484350 ("PCHK")
```

If the checksum doesn't match, the index and bloom filter are rebuilt in memory from the data blocks, so nothing is lost. Opening the file throws `InvalidDataException` if that isn't possible, which happens when a data block or the footer's `bloomOffset` is damaged too. The file itself isn't changed. It is replaced when it is next compacted.

Files from 2.2.0 and earlier have no checksum. They can still be read, but only damage that makes the sections unreadable is noticed. Earlier versions ignore the checksum.

### Block cache key

The block cache is keyed by `(filePath, blockOffset)` where `blockOffset` is the byte position of the `compression` byte in the file. Cached blocks are stored decompressed and checksum-verified; subsequent reads skip both steps.

---

## Write-Ahead Log (WAL)

The WAL lives at `{directory}/wal.log`. It is appended to, then deleted and recreated after every successful MemTable flush. The file is a header followed by fragments, divided into 8 KB blocks counted from the start of the file.

### File header

A fixed 19 bytes at the start of the file:

```
type         : uint8  = 0x03
payloadLen   : int32  = 10
payload      : 0x02, int32 = -1, "PWAL", version (uint8 = 2)
CRC32        : uint32  — over payload
```

PithosDB 2.1.1 and earlier read this as a batch record with an invalid key length and refuse to open the database. Without that, they would take the log for a damaged one and empty it.

### Fragments

A record is stored as one or more fragments. No fragment crosses a block boundary, so every block after the first starts with a fragment.

```
CRC32        : uint32  — over the fragment's file offset (int64), then length, type and data
length       : uint16  — bytes of data, at least 1
type         : uint8   (1 = Full, 2 = First, 3 = Middle, 4 = Last)
data         : byte[]
```

A record that fits is a single `Full` fragment. Otherwise it is split into `First`, any number of `Middle`, and `Last`. If 7 bytes or fewer are left in a block, they are filled with zeros.

Including the file offset in the CRC means that bytes which only look like a fragment, such as a log stored as a value, are never read as one.

### Records

The joined data of a record:

```
completedUpTo: int64   — file offset up to which writes had completed when this was logged
operations   : (repeated until the end of the record)
  type       : uint8   (0x01 = Put, 0x02 = Delete)
  keyLen     : int32
  key        : byte[]
  [if Put]
    valLen   : int32
    value    : byte[]
```

A `Put` or `Delete` is a record with one operation. A `WriteBatch` or transaction is one record with all of its operations, and is replayed completely or not at all.

### Recovery

On open, records are replayed in order. When a fragment is damaged or cut off, reading resumes at the next intact fragment, which is at the latest at the start of the next block. What happens then depends on the records found after the damage:

- **None has a `completedUpTo` beyond the damage.** The damaged write never completed, as after a crash in the middle of a write. Everything from the damage onwards is cut off, without an error.
- **At least one does.** A write that had completed is damaged. With `WalRecoveryMode.FailIfDamaged` (the default), opening throws `InvalidDataException` and the files are left unchanged. With `SkipDamaged`, the remaining records are replayed and the log is rewritten without the damaged ones.

Damage to the very last write can't be told apart from a write that was cut short, so it is removed without an error.

### Logs from 2.1.1 and earlier

These have no blocks or file header: each record is `[type][fields][CRC32]`, one after another. They are read on open and rewritten in the current format. Nothing in them marks where the next record starts, so replay stops without an error at the first damaged record.

---

## ValueCodec encoding

Used when `PithosOptions.EnableTtl = true`. Every value stored in the MemTable, WAL, and SSTables is wrapped with a 1-byte flag.

### Plain value (no TTL)

```
0x00         : uint8   (FlagPlain)
value        : byte[]  — user-supplied bytes
```

### TTL value

```
0x01         : uint8   (FlagTtl)
expiryMs     : int64   — Unix millisecond timestamp (UTC) at which the entry expires
value        : byte[]  — user-supplied bytes
```

`expiryMs` is computed at write time as `DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeMilliseconds()`.

At read time, if `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiryMs`, the entry is treated as if it does not exist (returns `null` / `false`).

During compaction, expired entries are not written to the merged SSTable. If a deeper level might hold an older value for the key, a tombstone is written in their place so that value stays hidden. Live TTL entries are re-emitted with their original encoded bytes (including the `0x01` flag and `expiryMs`) so the expiry can still be evaluated on future reads.

### Empty stored value

A zero-length byte array stored without TTL is represented as `[0x00]` — a single `FlagPlain` byte with no value bytes following. `Decode([0x00])` returns `[]`.

### Malformed TTL record

A record starting with `0x01` but shorter than 9 bytes total is treated as expired/malformed — `Decode` returns `null` and `DecodeForCompaction` returns `(null, dropped: true)`.

---

## Manifest file

The manifest lives at `{directory}/MANIFEST`. It records the current level structure so the engine can reconstruct `_levels` on startup without scanning the directory.

SSTables are listed by file name only, so a database folder can be moved, renamed or copied while the database is closed. Version 1 manifests (PithosDB 2.0.0 and earlier) held full paths; they are still read, and are rewritten as version 2 at the next flush or compaction.

The format is implementation-defined (see `Storage/Manifest.cs`) and is not intended to be human-readable or externally consumed. If the manifest is absent, PithosDB falls back to scanning `*.sst` files and inferring their level from the filename prefix (`L0_`, `L1_`, etc.).
