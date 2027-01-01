using System.IO.Hashing;
using System.Text;
using PithosDB.Core;
using PithosDB.Core.Storage;

namespace PithosDB.Tests;

/// <summary>A database folder can be moved, renamed or copied without losing data.</summary>
public class RelocationTests : IDisposable
{
    private const int KeyCount = 200;

    private static readonly PithosOptions Options = new() { MemTableSizeThreshold = 1024 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly string _dir;

    public RelocationTests()
    {
        _dir = Path.Combine(_root, "db");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void MovedFolder_KeepsData()
    {
        Fill(_dir);
        string moved = Path.Combine(_root, "moved");
        Directory.Move(_dir, moved);

        AssertHasAllData(moved);
        AssertHasAllData(moved); // and again, in case the first open deleted files it was reading
    }

    [Fact]
    public void SameFolder_OpenedByADifferentSpelling_KeepsData()
    {
        Fill(_dir);

        AssertHasAllData(Path.Combine(_root, ".", "db"));
        AssertHasAllData(_dir);
    }

    [Fact]
    public void CopiedFolder_DoesNotDependOnOrChangeTheOriginal()
    {
        Fill(_dir);
        string copy = Path.Combine(_root, "copy");
        CopyFolder(_dir, copy);
        var originalFiles = SstNames(_dir);

        // Overwrite everything in the copy, which also makes it compact.
        using (var db = new PithosDb(copy, Options))
            for (int i = 0; i < KeyCount; i++) db.Put(Key(i), new byte[32]);

        Assert.Equal(originalFiles, SstNames(_dir));
        AssertHasAllData(_dir);

        Directory.Delete(_dir, recursive: true);
        using (var db = new PithosDb(copy, Options))
            for (int i = 0; i < KeyCount; i++)
            {
                Assert.True(db.TryGet(Key(i), out var value), $"key {i} is missing");
                Assert.Equal(new byte[32], value);
            }
    }

    [Theory]
    [InlineData(@"C:\old\place\")]
    [InlineData("/old/place/")]
    [InlineData("")]
    public void Version1Manifest_OfAMovedFolder_KeepsData(string oldFolder)
    {
        Fill(_dir);
        RewriteAsVersion1(_dir, name => oldFolder + name);

        AssertHasAllData(_dir);
        AssertHasAllData(_dir);
    }

    // PithosDB 2.0.0 and earlier opened a copied folder by using the original's files and deleting
    // the copies, which left the copy's manifest listing files that are only in the original folder.
    [Fact]
    public void Version1Manifest_ListingFilesInAnotherFolder_BringsThemIn()
    {
        Fill(_dir);
        string other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        foreach (var name in SstNames(_dir))
            File.Move(Path.Combine(_dir, name), Path.Combine(other, name));
        RewriteAsVersion1(_dir, name => Path.Combine(other, name));
        var otherFiles = SstNames(other);

        AssertHasAllData(_dir);
        Assert.Equal(otherFiles, SstNames(other));

        Directory.Delete(other, recursive: true);
        AssertHasAllData(_dir);
    }

    private static byte[] Key(int i) => BitConverter.GetBytes(i);

    private static byte[] Value(int i) => Encoding.UTF8.GetBytes($"value-{i}-{new string('x', 32)}");

    private static void Fill(string dir)
    {
        using (var db = new PithosDb(dir, Options))
            for (int i = 0; i < KeyCount; i++) db.Put(Key(i), Value(i));
        Assert.NotEmpty(SstNames(dir));
    }

    private static void AssertHasAllData(string dir)
    {
        using var db = new PithosDb(dir, Options);
        for (int i = 0; i < KeyCount; i++)
        {
            Assert.True(db.TryGet(Key(i), out var value), $"key {i} is missing");
            Assert.Equal(Value(i), value);
        }
    }

    private static List<string> SstNames(string dir) =>
        [.. Directory.GetFiles(dir, "*.sst").Select(p => Path.GetFileName(p)).Order()];

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var path in Directory.GetFiles(from))
            File.Copy(path, Path.Combine(to, Path.GetFileName(path)));
    }

    /// <summary>Replaces the manifest with one in the format PithosDB 2.0.0 wrote, which held full paths.</summary>
    private static void RewriteAsVersion1(string dir, Func<string, string> recordedPath)
    {
        Assert.True(new Manifest(dir).TryRead(out var levels));

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x50544853u);
        bw.Write(1);
        bw.Write(levels.Count);
        foreach (var level in levels)
        {
            bw.Write(level.Count);
            foreach (var path in level)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(recordedPath(Path.GetFileName(path)));
                bw.Write(bytes.Length);
                bw.Write(bytes);
            }
        }
        bw.Write(Crc32.HashToUInt32(ms.ToArray()));
        File.WriteAllBytes(Path.Combine(dir, "MANIFEST"), ms.ToArray());
    }
}
