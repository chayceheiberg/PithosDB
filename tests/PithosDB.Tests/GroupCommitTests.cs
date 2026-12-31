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
}
