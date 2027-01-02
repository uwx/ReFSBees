using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Represents an entry in the hash table: hash + file identity + offset.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8, Size = 32)]
public readonly record struct HashEntry(ulong Hash, FILE_ID_128 FileId, long Offset)
{
    public bool IsEmpty => Hash == 0 && FileId.IsEmpty && Offset == 0;
}

/// <summary>
/// Describes a duplicate region. The destination's clusters are replaced by the source's.
/// </summary>
/// <param name="AlreadyShared">Both regions already use the same clusters, so there is nothing to clone.</param>
public readonly record struct DedupRequest(
    FILE_ID_128 SourceFileId,
    FILE_ID_128 DestFileId,
    long SourceOffset,
    long DestOffset,
    long Length,
    bool AlreadyShared = false);

public enum DedupOutcome
{
    /// <summary>The region is now shared as far as possible.</summary>
    Shared,

    /// <summary>The region was not (fully) cloned: a file changed, the match is too small, or an error occurred.</summary>
    Skipped,

    /// <summary>Someone else is using a file or wants to, or it could not be opened for another reason.</summary>
    InUse,

    /// <summary>ReFS refuses further references to a source cluster.</summary>
    SourceFull,
}

/// <summary>A file no longer has the content it had before it was deduplicated. Not to be continued from.</summary>
public sealed class CorruptionException(string message) : Exception(message)
{
    public const int ExitCode = 3;

    public const string Advice = "Stopped to prevent further damage. Restore the file from a backup and check the disk before running ReFSBees again.";
}

/// <summary>What happened on a volume since a USN, and the USN to continue from.</summary>
/// <param name="Files">Files whose data changed.</param>
/// <param name="MovedFiles">Files that were only renamed or moved.</param>
/// <param name="MovedDirectories">Directories that were renamed or moved.</param>
public readonly record struct JournalChanges(
    IReadOnlyCollection<FILE_ID_128> Files, IReadOnlyCollection<FILE_ID_128> MovedFiles,
    IReadOnlyCollection<FILE_ID_128> MovedDirectories, long NextUsn);

/// <summary>
/// Scan state persisted to disk for crash recovery.
/// </summary>
public sealed class ScanState
{
    public ulong JournalId { get; set; }
    public long LastUsn { get; set; }

    /// <summary>False while the whole volume is being scanned.</summary>
    public bool ScanComplete { get; set; }

    /// <summary>When the last scan of the whole volume was completed.</summary>
    public DateTime LastScan { get; set; }

    /// <summary>IDs of directories the scan has yet to visit; null if it has not started.</summary>
    public List<string>? PendingDirectories { get; set; }

    /// <summary>Files waiting to be processed, from directories visited and from journal records read.</summary>
    public List<QueuedFile>? Files { get; set; }

    /// <summary>Size of the blocks in the hash table; 0 in states from before it was configurable.</summary>
    public int BlockSize { get; set; }

    /// <summary>Files and directories that were in use.</summary>
    public List<RetryEntry>? Retries { get; set; }

    /// <summary>Total bytes freed by deduplication across runs.</summary>
    public long SavedBytes { get; set; }

    /// <summary>Total clone operations performed across runs.</summary>
    public long SavedClones { get; set; }

    /// <summary>When the saved-space statistics were last updated.</summary>
    public DateTime? SavedUpdated { get; set; }
}

[JsonSerializable(typeof(ScanState))]
public partial class ReFSBeesSerializationContext : JsonSerializerContext;
