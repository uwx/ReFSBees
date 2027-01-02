using System.Diagnostics;
using System.Numerics;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Scans the whole volume from time to time, and processes changes from the USN journal during and after that.
/// </summary>
public sealed class Daemon : IDisposable
{
    /// <summary>The scan adds files when there are fewer than this in the queue.</summary>
    private const int MinQueued = 1024;

    /// <summary>The journal is not read while there are more, as the queue is part of the saved state.</summary>
    private const int MaxQueued = 100_000;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinCheckpointInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(10);

    private readonly Options _options;
    private readonly int _workers;
    private readonly int _blockSize;
    private readonly string? _temporaryDirectory;
    private readonly CloneLog? _log;
    private readonly VolumeHandle _volume;
    private readonly HashTable _hashTable;
    private readonly UsnScanner _scanner;
    private readonly DedupAgent _agent;
    private readonly BlockHasher _hasher;
    private readonly FileProcessor _processor;
    private readonly StateStore _stateStore;
    private readonly RetryList _retries;
    private readonly OwnChanges _ownChanges = new();
    private readonly FileQueue _queue;
    private readonly CloneTracker _tracker;

    private ScanState _state;
    private DirectoryWalker _walker;
    private long _walkEndUsn; // end of the journal when the walk was finished
    private long _lastCheckpoint;
    private TimeSpan _checkpointInterval = MinCheckpointInterval;
    private bool _unsaved = true; // lets the drive spin down when there is nothing to do
    private long _filesProcessed;
    private long _lastProgress;
    private long _statsSavedBytes;
    private long _statsSavedClones;

    public long BytesDeduplicated => _agent.BytesDeduplicated;
    public long BytesRead => _hasher.BytesRead;
    public long FilesProcessed => Interlocked.Read(ref _filesProcessed);

    public Daemon(Options options)
    {
        _options = options;
        try
        {
            if (options.DryRun)
                _temporaryDirectory = options.StateDirectory is null
                    ? Directory.CreateTempSubdirectory("ReFSBees-").FullName
                    : Directory.CreateDirectory(Path.Combine(options.StateDirectory, $"dry-run-{Guid.NewGuid()}")).FullName;
            if (options.LogFile is not null)
                _log = new CloneLog(options.LogFile);
            _volume = new VolumeHandle(options.Volume, _temporaryDirectory ?? options.StateDirectory);
            _workers = options.Workers ?? (_volume.HasSeekPenalty ? 1 : Environment.ProcessorCount);
            _blockSize = options.BlockSize ?? _volume.ClusterSize;
            if (_blockSize < _volume.ClusterSize)
                throw new NotSupportedException($"The block size must be at least the cluster size, {_volume.ClusterSize / 1024} KB.");

            _stateStore = new StateStore(_volume.StateDirectory);
            _state = _stateStore.Load();
            _hashTable = OpenHashTable();
        }
        catch
        {
            Dispose();
            throw;
        }

        _scanner = new UsnScanner(_volume, _ownChanges);
        _queue = new FileQueue(_state.Files);
        _tracker = new CloneTracker(_queue.AddAgain);
        _agent = new DedupAgent(_volume, options.MinDedupSize, options.Verify, options.DryRun, _log, _ownChanges, options.DryRun ? null : _tracker);
        _hasher = new BlockHasher(_volume, _hashTable, _blockSize);
        _processor = new FileProcessor(_volume, _hashTable, _hasher, new DuplicateResolver(_volume, _blockSize), _agent, options.DryRun ? null : _tracker);
        _retries = new RetryList(_state.Retries);
        _walker = DirectoryWalker.Idle(_volume);
    }

    /// <summary>Open the hash table. If there is none that suits the options, also start over with the scan.</summary>
    private HashTable OpenHashTable()
    {
        var path = Path.Combine(_volume.StateDirectory, "refsbees-hashtable.dat");
        var savedBlockSize = _state.BlockSize == 0 ? _volume.ClusterSize : _state.BlockSize;
        if (savedBlockSize != _blockSize || !HashTable.Exists(path, _options.HashTableSize))
        {
            // In this order, or a crash could leave an empty table with a state that says everything is in there.
            _state = new ScanState
            {
                BlockSize = _blockSize,
                SavedBytes = _state.SavedBytes,
                SavedClones = _state.SavedClones,
                SavedUpdated = _state.SavedUpdated,
            };
            _stateStore.Save(_state);
            File.Delete(path);
        }
        return new HashTable(path, _options.HashTableSize);
    }

    public void Run(CancellationToken cancellationToken)
    {
        Console.WriteLine($"Volume {_volume.RootPath}, {_volume.ClusterSize / 1024} KB clusters, {_blockSize / 1024} KB blocks, " +
                          $"{_options.HashTableSize / (1024 * 1024)} MB hash table in {_volume.StateDirectory}, " +
                          $"{_workers} worker{(_workers == 1 ? "" : "s")}");
        if (_options.HashTableSize > GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)
            Console.WriteLine("The hash table does not fit into memory, which will be very slow. Consider a larger --block-size and a smaller table.");
        _lastCheckpoint = _lastProgress = Stopwatch.GetTimestamp();

        try
        {
            if (_options.DryRun)
                DryRun(cancellationToken);
            else
                Deduplicate(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            PrintProgress();
        }
    }

    /// <summary>Walk the volume once. Uses neither the journal, which may have to be created, nor saved state.</summary>
    private void DryRun(CancellationToken cancellationToken)
    {
        Console.WriteLine("Dry run: nothing on the volume is changed");
        _walker = new DirectoryWalker(_volume);
        while (!_walker.IsComplete || _queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Walk();
            ProcessQueue(cancellationToken);
            PrintProgressSometimes();
        }
        WarnIfTableIsTooSmall();
    }

    private void Deduplicate(CancellationToken cancellationToken)
    {
        if (_state.JournalId == 0)
            StartScan("Scanning the volume");
        else if (!_state.ScanComplete || _state.PendingDirectories is { Count: > 0 })
        {
            Console.WriteLine("Resuming the volume scan");
            _walker = new DirectoryWalker(_volume, _state.PendingDirectories);
            _walkEndUsn = _scanner.QueryJournal().NextUsn;
        }

        // Work that _state has advanced past is either finished or in the queue, which is saved along with it.
        try
        {
            while (Step(cancellationToken))
            {
                if (_unsaved && Stopwatch.GetElapsedTime(_lastCheckpoint) >= _checkpointInterval)
                    Checkpoint();
                if (!_walker.IsComplete || _queue.Count > 0)
                    PrintProgressSometimes();
            }
        }
        finally
        {
            Checkpoint();
        }
    }

    /// <summary>Do a slice of work, or wait if there is none. Returns false when done.</summary>
    private bool Step(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Often enough to keep the journal from wrapping, however long the scan or a single file takes.
        var usn = _state.LastUsn;
        if (!ReadJournal())
        {
            StartScan("The USN journal was reset or has wrapped; scanning the whole volume again");
            return true;
        }

        Walk();
        if (_queue.Count > 0)
        {
            ProcessQueue(cancellationToken);
            if (_queue.Count > 0)
                return true;
            if (_state.ScanComplete)
            {
                PrintProgress();
                return true; // read what our own clones have added to the journal before going idle or exiting
            }
        }

        if (!_walker.IsComplete)
            return true;
        if (!_state.ScanComplete)
        {
            // There may still be records of moves during the walk.
            if (_state.LastUsn >= _walkEndUsn)
                CompleteScan();
            return true;
        }

        if (Retry() || _state.LastUsn != usn)
            return true;
        if (_options.RescanDays > 0 && DateTime.UtcNow - _state.LastScan >= TimeSpan.FromDays(_options.RescanDays))
        {
            StartScan("Scanning the whole volume again to find what was missed");
            return true;
        }
        if (_options.Once && !_retries.HasNew)
            return false;

        // The journal can still be read from memory after a drive has been unplugged.
        _volume.EnsureMounted();
        cancellationToken.WaitHandle.WaitOne(PollInterval);
        return true;
    }

    /// <summary>Queue what changed on the volume. Returns false if changes have been lost.</summary>
    private bool ReadJournal()
    {
        while (_queue.Count < MaxQueued)
        {
            if (_scanner.ReadChanges(_state.JournalId, _state.LastUsn) is not { } changes)
                return false;

            _unsaved |= changes.Files.Count > 0 || !_state.ScanComplete;
            foreach (var file in changes.Files)
                _queue.AddChanged(file);
            if (!_state.ScanComplete)
            {
                // The scan misses what is moved from a directory it has yet to visit to one it has visited.
                foreach (var file in changes.MovedFiles)
                    _queue.Add(file);
                foreach (var directory in changes.MovedDirectories)
                    _walker.Add(directory);
            }

            if (changes.NextUsn == _state.LastUsn)
                break;
            _state.LastUsn = changes.NextUsn;
            _ownChanges.ForgetBefore(_state.LastUsn);
        }
        return true;
    }

    #region Scan

    private void StartScan(string message)
    {
        Console.WriteLine(message);
        var journal = _scanner.QueryJournal();

        // Changes from here on are read from the journal, including those made during the scan.
        if (journal.JournalId != _state.JournalId || _state.LastUsn < journal.FirstUsn || _state.LastUsn > journal.NextUsn)
            _state.LastUsn = journal.NextUsn;
        _state.JournalId = journal.JournalId;
        _state.ScanComplete = false;
        _unsaved = true;
        _walker = new DirectoryWalker(_volume);
    }

    /// <summary>Queue more files from the scan if there are only few left.</summary>
    private void Walk()
    {
        if (_walker.IsComplete || _queue.Count >= MinQueued)
            return;

        var failed = new List<FILE_ID_128>();
        foreach (var file in _walker.NextBatch(MinQueued, failed))
            _queue.Add(file);
        foreach (var directory in failed)
            _retries.Failed(directory, isDirectory: true, isRetry: false, DateTime.UtcNow);
        if (_walker.IsComplete && !_options.DryRun)
            _walkEndUsn = _scanner.QueryJournal().NextUsn;
    }

    private void CompleteScan()
    {
        _state.ScanComplete = true;
        _state.LastScan = DateTime.UtcNow;
        Checkpoint();
        PrintProgress();
        Console.WriteLine("Volume scan complete");
        WarnIfTableIsTooSmall();
    }

    private void WarnIfTableIsTooSmall()
    {
        var evictions = _hashTable.Evictions;
        if (evictions <= _hashTable.Capacity / 100)
            return;

        // Leave some room, as entries are not distributed evenly.
        var size = BitOperations.RoundUpToPowerOf2((ulong)((_hashTable.Capacity + evictions) * HashTable.EntrySize / 4 * 5));
        Console.WriteLine($"The hash table is too small: {evictions} blocks were forgotten, so duplicates may have been missed. " +
                          $"Consider --hash-table-size {Math.Max(size / (1024 * 1024), 1)}MB, " +
                          "or a larger --block-size.");
    }

    #endregion

    /// <summary>Queue files and directories again that were in use. Returns whether there were any.</summary>
    private bool Retry()
    {
        var (files, directories) = _retries.Due(DateTime.UtcNow);
        _unsaved |= directories.Count > 0;
        foreach (var file in files)
            _queue.Add(file, isRetry: true);
        foreach (var directory in directories)
        {
            var found = new HashSet<FILE_ID_128>();
            if (_walker.Visit(directory, found)) // leaves subdirectories to the next steps
                _retries.Succeeded(directory);
            else
                _retries.Failed(directory, isDirectory: true, isRetry: true, DateTime.UtcNow);
            foreach (var file in found)
                _queue.Add(file);
        }
        return files.Count > 0 || directories.Count > 0;
    }

    /// <summary>Process files until the queue is empty or the time slice is over.</summary>
    private void ProcessQueue(CancellationToken cancellationToken)
    {
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        pause.CancelAfter(_options.SliceDuration);
        _unsaved = true;
        try
        {
            Parallel.For(0, _workers, new ParallelOptions { MaxDegreeOfParallelism = _workers }, _ =>
            {
                do
                {
                    if (_queue.Take() is not { } file)
                        break;
                    Process(file, pause);
                }
                while (!pause.IsCancellationRequested);
            });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.OfType<CorruptionException>().FirstOrDefault() is { } corruption)
        {
            _volume.EnsurePresent(); // throws if it only could not be read because the drive has been unplugged
            throw corruption;
        }
    }

    private void Process(QueuedFile file, CancellationTokenSource pause)
    {
        var id = FILE_ID_128.Parse(file.Id);
        FileResult result;
        _tracker.Begin(id);
        try
        {
            result = _processor.Process(id, file.Offset, pause.Token);
        }
        catch
        {
            _queue.Pause(file);
            pause.Cancel(); // stop the other workers, too
            throw;
        }

        file.InUse |= result.InUse;
        if (result.ResumeAt is { } offset)
        {
            file.Offset = offset;
            _queue.Pause(file);
            return;
        }

        var (inUse, isRetry) = (file.InUse, file.IsRetry);
        if (!_tracker.End(id, () => _queue.Finish(file)))
            return;
        Interlocked.Increment(ref _filesProcessed);
        lock (_retries)
        {
            if (inUse)
                _retries.Failed(id, isDirectory: false, isRetry, DateTime.UtcNow);
            else
                _retries.Succeeded(id);
        }
    }

    private void Checkpoint()
    {
        var start = Stopwatch.GetTimestamp();

        // Files on a drive that has been unplugged look as if they had been deleted. This throws
        // in that case, so that they are not taken for done.
        _volume.EnsurePresent();

        // In this order, a crash in between only means that some files are processed again.
        _hashTable.Flush();
        var bytes = _agent.BytesDeduplicated;
        var clones = _agent.OperationsPerformed;
        if (bytes != _statsSavedBytes || clones != _statsSavedClones)
        {
            _state.SavedBytes += bytes - _statsSavedBytes;
            _state.SavedClones += clones - _statsSavedClones;
            _state.SavedUpdated = DateTime.UtcNow;
            _statsSavedBytes = bytes;
            _statsSavedClones = clones;
        }
        _state.PendingDirectories = _walker.SavePending();
        _state.Files = _queue.Save();
        _state.Retries = _retries.Save();
        _stateStore.Save(_state);
        _unsaved = false;

        // With a large hash table, this can take long. Do not spend more than a tenth of the time on it.
        _lastCheckpoint = Stopwatch.GetTimestamp();
        var duration = Stopwatch.GetElapsedTime(start, _lastCheckpoint);
        _checkpointInterval = duration * 10 > MinCheckpointInterval ? duration * 10 : MinCheckpointInterval;
    }

    private void PrintProgressSometimes()
    {
        if (Stopwatch.GetElapsedTime(_lastProgress) >= ProgressInterval)
            PrintProgress();
    }

    private void PrintProgress()
    {
        var action = _options.DryRun ? "would be deduplicated" : "deduplicated";
        var retries = _retries.Count > 0 ? $", {_retries.Count} in use{(_options.DryRun ? "" : " and to be retried")}" : "";
        Console.WriteLine($"  {FilesProcessed} files processed, {BytesRead / (1024.0 * 1024 * 1024):F1} GB read, {_agent.OperationsPerformed} clones, " +
                          $"{_agent.BytesDeduplicated / (1024.0 * 1024):F1} MB {action}, " +
                          $"{_agent.ErrorsEncountered} clone errors, {_processor.UnreadableFiles} unreadable files{retries}");
        _lastProgress = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        // The constructor may have failed half way.
        _hashTable?.Dispose();
        _volume?.Dispose();
        _log?.Dispose();
        if (_temporaryDirectory is not null)
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
