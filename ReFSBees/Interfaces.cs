using Microsoft.Win32.SafeHandles;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Provides volume-level operations: handle management and cluster size detection.
/// </summary>
public interface IVolumeHandle : IDisposable
{
    /// <summary>Root directory of the volume, with a trailing backslash (e.g. "Z:\").</summary>
    string RootPath { get; }

    /// <summary>Cluster size in bytes (4096 or 65536 for ReFS).</summary>
    int ClusterSize { get; }

    /// <summary>The raw SafeFileHandle for DeviceIoControl calls.</summary>
    SafeFileHandle Handle { get; }

    /// <summary>Whether random access is slow, as on hard drives. False if the drive does not tell.</summary>
    bool HasSeekPenalty { get; }

    /// <summary>Where state is kept, normally the .refsbees directory on this volume.</summary>
    string StateDirectory { get; }

    /// <summary>
    /// File ID of the state directory, whose files are never scanned. If that is on another volume, the ID of the
    /// .refsbees directory on this one. Empty if there is neither.
    /// </summary>
    FILE_ID_128 StateDirectoryId { get; }
}

/// <summary>
/// Reports changed files from the volume's USN journal.
/// </summary>
public interface IUsnScanner
{
    /// <summary>Query the current USN journal state, creating the journal if the volume has none.</summary>
    (ulong JournalId, long FirstUsn, long NextUsn) QueryJournal();

    /// <summary>
    /// Read the next batch of files whose data changed and that have since been closed, and of what was moved.
    /// Returns null if the journal no longer holds the records from <paramref name="startUsn"/> on.
    /// </summary>
    JournalChanges? ReadChanges(ulong journalId, long startUsn);
}

/// <summary>
/// Fixed-size, memory-mapped hash table with LRU eviction.
/// </summary>
public interface IHashTable : IDisposable
{
    /// <summary>Look up a hash value. Returns an empty entry if there is none.</summary>
    HashEntry Lookup(ulong hash);

    /// <summary>
    /// Return the entry with the same hash (possibly <paramref name="entry"/> itself), or insert
    /// <paramref name="entry"/> and return an empty one.
    /// </summary>
    HashEntry LookupOrInsert(HashEntry entry);

    /// <summary>Replace an entry that turned out to be unusable. Does nothing if it is gone.</summary>
    void Replace(HashEntry old, HashEntry replacement);

    /// <summary>Move an entry to the front of its bucket (on confirmed dedup match).</summary>
    void Promote(HashEntry entry);

    /// <summary>Flush dirty pages to disk.</summary>
    void Flush();
}

/// <summary>
/// Handles a block whose hash is already known.
/// </summary>
/// <param name="existing">The known block.</param>
/// <param name="candidate">The block just read.</param>
/// <param name="candidateFile">The candidate's file.</param>
/// <returns>The offset in the candidate's file at which to continue.</returns>
public delegate long DuplicateHandler(HashEntry existing, HashEntry candidate, SharedFile candidateFile);

/// <summary>
/// Reads file blocks and computes xxHash64 hashes.
/// </summary>
public interface IBlockHasher
{
    /// <summary>Statistics: bytes read to be hashed.</summary>
    long BytesRead { get; }

    /// <summary>
    /// Hash the allocated blocks of a file, adding unknown ones to the hash table and
    /// reporting known ones to <paramref name="onDuplicate"/>. Does nothing if the file does not exist anymore.
    /// </summary>
    /// <param name="start">Where to start, normally 0 or the result of an earlier call.</param>
    /// <param name="pause">Makes this return early, but not without making progress.</param>
    /// <returns>Where to continue, or null if the file is done.</returns>
    /// <exception cref="System.ComponentModel.Win32Exception">The file cannot be opened.</exception>
    long? HashFile(FILE_ID_128 fileId, long start, DuplicateHandler onDuplicate, CancellationToken pause = default);
}

/// <summary>
/// Validates candidate duplicates via content comparison and extends matches.
/// </summary>
public interface IDuplicateResolver
{
    /// <summary>
    /// Verify that two blocks are byte-identical and extend the match region.
    /// Returns null if the existing entry is unusable: its file is gone or the content of the block differs.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The existing entry's file is in use.</exception>
    /// <param name="floor">Offset in the candidate's file at which the request starts at the earliest.</param>
    DedupRequest? Resolve(HashEntry existing, HashEntry candidate, SharedFile candidateFile, long floor = 0);
}

/// <summary>
/// Executes block clone operations via FSCTL_DUPLICATE_EXTENTS_TO_FILE.
/// </summary>
public interface IDedupAgent
{
    /// <summary>Verify the request's content again, with writers excluded, and clone it.</summary>
    /// <param name="destReader">Another handle to the destination, if there is one.</param>
    DedupOutcome Deduplicate(DedupRequest request, SharedFile? destReader = null);

    /// <summary>Statistics: bytes of files redirected to shared clusters or turned into holes.</summary>
    long BytesDeduplicated { get; }

    /// <summary>Statistics: total clone operations performed.</summary>
    long OperationsPerformed { get; }

    /// <summary>Statistics: clone operations that failed.</summary>
    long ErrorsEncountered { get; }
}

/// <summary>
/// Persists and loads scan state for crash recovery.
/// </summary>
public interface IStateStore
{
    ScanState Load();
    void Save(ScanState state);
}
