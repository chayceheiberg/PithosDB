using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using PithosDB.Core;
using RocksDbSharp;

namespace PithosDB.Benchmarks.Comparison;

/// <summary>
/// PithosDB vs RocksDB (via RocksDbSharp) on identical workloads: 100k entries,
/// 16-byte keys, 100-byte values, default options, WAL enabled, no per-write fsync on either side.
/// </summary>
[MemoryDiagnoser]
public class ComparisonBenchmarks
{
    private const int N = 100_000;
    private byte[][] _keys = null!;
    private byte[][] _probe = null!;   // 1,000 random existing keys
    private byte[] _value = null!;

    private string _pDir = null!, _rDir = null!;
    private PithosDb _pReadDb = null!;
    private RocksDb _rReadDb = null!;

    [GlobalSetup]
    public void Setup()
    {
        var rng = new Random(42);
        _value = new byte[100];
        rng.NextBytes(_value);
        _keys = new byte[N][];
        for (int i = 0; i < N; i++)
        {
            var k = new byte[16];
            BinaryPrimitives.WriteInt64BigEndian(k, rng.NextInt64());
            BinaryPrimitives.WriteInt64BigEndian(k.AsSpan(8), i);
            _keys[i] = k;
        }
        _probe = Enumerable.Range(0, 1000).Select(_ => _keys[rng.Next(N)]).ToArray();

        _pDir = Path.Combine(Path.GetTempPath(), $"cmp_p_{Guid.NewGuid():N}");
        _rDir = Path.Combine(Path.GetTempPath(), $"cmp_r_{Guid.NewGuid():N}");
        _pReadDb = new PithosDb(_pDir);
        _rReadDb = RocksDb.Open(new DbOptions().SetCreateIfMissing(true), _rDir);
        foreach (var k in _keys) { _pReadDb.Put(k, _value); _rReadDb.Put(k, _value); }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _pReadDb.Dispose();
        _rReadDb.Dispose();
        Directory.Delete(_pDir, true);
        Directory.Delete(_rDir, true);
    }

    [Benchmark] public void Pithos_Write100k()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cmp_pw_{Guid.NewGuid():N}");
        using (var db = new PithosDb(dir)) foreach (var k in _keys) db.Put(k, _value);
        Directory.Delete(dir, true);
    }

    [Benchmark] public void RocksDb_Write100k()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cmp_rw_{Guid.NewGuid():N}");
        using (var db = RocksDb.Open(new DbOptions().SetCreateIfMissing(true), dir)) foreach (var k in _keys) db.Put(k, _value);
        Directory.Delete(dir, true);
    }

    [Benchmark] public int Pithos_Read1k()
    {
        int hits = 0;
        foreach (var k in _probe) if (_pReadDb.TryGet(k, out _)) hits++;
        return hits;
    }

    [Benchmark] public int RocksDb_Read1k()
    {
        int hits = 0;
        foreach (var k in _probe) if (_rReadDb.Get(k) != null) hits++;
        return hits;
    }

    [Benchmark] public int Pithos_Scan()
    {
        int c = 0;
        foreach (var _ in _pReadDb.Scan()) c++;
        return c;
    }

    [Benchmark] public int RocksDb_Scan()
    {
        int c = 0;
        using var it = _rReadDb.NewIterator();
        for (it.SeekToFirst(); it.Valid(); it.Next()) c++;
        return c;
    }
}
