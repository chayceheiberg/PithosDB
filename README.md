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

A persistent, embedded key-value database for .NET. Add it as a library, point it at a directory, and your data is stored durably and read back quickly. There is no server to run. Written in C# for .NET 9.

**Docs:** [Usage](docs/usage.md) · [Configuration](docs/configuration.md) · [Benchmarks](docs/benchmarks.md) · [Architecture](docs/architecture.md) · [Storage Format](docs/storage-format.md)

---

## Why PithosDB?

You need to store data on disk from a .NET app, and the usual options are awkward:

- **Files and JSON/binary dumps** are easy to start with, but you lose data on a crash mid-write, and reads and writes slow down as the data grows.
- **A full database server** (SQL or NoSQL) means running, securing and upgrading another process for what may be a simple lookup table.
- **SQLite** is relational. If all you want is "store these bytes under this key", you still pay for schemas, SQL and an ORM.

PithosDB is a small database you add as a library. It runs inside your process, has no server to deploy, and stores your data in a directory.

**Use it when you need:**

| Need | What you get |
|---|---|
| Durable storage that survives crashes | Writes are safe once the call returns. After a crash, the database recovers on the next open. |
| Fast writes on large datasets | Write speed stays steady as data grows. Housekeeping runs in the background. |
| Sorted data and range queries | Scan a range or a prefix of keys, in ascending or descending order. |
| All-or-nothing updates | Atomic write batches, plus optimistic transactions over a consistent snapshot. |
| Expiring data (sessions, caches) | Per-entry TTL. Expired entries disappear on their own. |
| Predictable read latency | Built-in caching and optional compression. |
| Tests that don't touch disk | In-memory mode with the same API. |

**It's probably not the right tool if you need** SQL, joins or secondary indexes, or data shared across several machines (one process owns a data directory). If you need to reach it over the network, [Amphora](server/Amphora/README.md) wraps PithosDB in a REST service.

### How is it different from RocksDB?

Both are fast key-value stores built on the same family of design. The difference is how you consume them.

| | PithosDB | RocksDB |
|---|---|---|
| Language | C#, runs on the .NET runtime | C++, used from .NET through a native wrapper |
| Deployment | One NuGet package | Managed wrapper plus a platform-specific native binary |
| API | .NET types: `byte[]`, `IEnumerable`, `IAsyncEnumerable`, `async`/`await` | C-style API surfaced through the wrapper |
| Debugging | Step through the engine in your normal debugger | Native code is opaque to a .NET debugger |
| Maturity and tuning | Young, with a small set of options | Years of production use at very large scale and hundreds of tuning options |
| Large scans | Slower (see [benchmarks](docs/benchmarks.md#pithosdb-vs-rocksdb)) | Faster |

Pick PithosDB if you want an embedded store that feels like any other .NET library. Pick RocksDB if you need proven behavior at very large scale or its extra features, such as column families.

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
dotnet test
```

Requires the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0).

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
