using Windows.Win32.Storage.FileSystem;
using ReFSBees;

// --- Configuration ---
var driveLetter = args.Length > 0 ? args[0] : "Z:";
var hashTableSizeMB = 128; // 128 MB hash table (~4M entries)
var hashTableSize = (long)hashTableSizeMB * 1024 * 1024;

Console.WriteLine($"ReFSBees - Best-Effort Deduplication for ReFS");
Console.WriteLine($"  Volume:     {driveLetter}");
Console.WriteLine($"  Hash table: {hashTableSizeMB} MB. This fits {hashTableSize / 32} entries.");

// --- Initialize components ---
using var volume = new VolumeHandle(driveLetter);
Console.WriteLine($"  Cluster:    {volume.ClusterSize} bytes");
Console.WriteLine($"  State dir:  {volume.StateDirectory}");

var hashTablePath = Path.Combine(volume.StateDirectory, "refsbees-hashtable.dat");
using var hashTable = new HashTable(hashTablePath, hashTableSize);

var scanner = new UsnScanner(volume);
var hasher = new BlockHasher(volume, hashTable);
var resolver = new DuplicateResolver(volume, hashTable);
var deduper = new DedupAgent(volume);
var stateStore = new StateStore(volume.StateDirectory);

// --- Load state ---
var state = stateStore.Load();
Console.WriteLine();

// --- Validate journal ---
var (journalId, firstUsn, nextUsn) = scanner.QueryJournal();
Console.WriteLine($"  Journal ID: {journalId}");
Console.WriteLine($"  First USN:  {firstUsn}");
Console.WriteLine($"  Next USN:   {nextUsn}");

if (state.JournalId != 0 && state.JournalId != journalId)
{
    Console.WriteLine("  Journal ID mismatch — forcing full re-scan.");
    state = new ScanState();
}
state.JournalId = journalId;

var shutdownEvent = new ManualResetEvent(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdownEvent.Set();
};

// --- Phase 1: Initial scan (if not yet completed) ---
if (!state.InitialScanComplete)
{
    Console.WriteLine();
    Console.WriteLine("=== Initial full volume scan ===");

    var fileCount = 0;
    var dedupCount = 0;

    foreach (var fileRef in scanner.EnumerateAllFiles(state.InitialScanCursor))
    {
        fileCount++;
        if (fileCount % 1000 == 0)
        {
            Console.Write($"\r  Scanned {fileCount} files, {deduper.OperationsPerformed} dedup ops, {deduper.BytesDeduplicated / (1024 * 1024)} MB saved");
            // Periodic state save
            state.InitialScanCursor = fileRef.FileReferenceNumber;
            stateStore.Save(state);
            hashTable.Flush();

            if (shutdownEvent.WaitOne(0))
            {
                break;
            }
        }

        dedupCount += ProcessFile(fileRef.FileId, hasher, resolver, deduper);
    }

    Console.WriteLine($"\r  Scanned {fileCount} files, {deduper.OperationsPerformed} dedup ops, {deduper.BytesDeduplicated / (1024 * 1024)} MB saved");

    state.InitialScanComplete = true;
    // Save the current journal position so incremental starts from here
    (_, _, nextUsn) = scanner.QueryJournal();
    state.LastUsn = nextUsn;
    stateStore.Save(state);
    hashTable.Flush();

    Console.WriteLine($"  Initial scan complete. {dedupCount} duplicate regions found.");
}

if (!shutdownEvent.WaitOne(0))
{
    // --- Phase 2: Incremental deduplication loop ---
    Console.WriteLine();
    Console.WriteLine("=== Incremental deduplication ===");
}

while (!shutdownEvent.WaitOne(0))
{
    // Re-validate journal
    var (currentJournalId, _, _) = scanner.QueryJournal();
    if (currentJournalId != state.JournalId)
    {
        Console.WriteLine("  Journal ID changed - full re-scan required. Restart the daemon.");
        break;
    }

    var changes = scanner.ReadJournalChanges(state.LastUsn, out var newNextUsn);
    var changeList = changes.ToList();

    if (changeList.Count > 0)
    {
        // Deduplicate changed file IDs (same file may appear multiple times in the journal)
        var uniqueFiles = changeList
            .GroupBy(static f => f.FileId)
            .Select(static g => g.First())
            .ToArray();

        Console.WriteLine($"  {uniqueFiles.Length} changed files detected (USN {state.LastUsn} → {newNextUsn})");

        foreach (var fileRef in uniqueFiles)
        {
            ProcessFile(fileRef.FileId, hasher, resolver, deduper);
        }

        state.LastUsn = newNextUsn;
        stateStore.Save(state);
        hashTable.Flush();

        Console.WriteLine($"  Stats: {deduper.OperationsPerformed} ops, {deduper.BytesDeduplicated / (1024 * 1024)} MB saved, {deduper.ErrorsEncountered} errors");
    }

    // Poll interval — wait a bit before checking again
    if (shutdownEvent.WaitOne(2000))
    {
        break;
    }
}

// --- Shutdown ---
Console.WriteLine();
Console.WriteLine("Shutting down...");
hashTable.Flush();
stateStore.Save(state);
Console.WriteLine($"Final stats: {deduper.OperationsPerformed} dedup ops, {deduper.BytesDeduplicated / (1024 * 1024)} MB saved, {deduper.ErrorsEncountered} errors");
return;

// --- Helper ---
static int ProcessFile(FILE_ID_128 fileId, IBlockHasher hasher, IDuplicateResolver resolver, IDedupAgent deduper)
{
    var count = 0;
    foreach (var (existing, candidate) in hasher.HashFile(fileId))
    {
        var request = resolver.Resolve(existing, candidate);
        if (request.HasValue)
        {
            if (deduper.Deduplicate(request.Value))
                count++;
        }
    }
    return count;
}