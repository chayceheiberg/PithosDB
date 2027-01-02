using System.Buffers.Binary;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;

namespace PithosDB.Core.Core;

internal enum WalFragmentType : byte { Full = 1, First = 2, Middle = 3, Last = 4 }

internal enum WalFormat { Blocks, Legacy }

internal readonly record struct WalRecord(
    List<(WalEntryType Type, byte[] Key, byte[]? Value)> Operations, long CompletedUpTo);

/// <summary>
/// Reads write-ahead logs: the current block format written by <see cref="WriteAheadLog"/>, and
/// the unblocked format of PithosDB 2.1.1 and earlier.
/// </summary>
internal static class WalReader
{
    private const int BlockSize = WriteAheadLog.BlockSize;
    private const int FragmentHeaderSize = WriteAheadLog.FragmentHeaderSize;

    /// <summary>
    /// The first bytes of a log in the current format. Earlier versions cut off anything they cannot
    /// read, which would empty the log. To them this is a valid batch record whose only operation has
    /// a key length of -1, so they throw instead and leave the file alone.
    /// </summary>
    internal static readonly byte[] FileHeader = CreateFileHeader();

    private static byte[] CreateFileHeader()
    {
        byte[] payload = [(byte)WalEntryType.Delete, 0xFF, 0xFF, 0xFF, 0xFF, .. "PWAL"u8, 2 /* version */];
        byte[] header = new byte[5 + payload.Length + 4];
        header[0] = (byte)WalEntryType.Batch;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
        payload.CopyTo(header, 5);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(5 + payload.Length), Crc32.HashToUInt32(payload));
        return header;
    }

    internal static bool HasCurrentHeader(SafeFileHandle handle)
    {
        Span<byte> start = stackalloc byte[FileHeader.Length];
        return RandomAccess.Read(handle, start, 0) == start.Length && start.SequenceEqual(FileHeader);
    }

    /// <summary>
    /// Finds out which format a log is in. A log whose header is damaged is still recognized if any
    /// of its fragments are intact.
    /// </summary>
    internal static WalFormat DetectFormat(FileStream file) =>
        HasCurrentHeader(file.SafeFileHandle) || ReadBlocks(file).Any(i => i.Record is not null)
            ? WalFormat.Blocks : WalFormat.Legacy;

    /// <summary>Yields the records before the first damaged or incomplete one.</summary>
    internal static IEnumerable<WalRecord> ReadUntilDamage(string path)
    {
        if (!File.Exists(path)) yield break;
        using var file = Open(path);
        if (DetectFormat(file) == WalFormat.Legacy)
        {
            foreach (var record in ReadLegacy(file)) yield return record;
            yield break;
        }
        foreach (var (_, record) in ReadBlocks(file))
        {
            if (record is null) yield break;
            yield return record.Value;
        }
    }

    /// <summary>Yields every readable record, including those after damage where the format allows it.</summary>
    internal static IEnumerable<WalRecord> ReadAll(string path)
    {
        using var file = Open(path);
        if (DetectFormat(file) == WalFormat.Legacy)
        {
            foreach (var record in ReadLegacy(file)) yield return record;
            yield break;
        }
        foreach (var (_, record) in ReadBlocks(file))
            if (record is not null) yield return record.Value;
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    /// <summary>
    /// Yields every intact record with the offset just past it, and a <see langword="null"/> record
    /// with the offset where the trouble starts for each damaged or incomplete stretch.
    /// </summary>
    internal static IEnumerable<(long Offset, WalRecord? Record)> ReadBlocks(FileStream file)
    {
        var handle = file.SafeFileHandle;
        var block = new byte[BlockSize];
        var record = new MemoryStream();
        long recordStart = -1; // where the record being joined starts, or -1 if there is none

        if (!HasCurrentHeader(handle)) yield return (0, null);

        for (long blockStart = 0; ; blockStart += BlockSize)
        {
            int length = ReadBlock(handle, block, blockStart);
            int pos = blockStart == 0 ? FileHeader.Length : 0;

            while (pos < length && BlockSize - pos > FragmentHeaderSize)
            {
                long offset = blockStart + pos;
                if (!TryReadFragment(offset, block.AsSpan(pos, length - pos), out var type, out int dataLength)
                    || (type is WalFragmentType.Full or WalFragmentType.First) != (recordStart < 0))
                {
                    // Either the fragment is damaged, so its length can't be trusted, or it doesn't
                    // continue what came before because fragments in between are damaged.
                    bool intact = type is WalFragmentType.Full or WalFragmentType.First;
                    yield return (recordStart >= 0 ? recordStart : offset, null);
                    recordStart = -1;
                    if (intact) continue;             // a new record starts here: read it again
                    if (type == 0)
                    {
                        pos = FindFragment(block.AsSpan(0, length), blockStart, pos + 1);
                        continue;
                    }
                    pos += FragmentHeaderSize + dataLength;
                    continue;
                }

                if (recordStart < 0) { recordStart = offset; record.SetLength(0); }
                record.Write(block, pos + FragmentHeaderSize, dataLength);
                pos += FragmentHeaderSize + dataLength;

                if (type is WalFragmentType.Full or WalFragmentType.Last)
                {
                    yield return (blockStart + pos, ParseRecord(record));
                    recordStart = -1;
                }
            }

            if (length < BlockSize) break;
        }

        if (recordStart >= 0) yield return (recordStart, null);
    }

    private static int ReadBlock(SafeFileHandle handle, byte[] block, long offset)
    {
        int total = 0;
        while (total < block.Length)
        {
            int n = RandomAccess.Read(handle, block.AsSpan(total), offset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // Returns where the next intact fragment in the block starts, or the end of the block.
    private static int FindFragment(ReadOnlySpan<byte> block, long blockStart, int from)
    {
        for (int pos = from; pos < block.Length; pos++)
            if (TryReadFragment(blockStart + pos, block[pos..], out _, out _)) return pos;
        return block.Length;
    }

    // Sets type to 0 if the fragment is damaged or cut off.
    private static bool TryReadFragment(long offset, ReadOnlySpan<byte> rest, out WalFragmentType type, out int dataLength)
    {
        type = 0;
        dataLength = 0;
        if (rest.Length <= FragmentHeaderSize) return false;

        int length = BinaryPrimitives.ReadUInt16LittleEndian(rest[4..]);
        if (length == 0 || rest.Length - FragmentHeaderSize < length) return false;
        uint checksum = WriteAheadLog.FragmentChecksum(offset, rest, rest.Slice(FragmentHeaderSize, length));
        if (checksum != BinaryPrimitives.ReadUInt32LittleEndian(rest)) return false;

        type = (WalFragmentType)rest[6];
        dataLength = length;
        return true;
    }

    private static WalRecord ParseRecord(MemoryStream record)
    {
        record.Position = 0;
        using var reader = new BinaryReader(record, System.Text.Encoding.UTF8, leaveOpen: true);
        long completedUpTo = reader.ReadInt64();
        return new WalRecord(ParseOperations(reader, record), completedUpTo);
    }

    private static List<(WalEntryType, byte[], byte[]?)> ParseOperations(BinaryReader reader, MemoryStream source)
    {
        var operations = new List<(WalEntryType, byte[], byte[]?)>();
        while (source.Position < source.Length)
        {
            var type = (WalEntryType)reader.ReadByte();
            var key = reader.ReadBytes(reader.ReadInt32());
            byte[]? value = type == WalEntryType.Put ? reader.ReadBytes(reader.ReadInt32()) : null;
            operations.Add((type, key, value));
        }
        return operations;
    }

    // ── PithosDB 2.1.1 and earlier ────────────────────────────────────────────
    //
    // One record after another, with no blocks:
    //   Put:    [Put(1)][keyLen(4)][key][valLen(4)][value][CRC32(4)]   CRC covers everything before it
    //   Delete: [Delete(1)][keyLen(4)][key][CRC32(4)]                  CRC covers everything before it
    //   Batch:  [Batch(1)][payloadLen(4)][payload][CRC32(4)]           CRC covers the payload only
    //
    // Nothing marks where the next record starts, so reading has to stop at the first damaged one.

    internal static IEnumerable<WalRecord> ReadLegacy(FileStream file)
    {
        file.Position = 0;
        var reader = new BinaryReader(file); // not disposed: that would close the caller's file
        while (TryReadLegacyRecord(file, reader, out var operations))
            yield return new WalRecord(operations, 0);
    }

    private static bool TryReadLegacyRecord(FileStream stream, BinaryReader reader,
        out List<(WalEntryType, byte[], byte[]?)> operations)
    {
        operations = [];
        if (stream.Length - stream.Position < 1) return false;
        byte typeByte = reader.ReadByte();
        var type = (WalEntryType)typeByte;

        if (type == WalEntryType.Batch)
        {
            if (!TryReadField(stream, reader, out _, out var payload)) return false;
            if (stream.Length - stream.Position < 4) return false;
            if (Crc32.HashToUInt32(payload) != reader.ReadUInt32()) return false;

            using var ms = new MemoryStream(payload);
            using var batchReader = new BinaryReader(ms);
            operations = ParseOperations(batchReader, ms);
            return true;
        }

        if (type is not (WalEntryType.Put or WalEntryType.Delete)) return false;

        var crc = new Crc32();
        crc.Append([typeByte]);

        if (!TryReadField(stream, reader, out var lengthBytes, out var key)) return false;
        crc.Append(lengthBytes);
        crc.Append(key);

        byte[]? value = null;
        if (type == WalEntryType.Put)
        {
            if (!TryReadField(stream, reader, out lengthBytes, out value)) return false;
            crc.Append(lengthBytes);
            crc.Append(value);
        }

        if (stream.Length - stream.Position < 4) return false;
        if (crc.GetCurrentHashAsUInt32() != reader.ReadUInt32()) return false;

        operations.Add((type, key, value));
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
}
