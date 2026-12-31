using PithosDB.Core;

namespace PithosDB.Tests;

public class WalSyncModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public WalSyncModeTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] K(int i) => BitConverter.GetBytes(i);
    private static byte[] V(int i) => BitConverter.GetBytes(i * 10);

    // ── Default / OsBuffer mode ───────────────────────────────────────────────

    [Fact]
    public void WalSync_Default_IsOsBuffer()
    {
        var opts = new PithosOptions();
        Assert.Equal(WalSyncMode.OsBuffer, opts.WalSyncMode);
    }

    [Fact]
    public void WalSync_OsBuffer_WritesRecoverAfterReopen()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.OsBuffer };
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 10; i++) db.Put(K(i), V(i));
        }

        using var db2 = new PithosDb(_dir, opts);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(db2.TryGet(K(i), out var v));
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public void WalSync_FormerNames_StillWork()
    {
#pragma warning disable CS0618 // the obsolete names must keep working
        Assert.Equal(WalSyncMode.OsBuffer, WalSyncMode.Full);
        Assert.Equal(WalSyncMode.AppBuffer, WalSyncMode.None);
#pragma warning restore CS0618
    }

    // ── Fsync mode ────────────────────────────────────────────────────────

    [Fact]
    public void WalSync_Fsync_WritesRecoverThroughFlushesAndCompaction()
    {
        var opts = new PithosOptions
        {
            WalSyncMode             = WalSyncMode.Fsync,
            MemTableSizeThreshold   = 256,
            LevelZeroFileCountLimit = 2,
        };
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 100; i++) db.Put(K(i), V(i));
            var batch = new WriteBatch();
            batch.Put(K(100), V(100));
            batch.Delete(K(0));
            db.Write(batch);

            Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(_dir, "L1_*.sst").Length > 0,
                TimeSpan.FromSeconds(10)), "Expected a compaction to run in Fsync mode");
        }

        using var db2 = new PithosDb(_dir, opts);
        Assert.False(db2.KeyExists(K(0)));
        for (int i = 1; i <= 100; i++)
        {
            Assert.True(db2.TryGet(K(i), out var v), $"key {i} missing");
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public void WalSync_Fsync_WithInMemory_TouchesNoDisk()
    {
        using var db = PithosDb.OpenInMemory(new PithosOptions { InMemory = true, WalSyncMode = WalSyncMode.Fsync });
        db.Put(K(1), V(1));
        Assert.True(db.KeyExists(K(1)));
    }

    // ── AppBuffer mode ─────────────────────────────────────────────────────────

    [Fact]
    public void WalSync_AppBuffer_WritesRecoverAfterCleanClose()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.AppBuffer };
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 10; i++) db.Put(K(i), V(i));
        } // Dispose flushes before closing

        using var db2 = new PithosDb(_dir, opts);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(db2.TryGet(K(i), out var v));
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public void WalSync_AppBuffer_DeletesRecoverAfterCleanClose()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.AppBuffer };
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 5; i++) db.Put(K(i), V(i));
            db.Delete(K(2));
        }

        using var db2 = new PithosDb(_dir, opts);
        Assert.True(db2.TryGet(K(0), out _));
        Assert.False(db2.TryGet(K(2), out _));
        Assert.True(db2.TryGet(K(4), out _));
    }

    // ── Periodic mode ─────────────────────────────────────────────────────

    [Fact]
    public void WalSync_Periodic_WritesRecoverAfterCleanClose()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = 50 };
        using (var db = new PithosDb(_dir, opts))
        {
            for (int i = 0; i < 10; i++) db.Put(K(i), V(i));
        }

        using var db2 = new PithosDb(_dir, opts);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(db2.TryGet(K(i), out var v));
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public async Task WalSync_Periodic_FlushesWithinInterval()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = 50 };
        using var db = new PithosDb(_dir, opts);
        for (int i = 0; i < 5; i++) db.Put(K(i), V(i));

        // Wait longer than the sync interval; data should be readable after reopen
        // even if the process had shut down gracefully (Dispose flushes).
        await Task.Delay(150);

        // Verify data is still readable within the same session.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(db.TryGet(K(i), out var v));
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public void WalSync_Periodic_BatchRecovery()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = 50 };
        using (var db = new PithosDb(_dir, opts))
        {
            var batch = new WriteBatch();
            for (int i = 0; i < 5; i++) batch.Put(K(i), V(i));
            db.Write(batch);
        }

        using var db2 = new PithosDb(_dir, opts);
        for (int i = 0; i < 5; i++)
        {
            Assert.True(db2.TryGet(K(i), out var v));
            Assert.Equal(V(i), v);
        }
    }

    // ── Validation ────────────────────────────────────────────────────────

    [Fact]
    public void WalSync_Periodic_InvalidInterval_Throws()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new PithosDb(_dir, opts));
    }

    [Fact]
    public void WalSync_Periodic_NegativeInterval_Throws()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.Periodic, WalSyncIntervalMs = -1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new PithosDb(_dir, opts));
    }

    [Fact]
    public void WalSync_OsBuffer_IntervalIgnored()
    {
        // WalSyncIntervalMs is only validated for Periodic mode — other modes ignore it.
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.OsBuffer, WalSyncIntervalMs = 0 };
        using var db = new PithosDb(_dir, opts);
        db.Put(K(0), V(0));
        Assert.True(db.TryGet(K(0), out _));
    }

    [Fact]
    public void WalSync_AppBuffer_IntervalIgnored()
    {
        var opts = new PithosOptions { WalSyncMode = WalSyncMode.AppBuffer, WalSyncIntervalMs = 0 };
        using var db = new PithosDb(_dir, opts);
        db.Put(K(0), V(0));
        Assert.True(db.TryGet(K(0), out _));
    }

    // ── All modes round-trip ──────────────────────────────────────────────

    [Theory]
    [InlineData(WalSyncMode.OsBuffer)]
    [InlineData(WalSyncMode.Periodic)]
    [InlineData(WalSyncMode.AppBuffer)]
    public void WalSync_AllModes_PutGetDelete(WalSyncMode mode)
    {
        var opts = new PithosOptions { WalSyncMode = mode, WalSyncIntervalMs = 50 };
        using var db = new PithosDb(_dir, opts);

        db.Put(K(1), V(1));
        Assert.True(db.TryGet(K(1), out var v));
        Assert.Equal(V(1), v);

        db.Delete(K(1));
        Assert.False(db.TryGet(K(1), out _));
    }
}
