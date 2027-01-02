using System.Buffers.Binary;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;
using PithosDB.Core.Storage;

namespace PithosDB.Core.Core;

/// <summary>Entry type discriminator for the operations inside a WAL record.</summary>
public enum WalEntryType : byte { Put = 1, Delete = 2, Batch = 3 }

/// <summary>
/// Append-only binary log that provides crash durability for unflushed MemTable writes.
/// Every write is logged before the corresponding MemTable mutation is applied. Flush behavior
/// is controlled by <see cref="WalSyncMode"/>. On startup the log is replayed to rebuild the
/// MemTable. It is deleted and recreated after each successful MemTable flush to SSTable.
/// <para>
/// The file is a header followed by 8 KB blocks. A record is split into fragments so that no
/// fragment crosses a block boundary, and every block therefore starts with a fragment. Damage
/// hides only the records it touches: reading resumes at the next intact fragment, which is at
/// the latest at the start of the next block.
/// </para>
/// <para>
/// Formats (all multi-byte integers are little-endian):
/// <list type="bullet">
/// <item>Fragment: <c>[CRC32(4)][length(2)][type(1)][data]</c> — CRC covers the fragment's file offset (8 bytes) and everything after itself</item>
/// <item>Record, once its fragments are joined: <c>[completedUpTo(8)][operation]...</c></item>
/// <item>Put: <c>[Put(1)][keyLen(4)][key][valLen(4)][value]</c></item>
/// <item>Delete: <c>[Delete(1)][keyLen(4)][key]</c></item>
/// </list>
/// <c>completedUpTo</c> is the file offset up to which writes had already completed when the record
/// was logged. It tells damage to a completed write apart from a write that a crash cut short.
/// </para>
/// </summary>
public sealed class WriteAheadLog : IDisposable
{
    internal const int BlockSize = 8 * 1024;
    internal const int FragmentHeaderSize = 7;

    private readonly object _sync = new();   // the periodic timer runs alongside writers
    private readonly SafeFileHandle _handle;
    private readonly WalSyncMode _syncMode;
    private readonly Timer? _syncTimer;
    private readonly MemoryStream _record = new();
    private readonly MemoryStream _pending = new();  // appended, but not yet handed to the OS
    private long _written;                           // file offset where _pending belongs
    private long _completed;                         // end of the last write that succeeded
    private bool _failed;
    private bool _disposed;

    /// <summary>
    /// Opens or creates the WAL file at <paramref name="path"/> for appending.
    /// </summary>
    /// <param name="path">Path to the WAL file.</param>
    /// <param name="syncMode">
    /// Controls when data is flushed to the OS write buffer.
    /// <see cref="WalSyncMode.OsBuffer"/> (default) flushes after every record.
    /// <see cref="WalSyncMode.Fsync"/> also forces every record to the drive.
    /// <see cref="WalSyncMode.Periodic"/> flushes on a background timer, or when a block fills.
    /// <see cref="WalSyncMode.AppBuffer"/> flushes only when a block fills.
    /// </param>
    /// <param name="syncIntervalMs">
    /// Background flush interval in milliseconds. Only used when
    /// <paramref name="syncMode"/> is <see cref="WalSyncMode.Periodic"/>.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// The file exists and was not written in the current format.
    /// </exception>
    public WriteAheadLog(string path, WalSyncMode syncMode = WalSyncMode.OsBuffer, int syncIntervalMs = 200)
    {
        _syncMode = syncMode;
        _handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            _written = RandomAccess.GetLength(_handle);
            if (_written == 0) _pending.Write(WalReader.FileHeader);
            else if (!WalReader.HasCurrentHeader(_handle))
                throw new InvalidDataException($"'{path}' is not a write-ahead log in the current format.");
            _completed = End;

            if (syncMode == WalSyncMode.Fsync)
                DurableIO.SyncParentDirectory(path);
        }
        catch { _handle.Dispose(); throw; }

        if (syncMode == WalSyncMode.Periodic)
            _syncTimer = new Timer(_ => FlushFromTimer(), null, syncIntervalMs, syncIntervalMs);
    }

    private long End => _written + _pending.Length;

    /// <summary>Appends a PUT record and, depending on the sync mode, flushes it.</summary>
    public void AppendPut(byte[] key, byte[] value)
    {
        Append([(WalEntryType.Put, key, value)]);
        Flush();
    }

    /// <summary>Appends a DELETE record and, depending on the sync mode, flushes it.</summary>
    public void AppendDelete(byte[] key)
    {
        Append([(WalEntryType.Delete, key, null)]);
        Flush();
    }

    /// <summary>
    /// Appends one record holding all <paramref name="operations"/>, without flushing it. Call
    /// <see cref="Flush"/> once every record in the group has been appended. Recovery applies a
    /// record completely or not at all.
    /// </summary>
    internal void Append(IReadOnlyList<(WalEntryType Type, byte[] Key, byte[]? Value)> operations) => Guarded(() =>
    {
        _record.SetLength(0);
        WriteInt64(_record, _completed);
        foreach (var (type, key, value) in operations)
        {
            _record.WriteByte((byte)type);
            WriteField(_record, key);
            if (type == WalEntryType.Put) WriteField(_record, value!);
        }
        AppendFragments(_record.GetBuffer().AsSpan(0, (int)_record.Length));
    });

    private void AppendFragments(ReadOnlySpan<byte> record)
    {
        Span<byte> header = stackalloc byte[FragmentHeaderSize];
        for (bool first = true; first || !record.IsEmpty;)
        {
            int left = BlockSize - (int)(End % BlockSize);
            if (left <= FragmentHeaderSize)
            {
                // No room for a fragment with any data in it, so pad to the next block.
                header.Clear();
                _pending.Write(header[..left]);
                continue;
            }

            var data = record[..Math.Min(record.Length, left - FragmentHeaderSize)];
            record = record[data.Length..];
            var type = (first, last: record.IsEmpty) switch
            {
                (true, true) => WalFragmentType.Full,
                (true, false) => WalFragmentType.First,
                (false, false) => WalFragmentType.Middle,
                (false, true) => WalFragmentType.Last,
            };
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)data.Length);
            header[6] = (byte)type;
            BinaryPrimitives.WriteUInt32LittleEndian(header, FragmentChecksum(End, header, data));
            _pending.Write(header);
            _pending.Write(data);
            first = false;
        }
    }

    // Covers the position too, so bytes that only look like a fragment, such as a log stored as a value,
    // are never taken for one.
    internal static uint FragmentChecksum(long offset, ReadOnlySpan<byte> header, ReadOnlySpan<byte> data)
    {
        Span<byte> position = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(position, offset);
        var crc = new Crc32();
        crc.Append(position);
        crc.Append(header[4..FragmentHeaderSize]);
        crc.Append(data);
        return crc.GetCurrentHashAsUInt32();
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteField(Stream stream, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
        stream.Write(length);
        stream.Write(data);
    }

    /// <summary>
    /// Pushes every appended record as far as the sync mode requires. When this returns, the
    /// records count as completed. If it throws, none of the records appended since the last
    /// successful call are kept.
    /// <paramref name="beforeFlush"/> lets tests pause or fail a flush.
    /// </summary>
    internal void Flush(Action? beforeFlush = null)
    {
        Guarded(() =>
        {
            beforeFlush?.Invoke();
            if (_syncMode is WalSyncMode.OsBuffer or WalSyncMode.Fsync || _pending.Length >= BlockSize)
                WritePending();
            if (_syncMode == WalSyncMode.Fsync) RandomAccess.FlushToDisk(_handle);
            _completed = End;
        });
    }

    // Writes at an explicit offset, so retrying after a failure overwrites whatever got through.
    private void WritePending()
    {
        if (_pending.Length == 0) return;
        RandomAccess.Write(_handle, _pending.GetBuffer().AsSpan(0, (int)_pending.Length), _written);
        _written += _pending.Length;
        _pending.SetLength(0);
    }

    private void FlushFromTimer()
    {
        lock (_sync)
        {
            if (_disposed || _failed) return;
            // On failure the data stays pending for the next attempt. If the problem persists, the
            // write that fills the block reports it.
            try { WritePending(); } catch { }
        }
    }

    private void Guarded(Action write)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed)
                throw new IOException("An earlier write to the write-ahead log failed. Reopen the database to recover.");
            try { write(); }
            catch
            {
                DropUncompleted();
                throw;
            }
        }
    }

    // Removes every trace of a write that failed, so that later writes follow directly after the
    // last completed one. In Fsync mode, and if the cleanup fails, no more writes are accepted
    // instead. After a failed fsync the OS may have dropped the unwritten pages, so a later fsync
    // can succeed without the data.
    private void DropUncompleted()
    {
        if (_syncMode == WalSyncMode.Fsync) { _failed = true; return; }
        try
        {
            if (_completed < _written)
            {
                _written = _completed;
                _pending.SetLength(0);
            }
            else _pending.SetLength(_completed - _written);

            if (RandomAccess.GetLength(_handle) > _written) RandomAccess.SetLength(_handle, _written);
        }
        catch { _failed = true; }
    }

    /// <summary>
    /// Replays the records in the WAL file at <paramref name="path"/>, in order, stopping without
    /// an error at the first damaged or incomplete one. Returns an empty sequence if the file
    /// does not exist.
    /// </summary>
    public static IEnumerable<(WalEntryType type, byte[] key, byte[]? value)> Replay(string path) =>
        WalReader.ReadUntilDamage(path).SelectMany(r => r.Operations);

    /// <summary>
    /// Replays the WAL file at <paramref name="path"/> into <paramref name="apply"/> and leaves it
    /// ready for appending. A write that a crash cut short is removed from the end. If a completed
    /// write is damaged, <paramref name="mode"/> decides what happens.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A completed write is damaged and <paramref name="mode"/> is
    /// <see cref="WalRecoveryMode.FailIfDamaged"/>. The file is left as it was.
    /// </exception>
    internal static void Recover(string path, bool flushToDisk, WalRecoveryMode mode,
        Action<WalEntryType, byte[], byte[]?> apply)
    {
        if (!File.Exists(path)) return;

        long validEnd;
        bool rewrite;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            if (file.Length == 0) return;
            var format = WalReader.DetectFormat(file);
            if (format == WalFormat.Legacy)
            {
                foreach (var record in WalReader.ReadLegacy(file)) Apply(record);
                validEnd = 0;
                rewrite = true;
            }
            else
            {
                validEnd = ReplayBlocks(file, path, mode, Apply, out rewrite);
                if (!rewrite && validEnd < file.Length)
                {
                    file.SetLength(validEnd);
                    file.Flush(flushToDisk);
                }
            }
        }

        if (rewrite) Rewrite(path, flushToDisk);

        void Apply(WalRecord record)
        {
            foreach (var (type, key, value) in record.Operations) apply(type, key, value);
        }
    }

    // Returns the end of the last record before any damage. Sets skippedDamage if records after the
    // damage were applied too, in which case the damaged part is still in the file.
    private static long ReplayBlocks(FileStream file, string path, WalRecoveryMode mode,
        Action<WalRecord> apply, out bool skippedDamage)
    {
        long validEnd = WalReader.FileHeader.Length;
        long damagedAt = -1;
        bool completedWriteDamaged = false;
        var afterDamage = new List<WalRecord>();

        foreach (var item in WalReader.ReadBlocks(file))
        {
            if (item.Record is not { } record)
            {
                if (damagedAt < 0) damagedAt = item.Offset;
            }
            else if (damagedAt < 0)
            {
                apply(record);
                validEnd = item.Offset;
            }
            else
            {
                completedWriteDamaged |= record.CompletedUpTo > damagedAt;
                if (completedWriteDamaged && mode == WalRecoveryMode.FailIfDamaged)
                    throw new InvalidDataException(
                        $"The write-ahead log '{path}' is damaged at offset {damagedAt}, and contains completed writes " +
                        "after that point. Restore a backup, or set PithosOptions.WalRecoveryMode to SkipDamaged to " +
                        "open the database without the damaged writes.");
                afterDamage.Add(record);
            }
        }

        skippedDamage = completedWriteDamaged;
        if (skippedDamage) afterDamage.ForEach(apply);
        return validEnd;
    }

    // Replaces the file with one in the current format that holds only its readable records.
    private static void Rewrite(string path, bool flushToDisk)
    {
        string tmp = path + ".tmp";
        File.Delete(tmp);
        using (var log = new WriteAheadLog(tmp, WalSyncMode.AppBuffer))
        {
            foreach (var record in WalReader.ReadAll(path))
            {
                log.Append(record.Operations);
                log.Flush();
            }
            log.WritePending();
            if (flushToDisk) RandomAccess.FlushToDisk(log._handle);
        }
        File.Move(tmp, path, overwrite: true);
        if (flushToDisk) DurableIO.SyncParentDirectory(path);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _syncTimer?.Dispose();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_failed) WritePending(); }
            finally { _handle.Dispose(); }
        }
    }
}
