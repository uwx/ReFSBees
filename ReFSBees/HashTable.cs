using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using Windows.Win32.Storage.FileSystem;
using Microsoft.Win32.SafeHandles;

namespace ReFSBees;

/// <summary>
/// Fixed-size, memory-mapped hash table with per-bucket LRU eviction.
/// Entry: xxHash64(8) + FILE_ID_128(16) + Offset(8) = 32 bytes
/// Bucket: 4096 bytes = 128 entries per bucket (one memory page)
/// </summary>
public sealed class HashTable : IHashTable
{
    public const int EntrySize = 32;
    public const int BucketSize = 4096;
    public const int EntriesPerBucket = BucketSize / EntrySize; // 128

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _tableSize;
    private readonly int _bucketCount;
    private readonly string _filePath;
    private readonly SafeMemoryMappedViewHandle _viewHandle;

    public HashTable(string filePath, long tableSize)
    {
        _filePath = filePath;
        _tableSize = tableSize;
        _bucketCount = (int)(tableSize / BucketSize);

        if (_bucketCount == 0)
            throw new ArgumentException("Table size too small, need at least 4096 bytes.");

        // Create or open the backing file
        var exists = File.Exists(filePath);
        if (!exists)
        {
            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            fs.SetLength(tableSize);
        }

        _mmf = MemoryMappedFile.CreateFromFile(filePath, FileMode.Open, null, tableSize, MemoryMappedFileAccess.ReadWrite);
        _view = _mmf.CreateViewAccessor(0, tableSize, MemoryMappedFileAccess.ReadWrite);
        _viewHandle = _view.SafeMemoryMappedViewHandle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetBucketIndex(ulong hash)
    {
        return (int)(hash % (ulong)_bucketCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetBucketOffset(int bucketIndex)
    {
        return (ulong)bucketIndex * BucketSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private HashEntry ReadEntry(ulong offset)
    {
        return _viewHandle.Read<HashEntry>(offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteEntry(ulong offset, HashEntry entry)
    {
        _viewHandle.Write(offset, entry);
    }

    public HashEntry Lookup(ulong hash)
    {
        var bucketIdx = GetBucketIndex(hash);
        var bucketOffset = GetBucketOffset(bucketIdx);

        for (uint i = 0; i < EntriesPerBucket; i++)
        {
            var entry = ReadEntry(bucketOffset + i * EntrySize);
            if (entry.Hash == hash && !entry.IsEmpty)
                return entry;
        }

        return default;
    }

    public HashEntry Insert(HashEntry entry)
    {
        var bucketIdx = GetBucketIndex(entry.Hash);
        var bucketOffset = GetBucketOffset(bucketIdx);

        // Random insertion position within the bucket
        var insertPos = (uint)Random.Shared.Next(0, EntriesPerBucket);

        // Read the tail entry (will be evicted)
        var evicted = ReadEntry(bucketOffset + (EntriesPerBucket - 1) * EntrySize);

        // Shift entries from insertPos to end-1 down by one
        for (uint i = EntriesPerBucket - 1; i > insertPos; i--)
        {
            var prev = ReadEntry(bucketOffset + (i - 1) * EntrySize);
            WriteEntry(bucketOffset + i * EntrySize, prev);
        }

        // Write new entry at insertPos
        WriteEntry(bucketOffset + insertPos * EntrySize, entry);

        return evicted;
    }

    public void Promote(ulong hash, FILE_ID_128 fileId, long offset)
    {
        var bucketIdx = GetBucketIndex(hash);
        var bucketOffset = GetBucketOffset(bucketIdx);

        // Find the entry
        for (uint i = 0; i < EntriesPerBucket; i++)
        {
            var entry = ReadEntry(bucketOffset + i * EntrySize);
            if (entry.Hash == hash && entry.FileId == fileId && entry.Offset == offset)
            {
                // Shift entries 0..i-1 down by one
                for (uint j = i; j > 0; j--)
                {
                    var prev = ReadEntry(bucketOffset + (j - 1) * EntrySize);
                    WriteEntry(bucketOffset + j * EntrySize, prev);
                }

                // Write to position 0
                WriteEntry(bucketOffset, entry);
                return;
            }
        }
    }

    public void Flush()
    {
        _view.Flush();
    }

    public void Dispose()
    {
        _view.Flush();
        _view.Dispose();
        _mmf.Dispose();
    }
}
