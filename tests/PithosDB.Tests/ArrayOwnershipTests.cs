using System.Text;
using PithosDB.Core;

namespace PithosDB.Tests;

/// <summary>Callers can reuse or change any array they pass in or get back without affecting the database.</summary>
public class ArrayOwnershipTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    public static TheoryData<string, bool> Writes()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in new[] { "Put", "PutAsync", "Batch", "CompareAndSwap", "CompareAndSwapAsync", "Transaction" })
        {
            data.Add(write, false);
            data.Add(write, true);
        }
        data.Add("PutTtl", true);
        data.Add("PutTtlAsync", true);
        data.Add("BatchTtl", true);
        return data;
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ChangingArraysAfterAWrite_DoesNotChangeStoredData(string write, bool ttl)
    {
        using var db = Open(ttl);
        db.Put(B("a"), B("1"));
        db.Put(B("c"), B("3"));

        byte[] key = B("b"), value = B("2");
        switch (write)
        {
            case "Put": db.Put(key, value); break;
            case "PutTtl": db.Put(key, value, Ttl); break;
            case "PutAsync": await db.PutAsync(key, value); break;
            case "PutTtlAsync": await db.PutAsync(key, value, Ttl); break;
            case "CompareAndSwap": Assert.True(db.CompareAndSwap(key, null, value)); break;
            case "CompareAndSwapAsync": Assert.True(await db.CompareAndSwapAsync(key, null, value)); break;
            case "Transaction":
                using (var tx = db.BeginTransaction()) { tx.Put(key, value); Scribble(key, value); tx.Commit(); }
                break;
            default: // the arrays are reused before the batch is applied
                var batch = new WriteBatch();
                if (write == "BatchTtl") batch.Put(key, value, Ttl); else batch.Put(key, value);
                Scribble(key, value);
                db.Write(batch);
                break;
        }
        Scribble(key, value);

        // Every key is still found, so the sort order is intact too.
        Assert.Equal(["a=1", "b=2", "c=3"], ["a=" + Get(db, "a"), "b=" + Get(db, "b"), "c=" + Get(db, "c")]);
        Assert.Equal(["a=1", "b=2", "c=3"], ScanAll(db.Scan()));
    }

    [Fact]
    public async Task ReusingOneBufferForQueuedAsyncWrites_StoresEachValue()
    {
        using var release = new ManualResetEventSlim();
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using (var disk = new PithosDb(dir))
            {
                // Hold the first flush so the writes after it wait in the queue.
                disk.BeforeWalFlush = release.Wait;
                byte[] key = new byte[1], value = new byte[1], expected = new byte[1];
                var tasks = new List<Task>();
                for (byte i = 0; i < 20; i++)
                {
                    key[0] = i; value[0] = (byte)(i + 100);
                    tasks.Add(disk.PutAsync(key, value));
                    expected[0] = value[0]; value[0]++;
                    tasks.Add(disk.CompareAndSwapAsync(key, expected, value));
                }
                tasks.Add(disk.DeleteAsync(key));
                key[0] = 255; value[0] = 255; expected[0] = 255;
                release.Set();
                await Task.WhenAll(tasks);
                Check(disk);
            }
            using (var reopened = new PithosDb(dir)) Check(reopened);
        }
        finally { Directory.Delete(dir, recursive: true); }

        static void Check(PithosDb db)
        {
            var entries = db.Scan().ToList();
            Assert.Equal(Enumerable.Range(0, 19), entries.Select(e => (int)e.key[0]));
            Assert.All(entries, e => Assert.Equal(e.key[0] + 101, e.value[0]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingArraysFromReads_DoesNotChangeStoredData(bool ttl)
    {
        using var db = Open(ttl);
        db.Put(B("a"), B("1"));
        db.Put(B("b"), B("2"));
        using var snapshot = db.GetSnapshot();

        Assert.True(db.TryGet(B("a"), out var value)); Scribble(value!);
        Assert.True(snapshot.TryGet(B("a"), out value)); Scribble(value!);
        foreach (var (k, v) in db.Scan().Concat(db.ScanDescending()).Concat(db.ScanPrefix(B("a"))).Concat(snapshot.Scan()))
            Scribble(k, v);

        Assert.Equal(["a=1", "b=2"], ScanAll(db.Scan()));
        Assert.Equal(["a=1", "b=2"], ScanAll(snapshot.Scan()));
        Assert.Equal("1", Get(db, "a"));
        Assert.Equal("2", Get(db, "b"));
    }

    [Fact]
    public void ChangingArraysUsedInATransaction_DoesNotChangeIt()
    {
        using var db = Open(ttl: false);
        db.Put(B("read"), B("1"));

        using var tx = db.BeginTransaction();
        tx.Put(B("w"), B("2"));
        Assert.True(tx.TryGet(B("w"), out var value)); Scribble(value!);
        Assert.True(tx.TryGet(B("w"), out value));
        Assert.Equal(B("2"), value);

        byte[] readKey = B("read");
        Assert.True(tx.TryGet(readKey, out _));
        Scribble(readKey);
        db.Put(B("read"), B("changed"));
        Assert.Throws<TransactionConflictException>(tx.Commit); // it still knows which key was read
    }

    [Fact]
    public async Task NullArrays_AreRejectedBeforeAnythingIsWritten()
    {
        using var db = Open(ttl: false);
        Assert.Throws<ArgumentNullException>(() => db.Put(null!, B("v")));
        Assert.Throws<ArgumentNullException>(() => db.Put(B("k"), null!));
        Assert.Throws<ArgumentNullException>(() => db.Delete(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => db.PutAsync(B("k"), null!));
        Assert.Empty(db.Scan());
    }

    private static PithosDb Open(bool ttl) =>
        PithosDb.OpenInMemory(new PithosOptions { InMemory = true, EnableTtl = ttl });

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static string? Get(PithosDb db, string key) =>
        db.TryGet(B(key), out var value) ? Encoding.UTF8.GetString(value!) : null;

    private static string[] ScanAll(IEnumerable<(byte[] key, byte[] value)> entries) =>
        [.. entries.Select(e => $"{Encoding.UTF8.GetString(e.key)}={Encoding.UTF8.GetString(e.value)}")];

    private static void Scribble(params byte[][] arrays)
    {
        foreach (var array in arrays) Array.Fill(array, (byte)'~');
    }
}
