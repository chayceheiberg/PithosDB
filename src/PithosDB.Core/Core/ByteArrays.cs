namespace PithosDB.Core.Core;

/// <summary>
/// Copies arrays that cross the public API. The database keeps its own arrays and never hands
/// them out, so callers can reuse or change theirs at any time.
/// </summary>
internal static class ByteArrays
{
    public static byte[] Copy(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.AsSpan().ToArray();
    }

    public static byte[]? CopyOrNull(byte[]? source) => source?.AsSpan().ToArray();

    /// <summary>
    /// Yields scan results, copying the entries whose arrays belong to the database. Each is copied
    /// only when the caller reaches it, so this costs nothing up front and holds no lock.
    /// </summary>
    public static IEnumerable<(byte[] key, byte[] value)> HandOut(
        IEnumerable<(byte[] key, byte[] value, bool shared)> entries)
    {
        foreach (var (key, value, shared) in entries)
            yield return shared ? (Copy(key), Copy(value)) : (key, value);
    }
}
