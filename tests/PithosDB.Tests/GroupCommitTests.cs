using PithosDB.Core;

namespace PithosDB.Tests;

/// <summary>
/// Pauses the first WAL flush so that later writers pile up behind it, which makes the contents
/// of the second group predictable.
/// </summary>
public class GroupCommitTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly ManualResetEventSlim _firstFlushStarted = new();
    private readonly ManualResetEventSlim _releaseFirstFlush = new();
    private int _flushes;

    public GroupCommitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _releaseFirstFlush.Set();
        Directory.Delete(_dir, recursive: true);
    }

    private static byte[] K(int i) => BitConverter.GetBytes(i);
    private static byte[] V(int i) => BitConverter.GetBytes(i * 10);

    private PithosDb Open(ICompactionFilter? filter = null) =>
        new(_dir, new PithosOptions { WalSyncMode = WalSyncMode.Fsync, CompactionFilter = filter });

    private static Task<T> OnThread<T>(Func<T> f) =>
        Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task<bool> PutOnThread(PithosDb db, int i) =>
        OnThread(() => { db.Put(K(i), V(i)); return true; });

    // Starts a write of key 0 and returns once it is paused in its flush.
    private async Task<Task> PauseFirstFlush(PithosDb db, Action<int>? onFlush = null)
    {
        db.BeforeWalFlush = () =>
        {
            int n = Interlocked.Increment(ref _flushes);
            if (n == 1) { _firstFlushStarted.Set(); Assert.True(_releaseFirstFlush.Wait(Timeout)); }
            onFlush?.Invoke(n);
        };
        var first = PutOnThread(db, 0);
        Assert.True(await Task.Run(() => _firstFlushStarted.Wait(Timeout)));
        return first;
    }

    private static void WaitForQueue(PithosDb db, int count) =>
        Assert.True(SpinWait.SpinUntil(() => db.QueuedWrites == count, Timeout), $"Expected {count} queued writes");

    [Fact]
    public async Task WritersThatArriveDuringAFlush_ShareTheNextOne()
    {
        using (var db = Open())
        {
            var first = await PauseFirstFlush(db);
            var rest = Enumerable.Range(1, 20).Select(i => PutOnThread(db, i)).ToArray();
            WaitForQueue(db, 20);

            _releaseFirstFlush.Set();
            await first.WaitAsync(Timeout);
            await Task.WhenAll(rest).WaitAsync(Timeout);
            Assert.Equal(2, _flushes);
        }

        using var reopened = Open();
        for (int i = 0; i <= 20; i++)
        {
            Assert.True(reopened.TryGet(K(i), out var v), $"key {i} missing");
            Assert.Equal(V(i), v);
        }
    }

    [Fact]
    public async Task ReadersDuringAFlush_AreNotBlockedAndDoNotSeeTheWrite()
    {
        using var db = Open();
        var first = await PauseFirstFlush(db);

        Assert.False(await OnThread(() => db.KeyExists(K(0))).WaitAsync(Timeout));

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        Assert.True(db.KeyExists(K(0)));
    }

    [Fact]
    public async Task FailedFlush_FailsEveryWriterInTheGroupAndRefusesMoreWrites()
    {
        using (var db = Open())
        {
            var first = await PauseFirstFlush(db, n => { if (n == 2) throw new IOException("disk gone"); });
            var rest = Enumerable.Range(1, 5).Select(i => PutOnThread(db, i)).ToArray();
            WaitForQueue(db, 5);

            _releaseFirstFlush.Set();
            await first.WaitAsync(Timeout);
            foreach (var write in rest)
                Assert.Equal("disk gone", (await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(Timeout))).Message);

            for (int i = 1; i <= 5; i++) Assert.False(db.KeyExists(K(i)), "a failed write became visible");
            Assert.Throws<IOException>(() => db.Put(K(6), V(6)));
            Assert.True(db.KeyExists(K(0)));
        }

        using var reopened = Open();
        Assert.True(reopened.KeyExists(K(0)));
        reopened.Put(K(6), V(6));
        Assert.True(reopened.KeyExists(K(6)));
    }

    [Fact]
    public async Task CompareAndSwapsInOneGroup_SeeEachOther()
    {
        using var db = Open();
        var first = await PauseFirstFlush(db);
        var inserts = Enumerable.Range(1, 10)
            .Select(i => OnThread(() => db.CompareAndSwap(K(99), null, V(i)))).ToArray();
        WaitForQueue(db, 10);

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        var results = await Task.WhenAll(inserts).WaitAsync(Timeout);

        Assert.Single(results, true);
        Assert.True(db.TryGet(K(99), out var value));
        Assert.Equal(V(Array.IndexOf(results, true) + 1), value);
    }

    [Fact]
    public async Task ConflictingTransactionsInOneGroup_OnlyOneCommits()
    {
        using var db = Open();
        db.Put(K(99), V(1));
        var first = await PauseFirstFlush(db);
        var commits = Enumerable.Range(1, 5).Select(i =>
        {
            var tx = db.BeginTransaction();
            tx.TryGet(K(99), out _);
            tx.Put(K(99), V(100 + i));
            return OnThread(() =>
            {
                try { tx.Commit(); return true; }
                catch (TransactionConflictException) { return false; }
            });
        }).ToArray();
        WaitForQueue(db, 5);

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        Assert.Single(await Task.WhenAll(commits).WaitAsync(Timeout), true);
    }

    [Fact]
    public async Task ConditionThatThrows_FailsOnlyItsOwnWrite()
    {
        using var db = Open(new ThrowingFilter(K(99)));
        db.Put(K(99), V(1));
        var first = await PauseFirstFlush(db);
        var bad = OnThread(() => db.CompareAndSwap(K(99), V(1), V(2)));
        var good = PutOnThread(db, 1);
        WaitForQueue(db, 2);

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        await good.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bad.WaitAsync(Timeout));
        Assert.True(db.KeyExists(K(1)));
    }

    private sealed class ThrowingFilter(byte[] badKey) : ICompactionFilter
    {
        public bool ShouldKeep(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) =>
            key.SequenceEqual(badKey) ? throw new InvalidOperationException("bad filter") : true;
    }

    [Theory]
    [InlineData(WalSyncMode.Fsync)]
    [InlineData(WalSyncMode.OsBuffer)]
    public async Task ConcurrentIncrements_AcrossMemTableFlushes_LoseNothing(WalSyncMode mode)
    {
        const int threads = 8, perThread = 50;
        var opts = new PithosOptions { WalSyncMode = mode, MemTableSizeThreshold = 256, LevelZeroFileCountLimit = 2 };
        using (var db = new PithosDb(_dir, opts))
        {
            db.Put(K(-1), K(0));
            await Task.WhenAll(Enumerable.Range(0, threads).Select(t => OnThread(() =>
            {
                for (int i = 0; i < perThread; i++)
                {
                    db.Put(K(t * perThread + i), V(i));
                    while (true)
                    {
                        db.TryGet(K(-1), out var now);
                        if (db.CompareAndSwap(K(-1), now, K(BitConverter.ToInt32(now!) + 1))) break;
                    }
                }
                return true;
            }))).WaitAsync(TimeSpan.FromSeconds(60));
        }

        using var reopened = new PithosDb(_dir, opts);
        Assert.True(reopened.TryGet(K(-1), out var total));
        Assert.Equal(threads * perThread, BitConverter.ToInt32(total!));
        for (int i = 0; i < threads * perThread; i++) Assert.True(reopened.KeyExists(K(i)), $"key {i} missing");
    }

    // ── Async writes ──────────────────────────────────────────────────────

    [Fact]
    public async Task AsyncWritesFromOneThread_ShareAFlushAndKeepTheirOrder()
    {
        using var db = Open();
        var first = await PauseFirstFlush(db);

        // Returning from these calls at all shows that they don't block on the paused flush.
        var writes = new List<Task>();
        for (int i = 1; i <= 1000; i++)
        {
            writes.Add(db.PutAsync(K(i), V(i)));
            writes.Add(db.PutAsync(K(-1), V(i)));
        }
        var delete = db.DeleteAsync(K(1));
        var swap = db.CompareAndSwapAsync(K(-1), V(1000), V(7));
        var staleSwap = db.CompareAndSwapAsync(K(-1), V(1000), V(8));
        Assert.Equal(2003, db.QueuedWrites);
        Assert.DoesNotContain(writes, w => w.IsCompleted);

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        await Task.WhenAll(writes).WaitAsync(Timeout);
        await delete.WaitAsync(Timeout);
        Assert.True(await swap.WaitAsync(Timeout));
        Assert.False(await staleSwap.WaitAsync(Timeout));
        Assert.Equal(2, _flushes);
        Assert.False(db.KeyExists(K(1)));
        Assert.True(db.TryGet(K(-1), out var last));
        Assert.Equal(V(7), last);
    }

    [Fact]
    public async Task FailedFlush_FailsAsyncWrites()
    {
        using var db = Open();
        var first = await PauseFirstFlush(db, n => { if (n == 2) throw new IOException("disk gone"); });
        var writes = Enumerable.Range(1, 5).Select(i => db.PutAsync(K(i), V(i))).ToArray();

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        foreach (var write in writes)
            await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(Timeout));
        Assert.False(db.KeyExists(K(1)));
    }

    [Fact]
    public async Task ConflictingAsyncCommits_OnlyOneSucceeds()
    {
        using var db = Open();
        db.Put(K(99), V(1));
        var first = await PauseFirstFlush(db);
        var commits = Enumerable.Range(1, 5).Select(i =>
        {
            var tx = db.BeginTransaction();
            tx.TryGet(K(99), out _);
            tx.Put(K(99), V(100 + i));
            return tx.CommitAsync();
        }).ToArray();

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        await commits[0].WaitAsync(Timeout);
        foreach (var commit in commits.Skip(1))
            await Assert.ThrowsAsync<TransactionConflictException>(() => commit.WaitAsync(Timeout));
    }

    [Fact]
    public async Task LargeAsyncBacklog_IsSplitIntoSeveralGroups()
    {
        using var db = Open();
        var first = await PauseFirstFlush(db);
        // Three of these fit under the 1 MB group limit, so nine need three groups.
        var writes = Enumerable.Range(1, 9).Select(i => db.PutAsync(K(i), new byte[300 * 1024])).ToList();
        writes.Add(db.PutAsync(K(10), new byte[2 * 1024 * 1024])); // over the limit by itself
        var blocking = PutOnThread(db, 11);                        // waits through several groups
        WaitForQueue(db, 11);

        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        await Task.WhenAll(writes).WaitAsync(Timeout);
        await blocking.WaitAsync(Timeout);
        Assert.Equal(1 + 3 + 1 + 1, _flushes);
        for (int i = 0; i <= 11; i++) Assert.True(db.KeyExists(K(i)), $"key {i} missing");
    }

    [Fact]
    public async Task Dispose_CommitsQueuedWritesAndRefusesNewOnes()
    {
        var db = Open();
        var first = await PauseFirstFlush(db);
        var writes = Enumerable.Range(1, 100).Select(i => db.PutAsync(K(i), V(i))).ToArray();
        var dispose = OnThread(() => { db.Dispose(); return true; });

        Assert.True(SpinWait.SpinUntil(() => db.PutAsync(K(500), V(500)).IsFaulted, Timeout));
        Assert.False(dispose.IsCompleted);
        _releaseFirstFlush.Set();
        await first.WaitAsync(Timeout);
        await dispose.WaitAsync(Timeout);
        await Task.WhenAll(writes).WaitAsync(Timeout);
        Assert.Throws<ObjectDisposedException>(() => db.Put(K(501), V(501)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.PutAsync(K(501), V(501)));

        using var reopened = Open();
        for (int i = 0; i <= 100; i++) Assert.True(reopened.KeyExists(K(i)), $"key {i} missing");
        Assert.False(reopened.KeyExists(K(501)));
    }

    [Fact]
    public async Task CancelledToken_DoesNotWrite()
    {
        using var db = Open();
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<TaskCanceledException>(() => db.PutAsync(K(1), V(1), cancelled));

        using var tx = db.BeginTransaction();
        tx.Put(K(1), V(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.CommitAsync(cancelled));
        Assert.False(db.KeyExists(K(1)));
        await tx.CommitAsync(); // still usable after a cancelled attempt
        Assert.True(db.KeyExists(K(1)));
    }

    [Fact]
    public async Task MixedBlockingAndAsyncWriters_AllComplete()
    {
        var opts = new PithosOptions { MemTableSizeThreshold = 4096 };
        using var db = new PithosDb(_dir, opts);
        var blocking = Enumerable.Range(0, 4).Select(t => OnThread(() =>
        {
            for (int i = 0; i < 1000; i++) db.Put(K(t * 1000 + i), V(i));
            return true;
        }));
        var async = Enumerable.Range(4, 4).Select(async t =>
        {
            for (int i = 0; i < 1000; i++)
            {
                var write = db.PutAsync(K(t * 1000 + i), V(i));
                if (i % 7 == 0) await write;
            }
            await db.PutAsync(K(t * 1000), V(0));
            return true;
        });
        await Task.WhenAll(blocking.Concat(async)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(8000, db.Scan().Count());
    }
}
