using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace ReFSBees;

/// <summary>
/// Represents an entry in the hash table: hash + file identity + offset.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8, Size = 32)]
public readonly record struct HashEntry(ulong Hash, FileId128 FileId, long Offset)
{
    public bool IsEmpty => Hash == 0 && FileId.IsEmpty && Offset == 0;
}

/// <summary>
/// 128-bit file ID wrapper for FILE_ID_128.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8, Size = 16)]
public readonly record struct FileId128 : IComparable<FileId128>
{
    public long LowPart => _lo;
    public long HighPart => _hi;
    
    private readonly long _lo;
    private readonly long _hi;

    public FileId128(ReadOnlySpan<byte> bytes)
    {
        _lo = BitConverter.ToInt64(bytes);
        _hi = BitConverter.ToInt64(bytes[8..]);
    }

    public FileId128(long lo, long hi)
    {
        _lo = lo;
        _hi = hi;
    }

    public bool IsEmpty => _lo == 0 && _hi == 0;

    public void WriteTo(Span<byte> dest)
    {
        BitConverter.TryWriteBytes(dest, _lo);
        BitConverter.TryWriteBytes(dest[8..], _hi);
    }

    public int CompareTo(FileId128 other)
    {
        int c = _hi.CompareTo(other._hi);
        return c != 0 ? c : _lo.CompareTo(other._lo);
    }

    public override string ToString() => $"{_hi:X16}{_lo:X16}";
}

/// <summary>
/// Describes a file reference discovered by the USN scanner.
/// </summary>
public readonly record struct FileReference(long FileReferenceNumber, FileId128 FileId);

/// <summary>
/// Describes a verified duplicate region ready for block cloning.
/// </summary>
public readonly record struct DedupRequest(
    FileId128 SourceFileId,
    FileId128 DestFileId,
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