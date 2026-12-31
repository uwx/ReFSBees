using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Scans the whole volume from time to time, and processes changes from the USN journal during and after that.
/// </summary>
public sealed class Daemon : IDisposable
{
    private const int FilesPerBatch = 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(10);

    private readonly Options _options;
    private readonly string? _temporaryDirectory;
    private readonly CloneLog? _log;
    private readonly VolumeHandle _volume;
    private readonly HashTable _hashTable;
    private readonly UsnScanner _scanner;
    private readonly DedupAgent _agent;
    private readonly FileProcessor _processor;
    private readonly StateStore _stateStore;
    private readonly RetryList _retries;

    private ScanState _state;
    private DirectoryWalker _walker;
    private long _walkEndUsn; // end of the journal when the walk was finished
    private long _lastCheckpoint;
    private long _lastProgress;

    public long BytesDeduplicated => _agent.BytesDeduplicated;
    public long FilesProcessed { get; private set; }

    public Daemon(Options options)
    {
        _options = options;
        try
        {
            if (options.DryRun)
                _temporaryDirectory = Directory.CreateTempSubdirectory("ReFSBees-").FullName;
            if (options.LogFile is not null)
                _log = new CloneLog(options.LogFile);
            _volume = new VolumeHandle(options.Volume, _temporaryDirectory);
            _hashTable = new HashTable(Path.Combine(_volume.StateDirectory, "refsbees-hashtable.dat"), options.HashTableSize);
        }
        catch
        {
            Dispose();
            throw;
        }

        _scanner = new UsnScanner(_volume);
        _agent = new DedupAgent(_volume, options.MinDedupSize, options.Verify, options.DryRun, _log);
        _processor = new FileProcessor(
            _volume, _hashTable, new BlockHasher(_volume, _hashTable), new DuplicateResolver(_volume), _agent);
        _stateStore = new StateStore(_volume.StateDirectory);
        _state = _hashTable.IsNew ? new ScanState() : _stateStore.Load();
        _retries = new RetryList(_state.Retries);
        _walker = DirectoryWalker.Idle(_volume);
    }

    public void Run(CancellationToken cancellationToken)
    {
        Console.WriteLine($"Volume {_volume.RootPath}, {_volume.ClusterSize / 1024} KB clusters, " +
                          $"{_options.HashTableSize / (1024 * 1024)} MB hash table, {_options.Workers} workers");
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
        while (!_walker.IsComplete)
        {
            Process(_walker.NextBatch(FilesPerBatch, failed: []), isRetry: false, cancellationToken);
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

        // _state only ever advances past work that is finished, so it can be saved whenever the loop ends.
        try
        {
            while (Step(cancellationToken))
            {
                if (Stopwatch.GetElapsedTime(_lastCheckpoint) >= CheckpointInterval)
                    Checkpoint();
                if (!_walker.IsComplete)
                    PrintProgressSometimes();
            }
        }
        finally
        {
            Checkpoint();
        }
    }

    /// <summary>Do one batch of work, or wait if there is none. Returns false when done.</summary>
    private bool Step(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Changes go first, or a long scan would let the journal wrap.
        if (_scanner.ReadChanges(_state.JournalId, _state.LastUsn) is not { } changes)
        {
            StartScan("The USN journal was reset or has wrapped; scanning the whole volume again");
            return true;
        }

        Process(changes.Files, isRetry: false, cancellationToken);
        if (!_state.ScanComplete)
        {
            // The scan misses what is moved from a directory it has yet to visit to one it has visited.
            Process(changes.MovedFiles, isRetry: false, cancellationToken);
            foreach (var directory in changes.MovedDirectories)
                _walker.Add(directory);
            if (changes.MovedDirectories.Count > 0)
                _state.PendingDirectories = _walker.SavePending();
        }
        var advanced = changes.NextUsn != _state.LastUsn;
        _state.LastUsn = changes.NextUsn;

        if (!_walker.IsComplete)
        {
            Walk(cancellationToken);
            return true;
        }
        if (!_state.ScanComplete)
        {
            // There may still be records of moves during the walk.
            if (_state.LastUsn >= _walkEndUsn)
                CompleteScan();
            return true;
        }

        if (changes.Files.Count > 0)
            PrintProgress();
        if (Retry(cancellationToken) || advanced)
            return true;
        if (_options.RescanDays > 0 && DateTime.UtcNow - _state.LastScan >= TimeSpan.FromDays(_options.RescanDays))
        {
            StartScan("Scanning the whole volume again to find what was missed");
            return true;
        }
        if (_options.Once && !_retries.HasNew)
            return false;

        cancellationToken.WaitHandle.WaitOne(PollInterval);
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
        _state.PendingDirectories = null;
        _walker = new DirectoryWalker(_volume);
    }

    private void Walk(CancellationToken cancellationToken)
    {
        var failed = new List<FILE_ID_128>();
        Process(_walker.NextBatch(FilesPerBatch, failed), isRetry: false, cancellationToken);
        foreach (var directory in failed)
            _retries.Failed(directory, isDirectory: true, isRetry: false, DateTime.UtcNow);
        if (_walker.IsComplete)
            _walkEndUsn = _scanner.QueryJournal().NextUsn;
        _state.PendingDirectories = _walker.SavePending();
    }

    private void CompleteScan()
    {
        _state.ScanComplete = true;
        _state.LastScan = DateTime.UtcNow;
        _state.PendingDirectories = null;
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
                          $"Consider --hash-table-size {Math.Max(size / (1024 * 1024), 1)}MB.");
    }

    #endregion

    /// <summary>Try files and directories again that were in use. Returns whether there were any.</summary>
    private bool Retry(CancellationToken cancellationToken)
    {
        var (files, directories) = _retries.Due(DateTime.UtcNow);
        if (files.Count == 0 && directories.Count == 0)
            return false;

        Process(files, isRetry: true, cancellationToken);
        foreach (var directory in directories)
        {
            var found = new HashSet<FILE_ID_128>();
            var listed = _walker.Visit(directory, found);
            Process(found, isRetry: false, cancellationToken);

            _state.PendingDirectories = _walker.SavePending(); // subdirectories, for the next steps
            if (listed)
                _retries.Succeeded(directory);
            else
                _retries.Failed(directory, isDirectory: true, isRetry: true, DateTime.UtcNow);
        }
        PrintProgress();
        return true;
    }

    private void Process(IReadOnlyCollection<FILE_ID_128> files, bool isRetry, CancellationToken cancellationToken)
    {
        if (files.Count == 0)
            return;

        var failed = new ConcurrentDictionary<FILE_ID_128, bool>();
        try
        {
            Parallel.ForEach(
                files,
                new ParallelOptions { MaxDegreeOfParallelism = _options.Workers, CancellationToken = cancellationToken },
                file =>
                {
                    if (!_processor.Process(file, cancellationToken))
                        failed[file] = true;
                });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.OfType<CorruptionException>().FirstOrDefault() is { } corruption)
        {
            throw corruption;
        }

        foreach (var file in files)
        {
            if (failed.ContainsKey(file))
                _retries.Failed(file, isDirectory: false, isRetry, DateTime.UtcNow);
            else
                _retries.Succeeded(file);
        }
        FilesProcessed += files.Count;
    }

    private void Checkpoint()
    {
        // In this order, a crash in between only means that some files are processed again.
        _hashTable.Flush();
        _state.Retries = _retries.Save();
        _stateStore.Save(_state);
        _lastCheckpoint = Stopwatch.GetTimestamp();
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
        Console.WriteLine($"  {FilesProcessed} files processed, {_agent.OperationsPerformed} clones, " +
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
