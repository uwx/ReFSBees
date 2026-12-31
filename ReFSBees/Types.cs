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

/// <summary>Files changed since a USN, and the USN to continue from.</summary>
public readonly record struct JournalChanges(IReadOnlyCollection<FILE_ID_128> Files, long NextUsn);

/// <summary>
/// Scan state persisted to disk for crash recovery.
/// </summary>
public sealed class ScanState
{
    public ulong JournalId { get; set; }
    public long LastUsn { get; set; }
    public bool InitialScanComplete { get; set; }

    /// <summary>IDs of directories the initial scan has yet to visit; null if it has not started.</summary>
    public List<string>? PendingDirectories { get; set; }
}

[JsonSerializable(typeof(ScanState))]
[JsonSourceGenerationOptions(WriteIndented = true)]
public partial class ReFSBeesSerializationContext : JsonSerializerContext;
