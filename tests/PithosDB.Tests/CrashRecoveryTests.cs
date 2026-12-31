using PithosDB.Core;

namespace PithosDB.Tests;

/// <summary>Recreates the on-disk state a crash leaves behind, then reopens the database.</summary>
public class CrashRecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public CrashRecoveryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WalPath => Path.Combine(_dir, "wal.log");

    private static byte[] K(int i) => BitConverter.GetBytes(i);
    private static byte[] V(int i) => BitConverter.GetBytes(i * 10);

    private void AppendToWal(params byte[] bytes)
    {
        using var f = new FileStream(WalPath, FileMode.Append);
        f.Write(bytes);
    }

    public static TheoryData<byte[]> DamagedTails => new()
    {
        new byte[] { 1, 5, 0, 0, 0, 120 },                      // Put cut off inside its key
        new byte[] { 1, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0 },   // Put with a negative key length
        new byte[] { 3, 0xFF, 0xFF, 0xFF, 0x7F, 0, 0, 0, 0 },   // Batch with a huge payload length
        new byte[] { 3, 0xFE, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0 },   // Batch with a negative payload length
        new byte[64],                                           // zero-filled, as after a power loss
    };

    [Theory, MemberData(nameof(DamagedTails))]
    public void WritesAfterRecoveringDamagedWal_SurviveNextReopen(byte[] tail)
    {
        using (var db = new PithosDb(_dir)) db.Put(K(1), V(1));
        AppendToWal(tail);

        using (var db = new PithosDb(_dir)) db.Put(K(2), V(2));

        using var reopened = new PithosDb(_dir);
        Assert.True(reopened.TryGet(K(1), out var v1));
        Assert.Equal(V(1), v1);
        Assert.True(reopened.TryGet(K(2), out var v2), "write made after recovery was lost");
        Assert.Equal(V(2), v2);
    }

    [Theory]
    [InlineData(WalSyncMode.PageCache)]
    [InlineData(WalSyncMode.Fsync)]
    public void FlushInterruptedBeforeManifestUpdate_LosesNothing(WalSyncMode mode)
    {
        // 32 entries × 8 B = 256 B → one flush per 32 writes.
        var opts = new PithosOptions { MemTableSizeThreshold = 256, WalSyncMode = mode };
        string blocker = Path.Combine(_dir, "MANIFEST.tmp");

        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 32; i++) db.Put(K(i), V(i));

            // Block the next manifest write so the second flush stops part-way.
            Directory.CreateDirectory(blocker);
            Assert.ThrowsAny<Exception>(() =>
            {
                for (int i = 32; i < 64; i++) db.Put(K(i), V(i));
            });
        }
        Directory.Delete(blocker);

        using var reopened = new PithosDb(_dir, opts);
        for (int i = 0; i < 64; i++)
        {
            Assert.True(reopened.TryGet(K(i), out var v), $"key {i} was lost");
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public void OldWalLeftBehindAfterFlush_ReplaysHarmlessly()
    {
        var opts = new PithosOptions { MemTableSizeThreshold = 256 };
        byte[] oldWal;
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 31; i++) db.Put(K(i), V(i));
            using (var f = new FileStream(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                oldWal = new byte[f.Length];
                f.ReadExactly(oldWal);
            }
            db.Put(K(31), V(31)); // flush
        }
        File.WriteAllBytes(WalPath, oldWal);

        using var reopened = new PithosDb(_dir, opts);
        Assert.Equal(32, reopened.Scan().Count());
    }
}
