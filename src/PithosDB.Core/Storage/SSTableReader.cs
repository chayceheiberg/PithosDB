using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using PithosDB.Core.Core;

namespace PithosDB.Core.Storage;

/// <summary>
/// Reads an immutable SSTable file written by <see cref="SSTableWriter"/>.
/// On open, the sparse index and bloom filter are loaded into memory; data
/// blocks remain on disk and are read on demand. Each instance holds an open
/// file handle — dispose when done.
/// <para>
/// If the index or bloom filter is damaged, both are rebuilt in memory from the data blocks.
/// </para>
/// </summary>
public sealed class SSTableReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly SafeFileHandle _handle;
    private readonly List<(byte[] firstKey, long offset)> _index;
    private readonly BloomFilter _bloom;
    private readonly long _bloomOffset;
    private readonly IBlockCache? _blockCache;

    /// <summary>Absolute path to the SSTable file.</summary>
    public string Path { get; }

    /// <summary>
    /// Opens the SSTable at <paramref name="path"/> and loads its index and
    /// bloom filter into memory.
    /// </summary>
    /// <param name="path">Absolute path to the SSTable file.</param>
    /// <param name="blockCache">
    /// Optional shared block cache. When provided, block reads are served from
    /// cache on subsequent accesses to the same block. The cache stores decompressed
    /// block bytes so decompression only happens once per block per cache warm-up.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// The file is damaged and its index can't be rebuilt without losing entries.
    /// </exception>
    public SSTableReader(string path, IBlockCache? blockCache = null)
    {
        Path = path;
        _blockCache = blockCache;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        _handle = _stream.SafeFileHandle;
        try { (_index, _bloom, _bloomOffset) = ReadMetadata(); }
        catch { _stream.Dispose(); throw; }
    }

    /// <summary>
    /// Looks up <paramref name="key"/> in this SSTable. The bloom filter is
    /// consulted first; a definite miss returns <see langword="false"/> without
    /// any block I/O. Returns <see langword="true"/> for tombstones (with a
    /// <see langword="null"/> <paramref name="value"/>), allowing callers to
    /// distinguish "found a tombstone" from "not present".
    /// <para>
    /// Thread-safe: the bloom filter and index are pure in-memory reads; the block
    /// is fetched with a single positional <see cref="RandomAccess.Read"/> call
    /// (does not advance <c>_stream.Position</c>) and parsed entirely in memory,
    /// so concurrent callers never share mutable state.
    /// </para>
    /// </summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="value">
    /// The stored value on success, <see langword="null"/> for a tombstone,
    /// or <see langword="null"/> when the method returns <see langword="false"/>.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// Thrown when the block's CRC32 checksum does not match the stored checksum,
    /// indicating data corruption.
    /// </exception>
    public bool TryGet(byte[] key, out byte[]? value)
    {
        value = null;
        if (!_bloom.MightContain(key)) return false;

        var (blockOffset, blockEnd) = FindBlockBounds(key);
        if (blockOffset < 0) return false;

        // Cache hit — block was already decompressed and checksum-verified when first read.
        if (_blockCache is not null && _blockCache.TryGet(Path, blockOffset, out var cached))
            return ParseBlock(cached, key, out value);

        // Cache miss.
        byte[] block = ReadBlock(blockOffset, blockEnd);
        _blockCache?.Put(Path, blockOffset, block);
        return ParseBlock(block, key, out value);
    }

    // False means this SSTable definitely has no entry for the key.
    internal bool MightContain(byte[] key) => _bloom.MightContain(key);

    // Reads the block at [start, end), verifies its CRC and returns its decompressed contents.
    // Shares no mutable state, so any number of threads can read at once.
    private byte[] ReadBlock(long start, long end)
    {
        int length = (int)(end - start);
        byte[] buf = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var raw = buf.AsSpan(0, length);
            ReadAt(_handle, raw, start);
            VerifyChecksum(raw, start);
            return Decompress(raw);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    private static bool ParseBlock(ReadOnlySpan<byte> block, byte[] key, out byte[]? value)
    {
        value = null;
        int pos = 0;

        int count = BinaryPrimitives.ReadInt32LittleEndian(block[pos..]);
        pos += 4;

        for (int i = 0; i < count; i++)
        {
            int keyLen = BinaryPrimitives.ReadInt32LittleEndian(block[pos..]);
            pos += 4;

            ReadOnlySpan<byte> entryKey = block.Slice(pos, keyLen);
            pos += keyLen;

            bool isTombstone = block[pos] != 0;
            pos += 1;

            int cmp = entryKey.SequenceCompareTo(key.AsSpan());

            if (!isTombstone)
            {
                int valLen = BinaryPrimitives.ReadInt32LittleEndian(block[pos..]);
                pos += 4;

                if (cmp == 0) { value = block.Slice(pos, valLen).ToArray(); return true; }
                if (cmp > 0) return false;
                pos += valLen;
            }
            else
            {
                if (cmp == 0) return true;
                if (cmp > 0) return false;
            }
        }
        return false;
    }

    // Block on-disk layout: [compression:1][payloadLen:4][payload:N][CRC32:4]
    // CRC covers [compression][payloadLen bytes][payload].

    private void VerifyChecksum(ReadOnlySpan<byte> block, long blockOffset)
    {
        int dataLen = block.Length - 4;
        uint stored   = BinaryPrimitives.ReadUInt32LittleEndian(block[dataLen..]);
        uint computed = Crc32.HashToUInt32(block[..dataLen]);
        if (computed != stored)
            throw new InvalidDataException(
                $"Block checksum mismatch in '{Path}' at offset {blockOffset}: " +
                $"expected 0x{stored:X8}, computed 0x{computed:X8}.");
    }

    private static byte[] Decompress(ReadOnlySpan<byte> block)
    {
        byte compressionByte = block[0];
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(block[1..]);
        ReadOnlySpan<byte> payload = block.Slice(5, payloadLen);

        return compressionByte switch
        {
            SSTableWriter.CompressionNone => payload.ToArray(),
            SSTableWriter.CompressionLz4  => LZ4Pickler.Unpickle(payload),
            _ => throw new InvalidDataException($"Unknown compression type 0x{compressionByte:X2}.")
        };
    }

    // Positional read that retries until the buffer is full. RandomAccess.Read
    // does not advance _stream.Position, so concurrent callers share the handle safely.
    private static void ReadAt(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            int n = RandomAccess.Read(handle, buffer, offset);
            if (n == 0) throw new EndOfStreamException();
            buffer = buffer[n..];
            offset += n;
        }
    }

    /// <summary>
    /// Streams all entries in byte-lexicographic key order, including tombstones.
    /// Used by scans and by <see cref="Compaction.LeveledCompactor"/> during compaction.
    /// Thread-safe: each enumeration keeps its own place in the file.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// Thrown while enumerating when a block's CRC32 checksum does not match.
    /// </exception>
    public IEnumerable<KeyValuePair<byte[], byte[]?>> ReadAllEntries()
    {
        for (int b = 0; b < _index.Count; b++)
        {
            long end = b + 1 < _index.Count ? _index[b + 1].offset : _bloomOffset;
            foreach (var entry in ParseEntries(ReadBlock(_index[b].offset, end)))
                yield return entry;
        }
    }

    private static IEnumerable<KeyValuePair<byte[], byte[]?>> ParseEntries(byte[] block)
    {
        int pos = 0;
        int count = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(pos));
        pos += 4;

        for (int i = 0; i < count; i++)
        {
            int keyLen = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(pos));
            pos += 4;
            var key = block[pos..(pos + keyLen)];
            pos += keyLen;

            bool isTombstone = block[pos] != 0;
            pos += 1;

            byte[]? value = null;
            if (!isTombstone)
            {
                int valLen = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(pos));
                pos += 4;
                value = block[pos..(pos + valLen)];
                pos += valLen;
            }

            yield return new KeyValuePair<byte[], byte[]?>(key, value);
        }
    }

    /// <summary>
    /// Returns the number of SSTable blocks whose key range overlaps
    /// [<paramref name="from"/>, <paramref name="to"/>]. Each block holds
    /// approximately one block's worth of keys; callers should treat this as a
    /// rough order-of-magnitude estimate rather than an exact count. Omit either
    /// bound for an open-ended range.
    /// </summary>
    public int ApproximateKeyCount(byte[]? from, byte[]? to)
    {
        var cmp = ByteArrayComparer.Instance;
        int count = 0;
        for (int i = 0; i < _index.Count; i++)
        {
            var blockStart = _index[i].firstKey;
            // Next block's first key is the exclusive upper bound for block i.
            var blockEnd = i + 1 < _index.Count ? _index[i + 1].firstKey : null;

            // Block overlaps [from, to] when blockStart <= to AND blockEnd > from.
            bool beforeTo = to  == null || cmp.Compare(blockStart, to)  <= 0;
            bool afterFrom = from == null || blockEnd == null || cmp.Compare(blockEnd, from) > 0;

            if (beforeTo && afterFrom) count++;
        }
        return count;
    }

    /// <summary>
    /// Binary-searches the sparse index for the last block whose first key is
    /// ≤ <paramref name="key"/>. Returns <c>(-1, -1)</c> if the key precedes the
    /// first block. The <c>end</c> value is the exclusive byte offset of the block's
    /// last byte — either the next block's start or <c>_bloomOffset</c> for the
    /// last block.
    /// </summary>
    private (long start, long end) FindBlockBounds(byte[] key)
    {
        int lo = 0, hi = _index.Count - 1, result = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            int cmp = ByteArrayComparer.Instance.Compare(_index[mid].firstKey, key);
            if (cmp <= 0) { result = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (result < 0) return (-1L, -1L);
        long start = _index[result].offset;
        long end = result + 1 < _index.Count ? _index[result + 1].offset : _bloomOffset;
        return (start, end);
    }

    /// <summary>
    /// Reads the 16-byte footer to locate the bloom filter and index sections, then loads both
    /// into memory, rebuilding them if they are damaged.
    /// </summary>
    private (List<(byte[] firstKey, long offset)> index, BloomFilter bloom, long bloomOffset) ReadMetadata()
    {
        // End of the file: [bloom filter] [index] [checksum (8), from 2.3.0] [footer (16)]
        long footerStart = _stream.Length - SSTableWriter.FooterSize;
        if (footerStart < 0) throw Damaged();
        Span<byte> footer = stackalloc byte[SSTableWriter.FooterSize];
        ReadAt(_handle, footer, footerStart);
        long bloomOffset = BinaryPrimitives.ReadInt64LittleEndian(footer);
        long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(footer[8..]);
        if (bloomOffset < 0 || bloomOffset > footerStart) throw Damaged();

        var sections = new byte[footerStart - bloomOffset];
        ReadAt(_handle, sections, bloomOffset);
        return TryParseMetadata(sections, footer, indexOffset - bloomOffset, out var index, out var bloom)
            ? (index, bloom, bloomOffset)
            : RebuildMetadata(bloomOffset);
    }

    private InvalidDataException Damaged() => new($"SSTable '{Path}' is damaged and can't be read.");

    // Returns false if the sections fail their checksum or, in files without one, make no sense.
    private static bool TryParseMetadata(ReadOnlySpan<byte> data, ReadOnlySpan<byte> footer, long indexStart,
        out List<(byte[] firstKey, long offset)> index, out BloomFilter bloom)
    {
        index = [];
        bloom = null!;

        if (data.Length >= SSTableWriter.ChecksumSize
            && BinaryPrimitives.ReadUInt32LittleEndian(data[^4..]) == SSTableWriter.ChecksumMagic)
        {
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(data[^8..]);
            data = data[..^SSTableWriter.ChecksumSize];
            if (SSTableWriter.MetadataChecksum(data, footer) != stored) return false;
        }

        if (indexStart < 8 || indexStart > data.Length - 4) return false;
        int hashCount = BinaryPrimitives.ReadInt32LittleEndian(data);
        int bitCount = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (hashCount < 1 || bitCount < 1 || bitCount != indexStart - 8) return false;
        var bits = new bool[bitCount];
        for (int i = 0; i < bitCount; i++)
        {
            byte bit = data[8 + i];
            if (bit > 1) return false;
            bits[i] = bit == 1;
        }

        var rest = data[(int)indexStart..];
        int count = BinaryPrimitives.ReadInt32LittleEndian(rest);
        rest = rest[4..];
        for (int i = 0; i < count; i++)
        {
            if (rest.Length < 4) return false;
            int keyLength = BinaryPrimitives.ReadInt32LittleEndian(rest);
            if (keyLength < 0 || rest.Length - 12 < keyLength) return false;
            long offset = BinaryPrimitives.ReadInt64LittleEndian(rest[(4 + keyLength)..]);
            index.Add((rest.Slice(4, keyLength).ToArray(), offset));
            rest = rest[(12 + keyLength)..];
        }
        if (count < 0 || !rest.IsEmpty) return false;

        bloom = new BloomFilter(bits, hashCount);
        return true;
    }

    // Reads every data block to recreate the index and bloom filter. The blocks have to end exactly
    // where the footer says, so a damaged block or offset is never mistaken for the end of the data.
    private (List<(byte[] firstKey, long offset)> index, BloomFilter bloom, long bloomOffset) RebuildMetadata(long bloomOffset)
    {
        var index = new List<(byte[] firstKey, long offset)>();
        var keys = new List<byte[]>();
        long position = 0;
        while (TryReadBlockAt(position, out var block, out long next))
        {
            bool first = true;
            foreach (var (key, _) in ParseEntries(block))
            {
                if (first) index.Add((key, position));
                first = false;
                keys.Add(key);
            }
            position = next;
        }
        if (position != bloomOffset) throw Damaged();

        var bloom = new BloomFilter(Math.Max(1, keys.Count));
        foreach (var key in keys) bloom.Add(key);
        return (index, bloom, bloomOffset);
    }

    private bool TryReadBlockAt(long start, out byte[] block, out long end)
    {
        block = [];
        end = start;
        Span<byte> header = stackalloc byte[5];
        if (_stream.Length - start < header.Length) return false;
        ReadAt(_handle, header, start);
        long length = 9L + BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (length < 9 || length > _stream.Length - start) return false;
        try { block = ReadBlock(start, start + length); }
        catch (InvalidDataException) { return false; }
        end = start + length;
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _stream.Dispose();
    }
}
