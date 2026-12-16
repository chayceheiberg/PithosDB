# Benchmarks

Results are from [BenchmarkDotNet](https://benchmarkdotnet.org/) on .NET 9.0, 12th Gen Intel Core i7-12700F. They are specific to this machine, so rerun them on your own hardware before drawing conclusions.

## Writes

| Method | EntryCount | Mean | Allocated |
|---|---|---|---|
| `SequentialPuts` | 1,000 | 5.91 ms | 612 KB |
| `RandomPuts` | 1,000 | 5.79 ms | 612 KB |
| `SequentialPuts` | 10,000 | 90.4 ms | 8,728 KB |
| `RandomPuts` | 10,000 | 97.4 ms | 8,728 KB |

Sequential and random keys cost about the same, because writes are appended and sorted in memory.

## Reads

| Method | Mean | Allocated |
|---|---|---|
| `MemTableHit` | 20.9 ns | 0 B |
| `SSTableHit` | 1,479 ns | 2,192 B |
| `KeyMiss` | 1,761 ns | 2,160 B |

A lookup for a missing key costs only slightly more than a hit, since bloom filters let the engine skip files that can't contain the key. See [Architecture](architecture.md#bloom-filter--corebloomfiltercs).

## Block Cache (256 KB cache, 90/10 hot-key pattern)

| Method | Mean | Ratio | Allocated |
|---|---|---|---|
| `NoCache_HotRead` | 6,353 ns | 1.00 | 5,423 B |
| `Lru_HotRead` | 1,672 ns | 0.26 | 878 B |
| `S3Fifo_HotRead` | 1,663 ns | 0.26 | 878 B |
| `NoCache_Mixed` | 6,407 ns | 1.01 | 5,349 B |
| `Lru_Mixed` | 1,259 ns | 0.20 | 1,028 B |
| `S3Fifo_Mixed` | 1,149 ns | 0.18 | 1,022 B |

The cache makes hot reads about 4–5× faster. S3-FIFO is slightly ahead on the mixed workload.

## Block Compression (cache disabled)

| Method | Mean | Ratio |
|---|---|---|
| `Read_None` | 2,684 ns | 1.00 |
| `Read_Lz4` | 2,769 ns | 1.03 |

LZ4 adds about 3% read latency. With the block cache enabled, the overhead is paid only on the first read of each block.

## PithosDB vs RocksDB

100,000 entries with 16-byte keys and 100-byte values, default options on both sides, WAL on, no fsync per write. RocksDB is [RocksDbSharp](https://github.com/curiosity-ai/rocksdb-sharp) 6.2.2. Windows 11 · .NET 9 · BenchmarkDotNet `--job short` (3 iterations).

| Workload | PithosDB | RocksDB |
|---|---|---|
| Write 100k entries | 298 ms | 310 ms |
| 1,000 random reads | 635 µs | 675 µs |
| Full scan of 100k entries | 36.8 ms | 6.7 ms |

Writes and point reads are about the same. RocksDB scans about 5.5× faster, and PithosDB allocates far more during scans (about 25 MB, against almost none). The short job has wide error bars, so treat these as a rough guide.

## Running the benchmarks

```bash
# Engine benchmarks
dotnet run -c Release --project benchmarks/PithosDB.Benchmarks
dotnet run -c Release --project benchmarks/PithosDB.Benchmarks -- --filter "*ReadBenchmarks*"

# PithosDB vs RocksDB
dotnet run -c Release --project benchmarks/PithosDB.Benchmarks.Comparison -- --filter "*"
```
