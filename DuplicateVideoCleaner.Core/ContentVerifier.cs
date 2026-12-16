using System.Buffers;
using System.Security.Cryptography;

namespace DuplicateVideoCleaner;

// Optional exact-duplicate check for two scanned files of the same size. Cheap samples from the
// start, middle and end are compared first; only files whose samples match are hashed in full
// (SHA-256). Each file is read through a read-only handle and must still match its scan snapshot
// before and after reading, so a file that changes while it is read is never reported identical.
// Full hashes are cached for one verification pass by file identity, size and timestamps.
internal sealed class ContentVerifier
{
    internal const int SampleBytes = 64 * 1024;
    private const int BufferBytes = 1024 * 1024;
    private const int CacheCapacity = 4096;
    private readonly object Gate = new();
    private readonly Dictionary<string, byte[]> HashCache = new(StringComparer.Ordinal);
    private readonly Queue<string> CacheOrder = new();

    // True when every byte matches. Throws IOException when a file cannot be read or changed.
    internal bool AreIdentical(VideoCandidate file, VideoCandidate reference, CancellationToken cancellationToken = default)
    {
        if (file.Size != reference.Size) return false;
        // Two names (hard links) for one file are the same bytes.
        // Both names must still match the scan.
        if (file.FileIdentity is not null && file.FileIdentity == reference.FileIdentity)
        {
            Read(file, _ => { });
            Read(reference, _ => { });
            return true;
        }
        if (file.Size > 3L * SampleBytes && !SamplesMatch(file, reference, cancellationToken)) return false;
        return Hash(file, cancellationToken).AsSpan().SequenceEqual(Hash(reference, cancellationToken));
    }


    // Work counters for Activity: bytes read, full hashes computed and hashes served from the cache.
    private long _bytesRead, _hashesComputed, _hashCacheHits;
    internal ContentVerifierCounters Counters => new(Interlocked.Read(ref _bytesRead), Interlocked.Read(ref _hashesComputed), Interlocked.Read(ref _hashCacheHits));

    // Never use scan-time hashes here. An in-place edit may preserve size and timestamps.
    // percent is called each time the share of bytes compared reaches a new whole percent.
    internal static bool StillIdentical(FileStream file, FileStream survivor, long size, Action<int>? percent = null)
    {
        if (file.Length != size || survivor.Length != size) return false;
        file.Position = survivor.Position = 0;
        var length = (int)Math.Min(BufferBytes, size);
        var first = ArrayPool<byte>.Shared.Rent(length);
        var second = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var reported = -1;
            for (long remaining = size; remaining > 0;)
            {
                var done = (int)((size - remaining) * 100 / size);
                if (percent is not null && done != reported) percent(reported = done);
                var count = (int)Math.Min(length, remaining);
                file.ReadExactly(first, 0, count);
                survivor.ReadExactly(second, 0, count);
                if (!first.AsSpan(0, count).SequenceEqual(second.AsSpan(0, count))) return false;
                remaining -= count;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(first);
            ArrayPool<byte>.Shared.Return(second);
        }
    }

    private bool SamplesMatch(VideoCandidate file, VideoCandidate reference, CancellationToken cancellationToken)
    {
        long[] offsets = [0, file.Size / 2 - SampleBytes / 2, file.Size - SampleBytes];
        return Sample(file, offsets, cancellationToken).AsSpan().SequenceEqual(Sample(reference, offsets, cancellationToken));
    }

    private byte[] Sample(VideoCandidate file, long[] offsets, CancellationToken cancellationToken)
    {
        var result = new byte[offsets.Length * SampleBytes];
        Read(file, stream =>
        {
            for (var index = 0; index < offsets.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Position = offsets[index];
                stream.ReadExactly(result, index * SampleBytes, SampleBytes);
                Interlocked.Add(ref _bytesRead, SampleBytes);
            }
        });
        return result;
    }

    private byte[] Hash(VideoCandidate file, CancellationToken cancellationToken)
    {
        var key = CacheKey(file);
        if (key is not null)
            lock (Gate)
                if (HashCache.TryGetValue(key, out var cached))
                {
                    // A cached hash is only valid while the file still matches the scan.
                    Read(file, _ => { });
                    Interlocked.Increment(ref _hashCacheHits);
                    return cached;
                }
        byte[] hash = [];
        Read(file, stream =>
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
            try
            {
                long total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, BufferBytes)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sha.AppendData(buffer, 0, read);
                    total += read;
                }
                Interlocked.Add(ref _bytesRead, total);
                if (total != file.Size) throw new FileChangedException(file.FullPath);
                Interlocked.Increment(ref _hashesComputed);
                hash = sha.GetHashAndReset();
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        });
        if (key is not null)
            lock (Gate)
            {
                if (HashCache.TryAdd(key, hash))
                {
                    CacheOrder.Enqueue(key);
                    while (CacheOrder.Count > CacheCapacity) HashCache.Remove(CacheOrder.Dequeue());
                }
            }
        return hash;
    }

    // Other programs may keep the file open, but its identity, size and times must still match
    // the scan before and after reading.
    private static void Read(VideoCandidate file, Action<FileStream> read)
    {
        using var stream = WindowsProbeSandbox.OpenReadOnlyMedia(file.FullPath, allowWriters: true);
        FileSnapshot.ValidateReadHandle(stream.SafeFileHandle, file);
        read(stream);
        FileSnapshot.ValidateReadHandle(stream.SafeFileHandle, file);
    }

    private static string? CacheKey(VideoCandidate file) => file.FileIdentity is null || file.LastWriteTimeUtc is null || file.CreationTimeUtc is null
        ? null
        : $"{file.FileIdentity}|{file.Size}|{file.LastWriteTimeUtc.Value.Ticks}|{file.CreationTimeUtc.Value.Ticks}";
}

internal readonly record struct ContentVerifierCounters(long BytesRead, long HashesComputed, long HashCacheHits)
{
    public static ContentVerifierCounters operator -(ContentVerifierCounters after, ContentVerifierCounters before) =>
        new(after.BytesRead - before.BytesRead, after.HashesComputed - before.HashesComputed, after.HashCacheHits - before.HashCacheHits);
}
