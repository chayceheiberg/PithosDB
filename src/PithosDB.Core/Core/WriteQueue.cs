using System.Runtime.ExceptionServices;

namespace PithosDB.Core.Core;

/// <summary>One caller's write, waiting in a <see cref="WriteQueue"/> to be committed.</summary>
internal sealed class WriteRequest(IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> operations)
{
    public IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> Operations { get; } = operations;

    /// <summary>Total length of all keys and values.</summary>
    public long SizeBytes { get; } = Measure(operations);

    /// <summary>
    /// Optional check, run just before the write is logged. Returning <see langword="false"/> skips
    /// the write. The argument holds writes ahead of this one in the same group, which are not in
    /// the MemTable yet.
    /// </summary>
    public Func<Dictionary<byte[], byte[]?>, bool>? Condition { get; init; }

    /// <summary>Whether the write was applied. False if <see cref="Condition"/> rejected it.</summary>
    public bool Applied { get; set; }

    /// <summary>Set when the write failed; rethrown to the caller that submitted it.</summary>
    public Exception? Error { get; set; }

    internal bool Done { get; set; }

    /// <summary>Completed when the write is done. Null for callers that block instead.</summary>
    internal TaskCompletionSource<bool>? Completion { get; set; }

    private static long Measure(IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> operations)
    {
        long size = 0;
        for (int i = 0; i < operations.Count; i++)
            size += operations[i].Key.Length + (operations[i].Value?.Length ?? 0);
        return size;
    }
}

/// <summary>
/// Gathers writes from concurrent callers into groups, committed one group at a time in the order
/// the writes arrived. Writes that arrive while a group is committing form the next one, and a lone
/// write never waits for company.
/// <para>
/// Each group is committed by a leader: a blocking caller that finds the queue idle, or a
/// thread-pool worker when only async callers are waiting.
/// </para>
/// </summary>
internal sealed class WriteQueue(Action<List<WriteRequest>> commitGroup)
{
    /// <summary>
    /// A group stops growing at this size, so that a large async backlog can't inflate the MemTable
    /// far past its flush threshold. A single larger write still commits, in a group of its own.
    /// </summary>
    internal const long MaxGroupBytes = 1024 * 1024;

    private readonly object _gate = new();
    private readonly Queue<WriteRequest> _pending = new();
    private int _pendingAsync;
    private bool _leaderActive;
    private bool _workerScheduled;
    private bool _closed;

    /// <summary>Number of writes waiting for a later group.</summary>
    internal int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>
    /// Blocks until <paramref name="request"/> has been committed, then returns whether it was
    /// applied. Throws if it failed.
    /// </summary>
    public bool Submit(WriteRequest request)
    {
        List<WriteRequest>? group;
        lock (_gate)
        {
            Enqueue(request);
            group = WaitForTurn(request);
        }

        // The group limit can leave this request for a later group, so keep going until it is done.
        while (group is not null)
        {
            Lead(group);
            if (request.Done) break;
            lock (_gate) group = WaitForTurn(request);
        }

        if (request.Error is not null) ExceptionDispatchInfo.Throw(request.Error);
        return request.Applied;
    }

    /// <summary>
    /// Queues <paramref name="request"/> and returns at once. The task completes when the write has
    /// been committed, with the same result or exception as <see cref="Submit"/>.
    /// </summary>
    public Task<bool> SubmitAsync(WriteRequest request)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        request.Completion = completion;
        lock (_gate)
        {
            Enqueue(request);
            ScheduleWorkerIfNeeded();
        }
        return completion.Task;
    }

    /// <summary>Refuses new writes, then returns once every write already queued has committed.</summary>
    public void Close()
    {
        while (true)
        {
            List<WriteRequest> group;
            lock (_gate)
            {
                _closed = true;
                while (_leaderActive) Monitor.Wait(_gate);
                if (_pending.Count == 0) return;
                group = TakeGroup();
            }
            Lead(group);
        }
    }

    private void Enqueue(WriteRequest request)
    {
        ObjectDisposedException.ThrowIf(_closed, typeof(PithosDb));
        _pending.Enqueue(request);
        if (request.Completion is not null) _pendingAsync++;
    }

    // Waits until 'request' is done, returning null, or until this thread should lead the returned
    // group. Call with the gate held.
    private List<WriteRequest>? WaitForTurn(WriteRequest request)
    {
        while (_leaderActive && !request.Done) Monitor.Wait(_gate);
        return request.Done ? null : TakeGroup();
    }

    // Blocking callers lead their own groups, so a worker is only needed when an async write is
    // queued. One that arrives to find a leader already active has nothing to do: that leader calls
    // this again when it finishes.
    private void ScheduleWorkerIfNeeded()
    {
        if (_leaderActive || _workerScheduled || _pendingAsync == 0) return;
        _workerScheduled = true;
        ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.RunWorker(), this, preferLocal: false);
    }

    private void RunWorker()
    {
        List<WriteRequest> group;
        lock (_gate)
        {
            _workerScheduled = false;
            if (_leaderActive || _pending.Count == 0) return;
            group = TakeGroup();
        }
        Lead(group);
    }

    private List<WriteRequest> TakeGroup()
    {
        _leaderActive = true;
        var group = new List<WriteRequest>(_pending.Count);
        long size = 0;
        while (_pending.TryPeek(out var next) && (group.Count == 0 || size + next.SizeBytes <= MaxGroupBytes))
        {
            group.Add(_pending.Dequeue());
            size += next.SizeBytes;
            if (next.Completion is not null) _pendingAsync--;
        }
        return group;
    }

    private void Lead(List<WriteRequest> group)
    {
        try { commitGroup(group); }
        catch (Exception ex)
        {
            // Never let a waiting caller mistake an unfinished write for a completed one.
            foreach (var request in group)
                if (!request.Applied) request.Error ??= ex;
        }
        finally
        {
            lock (_gate)
            {
                foreach (var request in group) request.Done = true;
                _leaderActive = false;
                ScheduleWorkerIfNeeded();
                Monitor.PulseAll(_gate);
            }

            foreach (var request in group)
            {
                if (request.Error is not null) request.Completion?.SetException(request.Error);
                else request.Completion?.SetResult(request.Applied);
            }
        }
    }
}
