using System.Text;
using PithosDB.Core;
using PithosDB.Core.Storage;

namespace PithosDB.Tests;

/// <summary>Missing SSTables, and SSTables whose bloom filter, index or footer is damaged.</summary>
public class DataFileDamageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public DataFileDamageTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "test.sst");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] K(int i) => Encoding.UTF8.GetBytes($"key{i:D5}");
    private static byte[] V(int i) => Encoding.UTF8.GetBytes($"value-{i}-{new string('x', 60)}");

    // ── Damaged bloom filter, index and footer ────────────────────────────────

    private const int Count = 200; // four data blocks

    private void WriteTable(CompressionKind compression = CompressionKind.None) =>
        SSTableWriter.Write(_path, Enumerable.Range(0, Count)
            .Select(i => new KeyValuePair<byte[], byte[]?>(K(i), i % 10 == 0 ? null : V(i))), compression: compression);

    private long BloomOffset(byte[] file) => BitConverter.ToInt64(file, file.Length - 16);

    // Files from 2.2.0 and earlier are the same except that they have no checksum.
    private void RemoveChecksum()
    {
        byte[] file = File.ReadAllBytes(_path);
        File.WriteAllBytes(_path, [.. file[..^24], .. file[^16..]]);
    }

    private void Flip(long offset)
    {
        using var f = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite);
        f.Position = offset;
        int b = f.ReadByte();
        f.Position = offset;
        f.WriteByte((byte)(b ^ 1));
    }

    private void AssertEverythingReadable()
    {
        using var reader = new SSTableReader(_path);
        for (int i = 0; i < Count; i++)
        {
            Assert.True(reader.TryGet(K(i), out var value), $"key {i} is hidden");
            Assert.Equal(i % 10 == 0 ? null : V(i), value);
        }
        Assert.Equal(Count, reader.ReadAllEntries().Count());
        Assert.InRange(reader.ApproximateKeyCount(null, null), 2, 20);
    }

    [Fact]
    public void DamageToAnyByteAfterTheData_IsRepairedOrReported()
    {
        WriteTable();
        byte[] original = File.ReadAllBytes(_path);
        long bloom = BloomOffset(original), index = BitConverter.ToInt64(original, original.Length - 8);
        for (long offset = bloom; offset < original.Length; offset++)
        {
            // The filter itself is one byte per bit, so a sample of it is enough.
            if (offset >= bloom + 8 && offset < index && offset % 29 != 0) continue;
            Flip(offset);
            // Only the offset where the data ends is needed for the repair.
            if (offset >= original.Length - 16 && offset < original.Length - 8)
                Assert.Throws<InvalidDataException>(() => new SSTableReader(_path));
            else
                AssertEverythingReadable();
            Flip(offset);
        }
        Assert.Equal(original, File.ReadAllBytes(_path));
    }

    [Fact]
    public void ErasedBloomFilter_IsRebuilt()
    {
        WriteTable(CompressionKind.Lz4);
        byte[] file = File.ReadAllBytes(_path);
        long bloom = BloomOffset(file);
        Array.Clear(file, (int)bloom, 500);
        File.WriteAllBytes(_path, file);
        AssertEverythingReadable();
    }

    [Fact]
    public void DataEndMovedToAnEarlierBlock_IsReported()
    {
        WriteTable();
        byte[] file = File.ReadAllBytes(_path);
        int secondBlock = 9 + BitConverter.ToInt32(file, 1);
        BitConverter.GetBytes((long)secondBlock).CopyTo(file, file.Length - 16);
        File.WriteAllBytes(_path, file);
        Assert.Throws<InvalidDataException>(() => new SSTableReader(_path));
    }

    [Fact]
    public void DamagedFilterAndData_IsReported()
    {
        WriteTable();
        Flip(BloomOffset(File.ReadAllBytes(_path)) + 20);
        Flip(5000); // in the second data block
        Assert.Throws<InvalidDataException>(() => new SSTableReader(_path));
        File.Delete(_path); // the failed reader has let go of the file
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(23)]
    public void FileCutShort_IsReported(int length)
    {
        WriteTable();
        File.WriteAllBytes(_path, File.ReadAllBytes(_path)[..length]);
        Assert.Throws<InvalidDataException>(() => new SSTableReader(_path));
    }

    [Fact]
    public void FileWithoutChecksum_IsReadable()
    {
        WriteTable();
        RemoveChecksum();
        AssertEverythingReadable();
    }

    // ── Missing files ─────────────────────────────────────────────────────────

    private static readonly PithosOptions Small = new() { MemTableSizeThreshold = 2000, LevelZeroFileCountLimit = 100 };
    private static readonly PithosOptions SmallIgnoring =
        new() { MemTableSizeThreshold = 2000, LevelZeroFileCountLimit = 100, IgnoreMissingFiles = true };

    private string FillAndHideOneFile(string db)
    {
        using (var open = new PithosDb(db, Small))
            for (int i = 0; i < 300; i++) open.Put(K(i), V(i));
        string file = Directory.GetFiles(db, "*.sst")[1];
        string hidden = Path.Combine(_dir, Path.GetFileName(file));
        File.Move(file, hidden);
        return hidden;
    }

    private static int Readable(PithosDb db) => Enumerable.Range(0, 300).Count(i => db.KeyExists(K(i)));

    [Fact]
    public void MissingFile_RefusesToOpenUntilItIsRestored()
    {
        string db = Path.Combine(_dir, "db");
        string hidden = FillAndHideOneFile(db);
        var before = Directory.GetFiles(db).ToDictionary(f => f, File.ReadAllBytes);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ex = Assert.Throws<InvalidDataException>(() => new PithosDb(db, Small));
            Assert.Contains(Path.GetFileName(hidden), ex.Message);
            Assert.Contains("IgnoreMissingFiles", ex.Message);
        }
        Assert.Equal(before, Directory.GetFiles(db).ToDictionary(f => f, File.ReadAllBytes));

        File.Move(hidden, Path.Combine(db, Path.GetFileName(hidden)));
        using var restored = new PithosDb(db, Small);
        Assert.Equal(300, Readable(restored));
    }

    [Fact]
    public void IgnoreMissingFiles_KeepsTheRestAndAcceptsTheLoss()
    {
        string db = Path.Combine(_dir, "db");
        FillAndHideOneFile(db);
        int kept;
        using (var open = new PithosDb(db, SmallIgnoring))
        {
            kept = Readable(open);
            Assert.InRange(kept, 200, 299);
        }
        using var reopened = new PithosDb(db, Small); // the default accepts it from now on
        Assert.Equal(kept, Readable(reopened));
    }
}
