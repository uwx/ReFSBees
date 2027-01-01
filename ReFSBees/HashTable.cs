using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace ReFSBees;

/// <summary>
/// Fixed-size, memory-mapped hash table with per-bucket LRU eviction.
/// Entry: xxHash64(8) + FILE_ID_128(16) + Offset(8) = 32 bytes
/// Bucket: 4096 bytes = 128 entries per bucket (one memory page)
/// Thread-safe: each bucket is guarded by one of a fixed set of striped locks.
/// </summary>
public sealed class HashTable : IHashTable
{
    public const int EntrySize = 32;
    public const int BucketSize = 4096;
    public const int EntriesPerBucket = BucketSize / EntrySize; // 128

    private const int LockStripes = 1024;

    private readonly FileStream _file;
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeMemoryMappedViewHandle _viewHandle;
    private readonly ulong _bucketCount;
    private readonly Lock[] _locks;
    private long _evictions;

    /// <summary>How many entries have been dropped to make room since the table was opened.</summary>
    public long Evictions => Interlocked.Read(ref _evictions);

    public long Capacity => (long)_bucketCount * EntriesPerBucket;

    /// <summary>
    /// Whether there is a table of this size. The bucket of a hash depends on the size, so any other is unusable.
    /// </summary>
    public static bool Exists(string filePath, long tableSize)
        => new FileInfo(filePath) is { Exists: true } file && file.Length == tableSize - tableSize % BucketSize;

    /// <summary>Open the table, or create an empty one if there is none of this size.</summary>
    public HashTable(string filePath, long tableSize)
    {
        tableSize -= tableSize % BucketSize;
        if (tableSize <= 0)
            throw new ArgumentException($"Table size too small, need at least {BucketSize} bytes.", nameof(tableSize));

        _bucketCount = (ulong)(tableSize / BucketSize);
        _locks = new Lock[(int)Math.Min(_bucketCount, LockStripes)];
        for (var i = 0; i < _locks.Length; i++)
            _locks[i] = new Lock();

        if (!Exists(filePath, tableSize))
        {
            using var fs = File.Create(filePath);
            fs.SetLength(tableSize);
        }

        _file = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        _mmf = MemoryMappedFile.CreateFromFile(
            _file, null, tableSize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _mmf.CreateViewAccessor(0, tableSize, MemoryMappedFileAccess.ReadWrite);
        _viewHandle = _view.SafeMemoryMappedViewHandle;
    }

    private Lock LockFor(ulong hash) => _locks[(int)(hash % _bucketCount % (ulong)_locks.Length)];

    /// <summary>The bucket for a hash. Only valid while its lock is held and the table is not disposed.</summary>
    private unsafe Span<HashEntry> BucketFor(ulong hash)
        => new((byte*)_viewHandle.DangerousGetHandle() + hash % _bucketCount * BucketSize, EntriesPerBucket);

    private static int IndexOfHash(ReadOnlySpan<HashEntry> bucket, ulong hash)
    {
        for (var i = 0; i < bucket.Length; i++)
        {
            if (bucket[i].Hash == hash && !bucket[i].IsEmpty)
                return i;
        }
        return -1;
    }

    private void InsertAtRandom(Span<HashEntry> bucket, HashEntry entry)
    {
        var last = bucket.IndexOf(default(HashEntry)); // use up free slots before dropping anything
        if (last < 0)
        {
            last = bucket.Length - 1;
            Interlocked.Increment(ref _evictions);
        }

        // Shift everything from the insertion point down by one, up to the free slot or the end.
        var position = Random.Shared.Next(last + 1);
        bucket[position..last].CopyTo(bucket[(position + 1)..]);
        bucket[position] = entry;
    }

    public HashEntry Lookup(ulong hash)
    {
        lock (LockFor(hash))
        {
            var bucket = BucketFor(hash);
            var index = IndexOfHash(bucket, hash);
            return index < 0 ? default : bucket[index];
        }
    }

    public HashEntry LookupOrInsert(HashEntry entry)
    {
        lock (LockFor(entry.Hash))
        {
            var bucket = BucketFor(entry.Hash);
            var index = IndexOfHash(bucket, entry.Hash);
            if (index >= 0)
                return bucket[index];

            InsertAtRandom(bucket, entry);
            return default;
        }
    }

    public void Replace(HashEntry old, HashEntry replacement)
    {
        lock (LockFor(old.Hash))
        {
            var bucket = BucketFor(old.Hash);
            var index = bucket.IndexOf(old);
            if (index >= 0)
                bucket[index] = replacement;
        }
    }

    public void Promote(HashEntry entry)
    {
        lock (LockFor(entry.Hash))
        {
            var bucket = BucketFor(entry.Hash);
            var index = bucket.IndexOf(entry);
            if (index <= 0)
                return;

            bucket[..index].CopyTo(bucket[1..]);
            bucket[0] = entry;
        }
    }

    public void Flush()
    {
        _view.Flush();
        _file.Flush(flushToDisk: true); // the state that is saved next relies on it
    }

    public void Dispose()
    {
        _view.Flush();
        _view.Dispose();
        _mmf.Dispose();
        _file.Dispose();
    }
}
