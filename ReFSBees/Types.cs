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
/// Describes a file reference discovered by the USN scanner.
/// </summary>
public readonly record struct FileReference(long FileReferenceNumber, FILE_ID_128 FileId);

/// <summary>
/// Describes a verified duplicate region ready for block cloning.
/// </summary>
public readonly record struct DedupRequest(
    FILE_ID_128 SourceFileId,
    FILE_ID_128 DestFileId,
    long SourceOffset,
    long DestOffset,
    long Length);

/// <summary>
/// Scan state persisted to disk for crash recovery.
/// </summary>
public class ScanState
{
    public ulong JournalId { get; set; }
    public long LastUsn { get; set; }
    public bool InitialScanComplete { get; set; }
    public long InitialScanCursor { get; set; }
}

[JsonSerializable(typeof(ScanState))]
[JsonSourceGenerationOptions(WriteIndented = true)]
public partial class ReFSBeesSerializationContext : JsonSerializerContext;