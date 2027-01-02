using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using PithosDB.Core;
using PithosDB.Core.Core;

namespace PithosDB.Tests;

/// <summary>Verifies the block layout of the WAL and what recovery does with damage.</summary>
public class WalBlockTests : IDisposable
{
    private const int BlockSize = 8 * 1024;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public WalBlockTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WalPath => Path.Combine(_dir, "wal.log");

    private static readonly PithosOptions Skip = new() { WalRecoveryMode = WalRecoveryMode.SkipDamaged };

    private static byte[] K(int i) => Encoding.UTF8.GetBytes($"key{i:D5}");
    private static byte[] V(int i, int size = 20)
    {
        var value = new byte[size];
        new Random(i).NextBytes(value);
        return value;
    }

    private void Fill(int count, int valueSize = 20)
    {
        using var db = new PithosDb(_dir);
        for (int i = 0; i < count; i++) db.Put(K(i), V(i, valueSize));
    }

    private void Damage(long offset)
    {
        using var f = new FileStream(WalPath, FileMode.Open, FileAccess.ReadWrite);
        f.Position = offset;
        int b = f.ReadByte();
        f.Position = offset;
        f.WriteByte((byte)(b ^ 1));
    }

    private static List<int> Missing(PithosDb db, int count, int valueSize = 20) =>
        Enumerable.Range(0, count)
            .Where(i => !db.TryGet(K(i), out var v) || !v!.AsSpan().SequenceEqual(V(i, valueSize)))
            .ToList();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(BlockSize - 100)]
    [InlineData(BlockSize)]
    [InlineData(3 * BlockSize + 17)]
    [InlineData(1_000_000)]
    public void RecordsOfAnySize_RoundTrip(int size)
    {
        Fill(5, size);
        using var db = new PithosDb(_dir);
        Assert.Empty(Missing(db, 5, size));
    }

    [Fact]
    public void RecordsEndingAtEveryPositionNearABlockBoundary_RoundTrip()
    {
        // Moves the second record's start across the boundary one byte at a time, including the
        // cases where too little of the block is left for another fragment.
        for (int size = BlockSize - 90; size < BlockSize + 10; size++)
        {
            File.Delete(WalPath);
            using (var wal = new WriteAheadLog(WalPath))
            {
                wal.AppendPut(K(1), V(1, size));
                wal.AppendPut(K(2), V(2));
            }
            var entries = WriteAheadLog.Replay(WalPath).ToList();
            Assert.Equal([K(1), K(2)], entries.Select(e => e.key));
            Assert.Equal(V(1, size), entries[0].value);
            Assert.Equal(V(2), entries[1].value);
        }
    }

    [Fact]
    public void DamagedCompletedWrite_RefusesToOpenAndChangesNothing()
    {
        Fill(1000);
        Damage(2 * BlockSize + 500);
        byte[] before = File.ReadAllBytes(WalPath);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ex = Assert.Throws<InvalidDataException>(() => new PithosDb(_dir));
            Assert.Contains("SkipDamaged", ex.Message);
        }
        Assert.Equal(before, File.ReadAllBytes(WalPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3 * BlockSize)]
    [InlineData(3 * BlockSize + 4)]   // a fragment's length
    [InlineData(3 * BlockSize + 4000)]
    public void SkipDamaged_LosesOnlyTheDamagedWrite(long offset)
    {
        Fill(1000);
        Damage(offset);

        List<int> missing;
        using (var db = new PithosDb(_dir, Skip))
        {
            missing = Missing(db, 1000);
            db.Put(K(5000), V(5000));
        }
        // Damage to the file header affects no write. Elsewhere it can hit the end of a write that
        // started in the previous block.
        Assert.Equal(offset == 0 ? 0 : 1, missing.Count);

        // The damage is gone, so the default mode opens the database again.
        using var reopened = new PithosDb(_dir);
        Assert.Equal(missing, Missing(reopened, 1000));
        Assert.True(reopened.TryGet(K(5000), out _), "write made after recovery was lost");
    }

    // Runs log recovery on its own, which is much faster than opening a database.
    private List<int> Recover(WalRecoveryMode mode)
    {
        var keys = new List<int>();
        WriteAheadLog.Recover(WalPath, flushToDisk: false, mode, (_, key, value) =>
        {
            int i = int.Parse(Encoding.UTF8.GetString(key)[3..]);
            Assert.Equal(V(i, value!.Length), value);
            keys.Add(i);
        });
        return keys;
    }

    [Fact]
    public void DamageAnywhere_IsNeverSilentUnlessItHitsTheLastWrite()
    {
        const int count = 60, size = 500; // four blocks, with records that cross boundaries
        Fill(count, size);
        byte[] original = File.ReadAllBytes(WalPath);

        for (int offset = 0; offset < original.Length; offset += 211)
        {
            File.WriteAllBytes(WalPath, original);
            Damage(offset);
            try
            {
                Assert.Equal(Enumerable.Range(0, count - 1), Recover(WalRecoveryMode.FailIfDamaged));
            }
            catch (InvalidDataException) { }

            File.WriteAllBytes(WalPath, original);
            Damage(offset);
            var kept = Recover(WalRecoveryMode.SkipDamaged);
            Assert.InRange(kept.Count, count - 1, count);
            Assert.Equal(kept, Recover(WalRecoveryMode.FailIfDamaged)); // the damage is gone
        }
    }

    [Fact]
    public void LogCutOffAnywhere_KeepsEveryWriteBeforeTheCut()
    {
        const int count = 40, size = 500;
        Fill(count, size);
        byte[] original = File.ReadAllBytes(WalPath);

        for (int length = 0; length < original.Length; length += 211)
        {
            File.WriteAllBytes(WalPath, original[..length]);
            var kept = Recover(WalRecoveryMode.FailIfDamaged);
            Assert.Equal(Enumerable.Range(0, kept.Count), kept);
            Assert.True(kept.Count >= length / (size + 50) - 1, $"lost writes before the cut at {length}");

            using (var wal = new WriteAheadLog(WalPath)) wal.AppendPut(K(5000), V(5000));
            Assert.Equal([.. kept, 5000], Recover(WalRecoveryMode.FailIfDamaged));
        }
    }

    [Fact]
    public void HoleInAWriteThatNeverCompleted_IsRemovedWithoutAnError()
    {
        // A power loss can leave later blocks of an unfinished flush on the drive but not earlier ones.
        long completed;
        using (var wal = new WriteAheadLog(WalPath, WalSyncMode.Fsync))
        {
            wal.AppendPut(K(1), V(1));
            completed = new FileInfo(WalPath).Length;
            for (int i = 2; i < 100; i++) wal.Append([(WalEntryType.Put, K(i), V(i, 1000))]);
            wal.Flush();
        }
        using (var f = new FileStream(WalPath, FileMode.Open))
        {
            f.Position = BlockSize;
            f.Write(new byte[BlockSize]);
        }

        using var db = new PithosDb(_dir);
        Assert.True(db.TryGet(K(1), out _));
        Assert.False(db.TryGet(K(99), out _), "a write after the hole was kept");
        Assert.True(completed < BlockSize);
    }

    [Fact]
    public void SkipDamaged_NeverAppliesPartOfABatch()
    {
        using (var db = new PithosDb(_dir))
        {
            db.Put(K(0), V(0));
            var batch = new WriteBatch();
            for (int i = 1; i <= 50; i++) batch.Put(K(i), V(i, 1000));
            db.Write(batch);
            db.Put(K(51), V(51));
        }
        Damage(3 * BlockSize + 100);

        using var reopened = new PithosDb(_dir, Skip);
        Assert.Equal([K(0), K(51)], reopened.Scan().Select(e => e.key));
    }

    [Fact]
    public void LogStoredAsAValue_IsNotMistakenForRecords()
    {
        Fill(20);
        byte[] inner = File.ReadAllBytes(WalPath);
        File.Delete(WalPath);
        using (var db = new PithosDb(_dir))
        {
            db.Put(K(100), inner);
            db.Put(K(101), V(101));
        }
        Damage(WalReader.FileHeader.Length + 4); // the length of the first fragment

        using var reopened = new PithosDb(_dir, Skip);
        Assert.Equal([K(101)], reopened.Scan().Select(e => e.key));
    }

    // ── Logs written by 2.1.1 and earlier ─────────────────────────────────────

    private static byte[] LegacyPut(byte[] key, byte[] value)
    {
        byte[] body = [1, .. Int(key.Length), .. key, .. Int(value.Length), .. value];
        return [.. body, .. Crc(body)];
    }

    private static byte[] LegacyBatch(params (byte[] Key, byte[] Value)[] puts)
    {
        byte[] payload = [.. puts.SelectMany(p => (byte[])[1, .. Int(p.Key.Length), .. p.Key, .. Int(p.Value.Length), .. p.Value])];
        return [3, .. Int(payload.Length), .. payload, .. Crc(payload)];
    }

    private static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Crc(byte[] data) => BitConverter.GetBytes(Crc32.HashToUInt32(data));

    [Theory]
    [InlineData(WalSyncMode.OsBuffer)]
    [InlineData(WalSyncMode.Fsync)]
    public void LegacyLog_IsReadAndConverted(WalSyncMode mode)
    {
        var options = new PithosOptions { WalSyncMode = mode };
        byte[] log = [.. Enumerable.Range(0, 500).SelectMany(i => LegacyPut(K(i), V(i)))];
        File.WriteAllBytes(WalPath, [.. log, .. LegacyBatch((K(500), V(500)), (K(501), V(501))), 1, 5, 0]); // torn tail

        using (var db = new PithosDb(_dir, options))
        {
            Assert.Empty(Missing(db, 502));
            db.Put(K(502), V(502));
        }
        Assert.False(File.Exists(WalPath + ".tmp"));
        using var reopened = new PithosDb(_dir, options);
        Assert.Empty(Missing(reopened, 503));
    }

    [Fact]
    public void FileHeader_IsABatchWithAnInvalidKeyLengthToEarlierVersions()
    {
        // Earlier versions throw on this, and so never cut off the rest of the log.
        Fill(1);
        byte[] log = File.ReadAllBytes(WalPath);
        Assert.Equal(3, log[0]);
        int length = BinaryPrimitives.ReadInt32LittleEndian(log.AsSpan(1));
        byte[] payload = log[5..(5 + length)];
        Assert.Equal(Crc(payload), log[(5 + length)..(9 + length)]);
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(1)));
    }

    // ── Failed writes and background flushes ──────────────────────────────────

    [Theory]
    [InlineData(WalSyncMode.OsBuffer)]
    [InlineData(WalSyncMode.AppBuffer)]
    [InlineData(WalSyncMode.Periodic)]
    public void FailedWrite_LeavesNoTraceAndLaterWritesSurvive(WalSyncMode mode)
    {
        using (var wal = new WriteAheadLog(WalPath, mode))
        {
            wal.AppendPut(K(1), V(1));
            wal.Append([(WalEntryType.Put, K(2), V(2, 20_000))]);
            Assert.Throws<IOException>(() => wal.Flush(() => throw new IOException("disk full")));
            wal.AppendPut(K(3), V(3));
        }
        Assert.Equal([K(1), K(3)], WriteAheadLog.Replay(WalPath).Select(e => e.key));
    }

    [Theory]
    [InlineData(WalSyncMode.OsBuffer)]
    [InlineData(WalSyncMode.AppBuffer)]
    public void WriteRejectedByTheOs_LeavesNoTraceAndLaterWritesSurvive(WalSyncMode mode)
    {
        if (!OperatingSystem.IsWindows()) return; // file locks don't block writes elsewhere

        using (var db = new PithosDb(_dir, new PithosOptions { WalSyncMode = mode }))
        {
            db.Put(K(0), V(0));
            using (var other = new FileStream(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                other.Lock(100, 1 << 20);
                var batch = new WriteBatch();
                batch.Put(K(1000), V(1000, 20_000));
                batch.Put(K(1001), V(1001, 20_000));
                Assert.ThrowsAny<IOException>(() => db.Write(batch));
                other.Unlock(100, 1 << 20);
            }
            for (int i = 1; i < 100; i++) db.Put(K(i), V(i));
        }

        using var reopened = new PithosDb(_dir);
        Assert.Empty(Missing(reopened, 100));
        Assert.False(reopened.TryGet(K(1000), out _));
    }

    [Fact]
    public void Periodic_FlushingWhileWriting_LosesNothing()
    {
        var options = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = 1 };
        const int count = 50_000;
        using (var db = new PithosDb(_dir, options))
            for (int i = 0; i < count; i++) db.Put(K(i), K(i));

        using var reopened = new PithosDb(_dir, options);
        Assert.Equal(count, reopened.Scan().Count());
    }
}
