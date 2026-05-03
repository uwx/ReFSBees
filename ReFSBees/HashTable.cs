using System.IO.MemoryMappedFiles;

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

        _mmf = MemoryMappedFile.CreateFromFile(filePath, FileMode.Open, null, tableSize,
            MemoryMappedFileAccess.ReadWrite);
        _view = _mmf.CreateViewAccessor(0, tableSize, MemoryMappedFileAccess.ReadWrite);
    }

    private int GetBucketIndex(ulong hash)
    {
        return (int)(hash % (ulong)_bucketCount);
    }

    private long GetBucketOffset(int bucketIndex)
    {
        return (long)bucketIndex * BucketSize;
    }

    private HashEntry ReadEntry(long offset)
    {
        var hash = _view.ReadUInt64(offset);
        Span<byte> fileIdBytes = stackalloc byte[16];
        ReadArray(_view, offset + 8, fileIdBytes);
        var fileId = new FileId128(fileIdBytes);
        var blockOffset = _view.ReadInt64(offset + 24);
        return new HashEntry(hash, fileId, blockOffset);
    }

    private static void ReadArray(MemoryMappedViewAccessor view, long position, Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = view.ReadByte(position + i);
    }

    private void WriteEntry(long offset, HashEntry entry)
    {
        _view.Write(offset, entry.Hash);
        Span<byte> fileIdBytes = stackalloc byte[16];
        entry.FileId.WriteTo(fileIdBytes);
        WriteArray(_view, offset + 8, fileIdBytes);
        _view.Write(offset + 24, entry.Offset);
    }

    private static void WriteArray(MemoryMappedViewAccessor view, long position, ReadOnlySpan<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
            view.Write(position + i, buffer[i]);
    }

    public HashEntry Lookup(ulong hash)
    {
        var bucketIdx = GetBucketIndex(hash);
        var bucketOffset = GetBucketOffset(bucketIdx);

        for (int i = 0; i < EntriesPerBucket; i++)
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
        var insertPos = Random.Shared.Next(0, EntriesPerBucket);

        // Read the tail entry (will be evicted)
        var evicted = ReadEntry(bucketOffset + (EntriesPerBucket - 1) * EntrySize);

        // Shift entries from insertPos to end-1 down by one
        for (int i = EntriesPerBucket - 1; i > insertPos; i--)
        {
            var prev = ReadEntry(bucketOffset + (i - 1) * EntrySize);
            WriteEntry(bucketOffset + i * EntrySize, prev);
        }

        // Write new entry at insertPos
        WriteEntry(bucketOffset + insertPos * EntrySize, entry);

        return evicted;
    }

    public void Promote(ulong hash, FileId128 fileId, long offset)
    {
        var bucketIdx = GetBucketIndex(hash);
        var bucketOffset = GetBucketOffset(bucketIdx);

        // Find the entry
        for (int i = 0; i < EntriesPerBucket; i++)
        {
            var entry = ReadEntry(bucketOffset + i * EntrySize);
            if (entry.Hash == hash && entry.FileId == fileId && entry.Offset == offset)
            {
                // Shift entries 0..i-1 down by one
                for (int j = i; j > 0; j--)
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
