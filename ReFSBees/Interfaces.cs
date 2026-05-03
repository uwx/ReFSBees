namespace ReFSBees;

/// <summary>
/// Provides volume-level operations: handle management and cluster size detection.
/// </summary>
public interface IVolumeHandle : IDisposable
{
    /// <summary>Volume path (e.g. "\\.\Z:").</summary>
    string VolumePath { get; }

    /// <summary>Cluster size in bytes (4096 or 65536 for ReFS).</summary>
    int ClusterSize { get; }

    /// <summary>The raw SafeFileHandle for DeviceIoControl calls.</summary>
    Microsoft.Win32.SafeHandles.SafeFileHandle Handle { get; }

    /// <summary>Path to the .refsbees state directory on this volume.</summary>
    string StateDirectory { get; }
}

/// <summary>
/// Scans a volume for files to process, both initial and incremental.
/// </summary>
public interface IUsnScanner
{
    /// <summary>
    /// Perform a full volume enumeration via FSCTL_ENUM_USN_DATA.
    /// Yields file references for every file on the volume.
    /// </summary>
    IEnumerable<FileReference> EnumerateAllFiles(long startCursor = 0);

    /// <summary>
    /// Read USN journal entries from the given USN forward.
    /// Yields file references for files with data changes.
    /// </summary>
    IEnumerable<FileReference> ReadJournalChanges(long startUsn, out long nextUsn);

    /// <summary>
    /// Query the current USN journal state.
    /// </summary>
    (ulong JournalId, long FirstUsn, long NextUsn) QueryJournal();
}

/// <summary>
/// Fixed-size, memory-mapped hash table with LRU eviction.
/// </summary>
public interface IHashTable : IDisposable
{
    /// <summary>
    /// Look up a hash value. Returns the entry if found, or an empty entry if not.
    /// </summary>
    HashEntry Lookup(ulong hash);

    /// <summary>
    /// Insert or update an entry. Returns the previous entry at that slot (may be empty).
    /// </summary>
    HashEntry Insert(HashEntry entry);

    /// <summary>
    /// Promote an entry to the front of its bucket (on confirmed dedup match).
    /// </summary>
    void Promote(ulong hash, FileId128 fileId, long offset);

    /// <summary>
    /// Flush dirty pages to disk.
    /// </summary>
    void Flush();
}

/// <summary>
/// Reads file blocks and computes xxHash64 hashes.
/// </summary>
public interface IBlockHasher
{
    /// <summary>
    /// Hash all allocated blocks of a file. For each block, checks the hash table
    /// and yields candidate duplicate pairs on hash hits.
    /// </summary>
    IEnumerable<(HashEntry Existing, HashEntry New)> HashFile(FileId128 fileId);
}

/// <summary>
/// Validates candidate duplicates via content comparison and extends matches.
/// </summary>
public interface IDuplicateResolver
{
    /// <summary>
    /// Verify that two blocks are byte-identical and extend the match region.
    /// Returns a DedupRequest if verified, or null if it was a hash collision.
    /// </summary>
    DedupRequest? Resolve(HashEntry existing, HashEntry candidate);
}

/// <summary>
/// Executes block clone operations via FSCTL_DUPLICATE_EXTENTS_TO_FILE.
/// </summary>
public interface IDedupAgent
{
    /// <summary>
    /// Execute a verified dedup request. Returns true if the clone succeeded.
    /// </summary>
    bool Deduplicate(DedupRequest request);

    /// <summary>Statistics: total bytes deduplicated.</summary>
    long BytesDeduplicated { get; }

    /// <summary>Statistics: total operations performed.</summary>
    int OperationsPerformed { get; }

    /// <summary>Statistics: total errors encountered.</summary>
    int ErrorsEncountered { get; }
}

/// <summary>
/// Persists and loads scan state for crash recovery.
/// </summary>
public interface IStateStore
{
    ValueTask<ScanState> LoadAsync(CancellationToken cancellationToken = default);
    ValueTask SaveAsync(ScanState state, CancellationToken cancellationToken = default);
}
