using System.Runtime.ExceptionServices;

namespace PithosDB.Core.Core;

/// <summary>One caller's write, waiting in a <see cref="WriteQueue"/> to be committed.</summary>
internal sealed class WriteRequest(IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> operations)
{
    public IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> Operations { get; } = operations;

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
}

/// <summary>
/// Gathers writes from concurrent callers into groups. The first caller to find the queue idle
/// becomes the leader and commits everything queued so far; callers that arrive meanwhile form
/// the next group. Only one group commits at a time, and a lone caller never waits for company.
/// </summary>
internal sealed class WriteQueue(Action<List<WriteRequest>> commitGroup)
{
    private readonly object _gate = new();
    private List<WriteRequest> _pending = [];
    private bool _leaderActive;

    /// <summary>Number of writes waiting for the next group.</summary>
    internal int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>
    /// Blocks until <paramref name="request"/> has been committed, then returns whether it was
    /// applied. Throws if it failed.
    /// </summary>
    public bool Submit(WriteRequest request)
    {
        List<WriteRequest>? group = null;
        lock (_gate)
        {
            _pending.Add(request);
            while (!request.Done && _leaderActive) Monitor.Wait(_gate);
            if (!request.Done)
            {
                _leaderActive = true;
                group = _pending;
                _pending = [];
            }
        }

        if (group is not null) Lead(group);

        if (request.Error is not null) ExceptionDispatchInfo.Throw(request.Error);
        return request.Applied;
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
                Monitor.PulseAll(_gate);
            }
        }
    }
}
