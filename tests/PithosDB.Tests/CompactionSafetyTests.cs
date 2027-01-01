using System.Text;
using PithosDB.Core;
using PithosDB.Core.Storage;

namespace PithosDB.Tests;

/// <summary>Compaction and scans never lose data, bring old data back, or pass on corrupt data.</summary>
public class CompactionSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private int _fillers;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ── A manifest write that fails during compaction ─────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManifestWriteFailsDuringCompaction_LosesNothing(bool flushAfterwards)
    {
        using (var db = Open(l0Limit: 100))
            for (int i = 0; i < 4; i++) { db.Put(B("key" + i), B("value" + i)); Flush(db); }

        // A folder with this name makes every manifest write fail.
        string blocker = Path.Combine(_dir, "MANIFEST.tmp");
        Directory.CreateDirectory(blocker);

        using (var db = Open(l0Limit: 4))
        {
            Thread.Sleep(300); // let the compaction run and fail
            AssertAllKeys(db);
            // The merged file nobody uses is cleaned up.
            Assert.True(SpinWait.SpinUntil(() => SstCount() == 4, 5000), $"{SstCount()} SSTables on disk");

            Directory.Delete(blocker);
            if (flushAfterwards) Flush(db);
        }

        using (var db = Open(l0Limit: 100)) AssertAllKeys(db);

        static void AssertAllKeys(PithosDb db)
        {
            for (int i = 0; i < 4; i++) Assert.Equal("value" + i, Get(db, "key" + i));
        }
    }

    // ── Entries dropped by compaction ─────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DroppedEntry_DoesNotBringBackAnOlderValue(bool ttl)
    {
        ICompactionFilter? filter = ttl ? null : new DropValuesStartingWithX();
        using var db = Open(l0Limit: 2, ttl, filter);

        db.Put(B("k"), B("old"));
        Flush(db); Flush(db);
        WaitForEmptyL0(db);
        Assert.Equal("old", Get(db, "k"));

        if (ttl) db.Put(B("k"), B("new"), TimeSpan.FromMilliseconds(1));
        else db.Put(B("k"), B("Xnew"));
        Thread.Sleep(20);
        Assert.Null(Get(db, "k"));

        Flush(db); Flush(db);
        WaitForEmptyL0(db);

        Assert.Null(Get(db, "k"));
        Assert.DoesNotContain(db.Scan(), e => e.key.AsSpan().SequenceEqual(B("k")));
    }

    [Fact]
    public void Tombstone_IsKeptWhileAnOlderValueExists_AndRemovedOtherwise()
    {
        using (var db = Open(l0Limit: 2))
        {
            db.Put(B("k"), B("old"));
            Flush(db); Flush(db);
            WaitForEmptyL0(db);

            db.Delete(B("k"));
            db.Delete(B("never-written"));
            Flush(db); Flush(db);
            WaitForEmptyL0(db);
            Assert.Null(Get(db, "k"));
        }

        var tombstones = AllEntries().Where(e => e.Value is null).Select(e => Encoding.UTF8.GetString(e.Key));
        Assert.Equal(["k"], tombstones);
    }

    [Fact]
    public void ExpiredEntry_IsRemovedWhenNothingOlderExists()
    {
        using (var db = Open(l0Limit: 2, ttl: true))
        {
            db.Put(B("k"), B("v"), TimeSpan.FromMilliseconds(1));
            Thread.Sleep(20);
            Flush(db); Flush(db);
            WaitForEmptyL0(db);
        }

        Assert.DoesNotContain(AllEntries(), e => e.Key.AsSpan().SequenceEqual(B("k")));
    }

    // ── Scans sharing an SSTable ──────────────────────────────────────────────

    [Fact]
    public void ReadAllEntries_TwoAtOnce_DoNotAffectEachOther()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "L0_test.sst");
        var entries = Enumerable.Range(0, 2000)
            .Select(i => new KeyValuePair<byte[], byte[]?>(B($"k{i:D5}"), B($"v{i}"))).ToList();
        SSTableWriter.Write(path, entries);

        using var reader = new SSTableReader(path);
        int count = 0;
        foreach (var (a, b) in reader.ReadAllEntries().Zip(reader.ReadAllEntries()))
        {
            Assert.Equal(entries[count].Key, a.Key);
            Assert.Equal(entries[count].Key, b.Key);
            Assert.Equal(entries[count].Value, a.Value);
            Assert.Equal(entries[count].Value, b.Value);
            count++;
        }
        Assert.Equal(entries.Count, count);
    }

    [Fact]
    public void ConcurrentScans_ReturnCorrectResults()
    {
        using var db = new PithosDb(_dir, new PithosOptions { MemTableSizeThreshold = 20_000 });
        for (int i = 0; i < 3000; i++) db.Put(B($"k{i:D5}"), B($"v{i}"));
        using var snapshot = db.GetSnapshot();

        Parallel.For(0, 100, new ParallelOptions { MaxDegreeOfParallelism = 8 }, n =>
        {
            var results = (n % 2 == 0 ? db.Scan() : snapshot.Scan()).ToList();
            Assert.Equal(3000, results.Count);
            for (int i = 0; i < results.Count; i++) Assert.Equal(B($"v{i}"), results[i].value);
        });
    }

    // ── Corrupt blocks ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(CompressionKind.None)]
    [InlineData(CompressionKind.Lz4)]
    public void CorruptBlock_IsReportedByScans_AndNotHiddenByCompaction(CompressionKind compression)
    {
        using (var db = Open(l0Limit: 100, compression: compression))
        {
            db.Put(B("c"), B("GOODVALUE"));
            Flush(db); Flush(db);
        }
        CorruptValue();

        using (var db = Open(l0Limit: 100, compression: compression))
        {
            Assert.Throws<InvalidDataException>(() => db.Scan());
            using var snapshot = db.GetSnapshot();
            Assert.Throws<InvalidDataException>(() => snapshot.Scan());
        }

        using (var db = Open(l0Limit: 2, compression: compression))
        {
            Thread.Sleep(300); // let the compaction run and fail
            Assert.Throws<InvalidDataException>(() => Get(db, "c"));
        }
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static string? Get(PithosDb db, string key) =>
        db.TryGet(B(key), out var value) ? Encoding.UTF8.GetString(value!) : null;

    private PithosDb Open(int l0Limit, bool ttl = false, ICompactionFilter? filter = null,
        CompressionKind compression = CompressionKind.None) =>
        new(_dir, new PithosOptions
        {
            MemTableSizeThreshold = 200,
            LevelZeroFileCountLimit = l0Limit,
            EnableTtl = ttl,
            CompactionFilter = filter,
            Compression = compression,
        });

    // Writes a value larger than the MemTable threshold, so everything so far goes to a new SSTable.
    private void Flush(PithosDb db) => db.Put(B("~filler" + _fillers++), new byte[300]);

    private static void WaitForEmptyL0(PithosDb db) =>
        Assert.True(SpinWait.SpinUntil(() => db.GetStats().FileCountPerLevel[0] == 0, 5000), "compaction did not run");

    private int SstCount() => Directory.GetFiles(_dir, "*.sst").Length;

    private List<KeyValuePair<byte[], byte[]?>> AllEntries()
    {
        var all = new List<KeyValuePair<byte[], byte[]?>>();
        foreach (var path in Directory.GetFiles(_dir, "*.sst"))
        {
            using var reader = new SSTableReader(path);
            all.AddRange(reader.ReadAllEntries());
        }
        return all;
    }

    private void CorruptValue()
    {
        foreach (var path in Directory.GetFiles(_dir, "*.sst"))
        {
            byte[] bytes = File.ReadAllBytes(path);
            int at = bytes.AsSpan().IndexOf(B("GOODVALUE"));
            if (at < 0) continue;
            bytes[at] = (byte)'B';
            File.WriteAllBytes(path, bytes);
            return;
        }
        Assert.Fail("value not found in any SSTable");
    }

    private sealed class DropValuesStartingWithX : ICompactionFilter
    {
        public bool ShouldKeep(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) =>
            value.Length == 0 || value[0] != (byte)'X';
    }
}
