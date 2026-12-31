using System.Buffers.Binary;
using System.IO.Hashing;
using PithosDB.Core.Storage;

namespace PithosDB.Core.Core;

/// <summary>Entry type discriminator stored as the first byte of each WAL record.</summary>
public enum WalEntryType : byte { Put = 1, Delete = 2, Batch = 3 }

/// <summary>
/// Append-only binary log that provides crash durability for unflushed MemTable writes.
/// Every <see cref="AppendPut"/>, <see cref="AppendDelete"/>, and <see cref="AppendBatch"/>
/// is written before the corresponding MemTable mutation is applied. Flush behavior is
/// controlled by <see cref="WalSyncMode"/>. On startup, <see cref="Replay"/> re-applies
/// all records to rebuild the MemTable. The log file is deleted and recreated after each
/// successful MemTable flush to SSTable.
/// <para>
/// Record formats (all multi-byte integers are little-endian):
/// <list type="bullet">
/// <item>Put:    <c>[Put(1)][keyLen(4)][key][valLen(4)][value][CRC32(4)]</c></item>
/// <item>Delete: <c>[Delete(1)][keyLen(4)][key][CRC32(4)]</c></item>
/// <item>Batch:  <c>[Batch(1)][payloadLen(4)][payload][CRC32(4)]</c> — CRC covers payload only</item>
/// </list>
/// For Put and Delete the CRC covers all bytes from the type discriminator through the last
/// data byte. A truncated record or CRC mismatch causes <see cref="Replay"/> to stop at
/// that point; earlier records in the same log are unaffected.
/// </para>
/// </summary>
public sealed class WriteAheadLog : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly WalSyncMode _syncMode;
    private readonly Timer? _syncTimer;
    private bool _syncFailed;

    /// <summary>
    /// Opens or creates the WAL file at <paramref name="path"/> in append mode.
    /// </summary>
    /// <param name="path">Path to the WAL file.</param>
    /// <param name="syncMode">
    /// Controls when data is flushed to the OS write buffer.
    /// <see cref="WalSyncMode.OsBuffer"/> (default) flushes after every record.
    /// <see cref="WalSyncMode.Fsync"/> also forces every record to the drive.
    /// <see cref="WalSyncMode.Periodic"/> flushes on a background timer.
    /// <see cref="WalSyncMode.AppBuffer"/> never flushes explicitly.
    /// </param>
    /// <param name="syncIntervalMs">
    /// Background flush interval in milliseconds. Only used when
    /// <paramref name="syncMode"/> is <see cref="WalSyncMode.Periodic"/>.
    /// </param>
    public WriteAheadLog(string path, WalSyncMode syncMode = WalSyncMode.OsBuffer, int syncIntervalMs = 200)
    {
        _syncMode = syncMode;
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writer = new BinaryWriter(_stream);

        if (syncMode == WalSyncMode.Fsync)
            DurableIO.SyncParentDirectory(path);

        if (syncMode == WalSyncMode.Periodic)
            _syncTimer = new Timer(_ => { try { _stream.Flush(); } catch { } },
                null, syncIntervalMs, syncIntervalMs);
    }

    /// <summary>
    /// Appends a CRC32-guarded PUT record and, depending on the sync mode, flushes it.
    /// Format: <c>[Put(1)][keyLen(4)][key][valLen(4)][value][CRC32(4)]</c>
    /// </summary>
    public void AppendPut(byte[] key, byte[] value)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((byte)WalEntryType.Put);
            bw.Write(key.Length);
            bw.Write(key);
            bw.Write(value.Length);
            bw.Write(value);
        }
        WriteRecordWithCrc(ms);
    }

    /// <summary>
    /// Appends a CRC32-guarded DELETE record and, depending on the sync mode, flushes it.
    /// Format: <c>[Delete(1)][keyLen(4)][key][CRC32(4)]</c>
    /// </summary>
    public void AppendDelete(byte[] key)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((byte)WalEntryType.Delete);
            bw.Write(key.Length);
            bw.Write(key);
        }
        WriteRecordWithCrc(ms);
    }

    /// <summary>
    /// Appends a BATCH record containing all <paramref name="operations"/> in a single
    /// CRC32-guarded write, then flushes it depending on the sync mode.
    /// Format: <c>[Batch(1)][payloadLen(4)][payload][CRC32(4)]</c> — CRC covers payload only.
    /// On replay, a missing or mismatched CRC causes the record (and all subsequent records)
    /// to be silently dropped, preserving atomicity.
    /// </summary>
    internal void AppendBatch(List<(WalEntryType Type, byte[] Key, byte[]? Value)> operations)
    {
        ThrowIfSyncFailed();
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var (type, key, value) in operations)
            {
                bw.Write((byte)type);
                bw.Write(key.Length);
                bw.Write(key);
                if (type == WalEntryType.Put)
                {
                    bw.Write(value!.Length);
                    bw.Write(value);
                }
            }
        }

        var payload = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        _writer.Write((byte)WalEntryType.Batch);
        _writer.Write((int)ms.Length);
        _writer.Write(payload);
        _writer.Write(Crc32.HashToUInt32(payload));
        FlushRecord();
    }

    private void WriteRecordWithCrc(MemoryStream ms)
    {
        ThrowIfSyncFailed();
        var record = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        _writer.Write(record);
        _writer.Write(Crc32.HashToUInt32(record));
        FlushRecord();
    }

    private void FlushRecord()
    {
        if (_syncMode == WalSyncMode.OsBuffer) _stream.Flush();
        else if (_syncMode == WalSyncMode.Fsync)
        {
            // After a failed fsync the OS may have dropped the unwritten pages, so a later
            // fsync can succeed without the data. Refuse further writes instead of retrying.
            try { _stream.Flush(flushToDisk: true); }
            catch { _syncFailed = true; throw; }
        }
    }

    private void ThrowIfSyncFailed()
    {
        if (_syncFailed)
            throw new IOException("An earlier fsync of the write-ahead log failed. Reopen the database to recover.");
    }

    /// <summary>
    /// Replays all records from the WAL file at <paramref name="path"/>.
    /// Returns an empty sequence if the file does not exist.
    /// <para>
    /// Partial trailing records and CRC mismatches cause replay to stop silently at that
    /// point — earlier records are unaffected. This guarantees that a crash mid-write
    /// never produces a partially-applied record on recovery.
    /// </para>
    /// </summary>
    public static IEnumerable<(WalEntryType type, byte[] key, byte[]? value)> Replay(string path) =>
        ReadRecords(path).SelectMany(r => r.Entries);

    /// <summary>
    /// Replays the WAL file at <paramref name="path"/> into <paramref name="apply"/>, then cuts off
    /// anything after the last valid record. Without the cut, new records would be appended after
    /// the damaged one, where the next replay could never reach them.
    /// </summary>
    internal static void Recover(string path, bool flushToDisk, Action<WalEntryType, byte[], byte[]?> apply)
    {
        if (!File.Exists(path)) return;

        long validLength = 0;
        foreach (var (entries, end) in ReadRecords(path))
        {
            foreach (var (type, key, value) in entries) apply(type, key, value);
            validLength = end;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        if (stream.Length == validLength) return;
        stream.SetLength(validLength);
        stream.Flush(flushToDisk);
    }

    // Yields each valid record with the file offset just past it, stopping at the first damaged one.
    private static IEnumerable<(List<(WalEntryType type, byte[] key, byte[]? value)> Entries, long End)> ReadRecords(string path)
    {
        if (!File.Exists(path)) yield break;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new BinaryReader(stream);

        while (TryReadRecord(stream, reader, out var entries))
            yield return (entries, stream.Position);
    }

    private static bool TryReadRecord(FileStream stream, BinaryReader reader,
        out List<(WalEntryType type, byte[] key, byte[]? value)> entries)
    {
        entries = [];
        if (stream.Length - stream.Position < 1) return false;
        byte typeByte = reader.ReadByte();
        var type = (WalEntryType)typeByte;

        if (type == WalEntryType.Batch)
        {
            // CRC covers payload bytes only (excludes type byte and length field).
            if (!TryReadField(stream, reader, out _, out var payload)) return false;
            if (stream.Length - stream.Position < 4) return false;
            if (Crc32.HashToUInt32(payload) != reader.ReadUInt32()) return false;

            using var ms = new MemoryStream(payload);
            using var batchReader = new BinaryReader(ms);
            while (ms.Position < ms.Length)
            {
                var opType = (WalEntryType)batchReader.ReadByte();
                var key = batchReader.ReadBytes(batchReader.ReadInt32());
                byte[]? value = opType == WalEntryType.Put
                    ? batchReader.ReadBytes(batchReader.ReadInt32())
                    : null;
                entries.Add((opType, key, value));
            }
            return true;
        }

        if (type is not (WalEntryType.Put or WalEntryType.Delete)) return false;

        // Put / Delete: CRC covers type byte through last data byte.
        var crc = new Crc32();
        crc.Append([typeByte]);

        if (!TryReadField(stream, reader, out var lengthBytes, out var recordKey)) return false;
        crc.Append(lengthBytes);
        crc.Append(recordKey);

        byte[]? recordValue = null;
        if (type == WalEntryType.Put)
        {
            if (!TryReadField(stream, reader, out lengthBytes, out recordValue)) return false;
            crc.Append(lengthBytes);
            crc.Append(recordValue);
        }

        if (stream.Length - stream.Position < 4) return false;
        if (crc.GetCurrentHashAsUInt32() != reader.ReadUInt32()) return false;

        entries.Add((type, recordKey, recordValue));
        return true;
    }

    // Reads [length(4)][data], returning false if the length is invalid or runs past the end of the file.
    private static bool TryReadField(FileStream stream, BinaryReader reader, out byte[] lengthBytes, out byte[] data)
    {
        lengthBytes = data = [];
        if (stream.Length - stream.Position < 4) return false;
        lengthBytes = reader.ReadBytes(4);
        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length < 0 || stream.Length - stream.Position < length) return false;
        data = reader.ReadBytes(length);
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // Stop the periodic timer before flushing so it doesn't race with Dispose.
        _syncTimer?.Dispose();
        // Final flush ensures any buffered writes reach the OS before we close.
        _stream.Flush();
        _writer.Dispose();
        _stream.Dispose();
    }
}
