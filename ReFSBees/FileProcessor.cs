using System.ComponentModel;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <param name="ResumeAt">Where to continue; null if the file is done.</param>
/// <param name="InUse">The file, or one it has duplicates in, was in use, so that trying again later may help.</param>
public readonly record struct FileResult(long? ResumeAt, bool InUse);

/// <summary>Runs files through the hash, resolve and clone stages. Thread-safe.</summary>
public sealed class FileProcessor(
    IVolumeHandle volume, IHashTable hashTable, IBlockHasher hasher, IDuplicateResolver resolver, IDedupAgent agent,
    CloneTracker? tracker = null)
{
    private long _unreadableFiles;

    public long UnreadableFiles => Interlocked.Read(ref _unreadableFiles);

    /// <param name="start">Where to continue, from an earlier result.</param>
    /// <param name="pause">Makes this return early, but not without making progress.</param>
    public FileResult Process(FILE_ID_128 fileId, long start = 0, CancellationToken pause = default)
    {
        var inUse = false;
        long? resumeAt = null;
        var floor = 0L; // everything before this has been cloned
        DedupRequest? exhausted = null; // the last request whose source clusters could not be shared any further

        try
        {
            resumeAt = hasher.HashFile(fileId, start, OnDuplicate, pause);
        }
        catch (Exception ex) when ((ex is IOException or Win32Exception)
                                   && FileHelper.IsTemporary(ex is Win32Exception win32 ? win32.NativeErrorCode : ex.HResult & 0xFFFF))
        {
            inUse = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Checksum errors and the like only affect this file.
            Interlocked.Increment(ref _unreadableFiles);
            Console.Error.WriteLine($"Skipping file {fileId}: {ex.Message}");
        }
        return new FileResult(resumeAt, inUse);

        long OnDuplicate(HashEntry existing, HashEntry candidate, SharedFile candidateFile)
        {
            if (!IsExhausted(existing)
                && resolver.Resolve(existing, candidate, candidateFile, floor) is { } request)
            {
                var outcome = DedupOutcome.Shared;
                if (request.AlreadyShared)
                    tracker?.Add(request, changed: false);
                else
                    outcome = agent.Deduplicate(request, candidateFile);
                if (outcome != DedupOutcome.SourceFull)
                {
                    inUse |= outcome == DedupOutcome.InUse;
                    hashTable.Promote(existing);

                    // If nothing was cloned, a later match may still extend back over this region.
                    var end = request.DestOffset + request.Length;
                    if (outcome == DedupOutcome.Shared)
                        floor = end;
                    return end;
                }
                exhausted = request;
            }

            // The existing block is of no use to later files, but this one is.
            hashTable.Replace(existing, candidate);
            return candidate.Offset + volume.ClusterSize;
        }

        bool IsExhausted(HashEntry entry)
            => exhausted is { } request
               && entry.FileId == request.SourceFileId
               && entry.Offset >= request.SourceOffset
               && entry.Offset < request.SourceOffset + request.Length;
    }
}
