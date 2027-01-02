<p align="center">
  <img src="pithos-logo.svg" alt="Pithos" width="160" />
</p>

# PithosDB

<p align="center">
  <a href="https://github.com/chayceheiberg/PithosDB/actions/workflows/ci.yml"><img src="https://github.com/chayceheiberg/PithosDB/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://codecov.io/gh/chayceheiberg/PithosDB"><img src="https://codecov.io/gh/chayceheiberg/PithosDB/branch/main/graph/badge.svg" alt="Coverage" /></a>
  <a href="https://www.nuget.org/packages/PithosDB"><img src="https://img.shields.io/nuget/v/PithosDB.svg" alt="NuGet" /></a>
  <a href="https://www.nuget.org/packages/PithosDB"><img src="https://img.shields.io/nuget/dt/PithosDB.svg?cacheSeconds=3600" alt="NuGet Downloads" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-yellow.svg" alt="License: MIT" /></a>
</p>

A persistent, embedded key-value database for .NET. Add it as a library, point it at a directory, and your data is stored durably and read back quickly. Works with .NET 8, 9 and 10.

**Docs:** [Usage](docs/usage.md) · [Configuration](docs/configuration.md) · [Benchmarks](docs/benchmarks.md) · [Architecture](docs/architecture.md) · [Storage Format](docs/storage-format.md)

---

## Overview

PithosDB is a lightweight key-value storage engine with strong performance. It's a single NuGet package written in C#, with no schema and no native dependencies. Add it as a library and it stores your data in a directory, inside your process.

It's a pure-.NET contender to RocksDB, matching it on writes and point reads in our [benchmarks](docs/benchmarks.md#pithosdb-vs-rocksdb), and a lighter alternative to SQLite.

**Use it when you need:**

| Need | What you get |
|---|---|
| Data that survives application crashes | Once a write returns, it survives your app crashing, and the database recovers on the next open. To also survive an OS crash or power loss, turn on [`Fsync` mode](docs/architecture.md#write-ahead-log-wal--corewriteaheadlogcs). |
| Fast writes on large datasets | Write speed stays steady as data grows. Housekeeping runs in the background. |
| Sorted data and range queries | Scan a range or a prefix of keys, in ascending or descending order. |
| All-or-nothing updates | Atomic write batches, plus optimistic transactions over a consistent snapshot. |
| Expiring data (sessions, caches) | Per-entry TTL. Expired entries disappear on their own. |
| Predictable read latency | Built-in caching and optional compression. |
| Tests that don't touch disk | In-memory mode with the same API. |

**It's probably not the right tool if you need** SQL, joins or secondary indexes, or data shared across several machines (one process owns a data directory).

---

## Getting Started

**1. Install**

```bash
dotnet add package PithosDB
```

**2. Store and read data**

```csharp
using System.Text;
using PithosDB.Core;

using var db = new PithosDb("./mydata");

db.Put("user:1"u8.ToArray(), "alice"u8.ToArray());
db.Put("user:2"u8.ToArray(), "bob"u8.ToArray());

if (db.TryGet("user:1"u8.ToArray(), out var value))
    Console.WriteLine(Encoding.UTF8.GetString(value!));   // alice

foreach (var (k, v) in db.Scan())                         // sorted by key
    Console.WriteLine($"{Encoding.UTF8.GetString(k)} = {Encoding.UTF8.GetString(v)}");
```

Run it again and the data is still there. Use `PithosDb.OpenInMemory()` if you don't want files.

**3. Build from source**

```bash
git clone https://github.com/chayceheiberg/PithosDB.git
cd PithosDB
dotnet build
dotnet test -f net10.0
```

You only need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), which builds the library for .NET 8, 9 and 10. To run the tests on .NET 8 and 9 too, see [Contributing](CONTRIBUTING.md#what-you-need-to-install).

---

## Features

All operations are thread-safe, and each has an async version. See the [Usage Guide](docs/usage.md) for examples of each.

- **Put, Get, Delete** on `byte[]` keys and values
- **Atomic write batches**: several changes that all apply or none do
- **Range and prefix scans**, ascending or descending, in key order
- **Transactions and snapshots**: optimistic transactions and consistent point-in-time reads
- **TTL**: entries that expire automatically
- **Compaction filters**: your own rule for dropping entries during housekeeping
- **In-memory mode**: same API, no files, handy for tests

## Configuration

The defaults work for most uses. To tune memory use, caching, or compression, pass a `PithosOptions`:

```csharp
using var db = new PithosDb("path/to/data-directory", new PithosOptions
{
    BlockCacheSizeBytes = 32 * 1024 * 1024,
    Compression         = CompressionKind.Lz4,
});
```

See [Configuration](docs/configuration.md) for every option and advice on choosing values.

## Performance

In short, on a modern desktop CPU (full results and methodology in [Benchmarks](docs/benchmarks.md)):

| | Result |
|---|---|
| Recent writes read back | ~21 ns |
| Point read from disk | ~1.5 µs |
| Write 100k entries | ~300 ms, on par with RocksDB |
| Cache effect on hot reads | ~4–5× faster |
| Large scans | ~5.5× slower than RocksDB |

Results are specific to one machine, so treat them as a rough guide. You can rerun them yourself with the commands in the [benchmarks doc](docs/benchmarks.md#running-the-benchmarks).

## How it works

PithosDB is built on an LSM-tree: writes are logged and buffered in memory, then flushed to sorted files on disk and merged in the background. The [Architecture](docs/architecture.md) doc covers the components and design decisions, and [Storage Format](docs/storage-format.md) describes the on-disk layout.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for building, testing, and releasing.
