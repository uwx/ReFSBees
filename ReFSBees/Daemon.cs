using System.Collections.Concurrent;
using System.Diagnostics;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Scans the volume once, and processes changes from the USN journal during and after that.
/// </summary>
public sealed class Daemon : IDisposable
{
    private const int FilesPerBatch = 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(10);

    private readonly Options _options;
    private readonly VolumeHandle _volume;
    private readonly HashTable _hashTable;
    private readonly UsnScanner _scanner;
    private readonly DedupAgent _agent;
    private readonly FileProcessor _processor;
    private readonly StateStore _stateStore;

    // Files with duplicates that could not be cloned because a file was in use. If that was the other file,
    // the journal will not bring this one up again.
    private ConcurrentBag<FILE_ID_128> _deferred = [];

    private ScanState _state;
    private DirectoryWalker? _walker;
    private long _lastCheckpoint;
    private long _lastProgress;

    public long BytesDeduplicated => _agent.BytesDeduplicated;
    public long FilesProcessed { get; private set; }

    public Daemon(Options options)
    {
        _options = options;
        _volume = new VolumeHandle(options.Volume);
        try
        {
            _hashTable = new HashTable(Path.Combine(_volume.StateDirectory, "refsbees-hashtable.dat"), options.HashTableSize);
        }
        catch
        {
            _volume.Dispose();
            throw;
        }

        _scanner = new UsnScanner(_volume);
        _agent = new DedupAgent(_volume, options.MinDedupSize);
        _processor = new FileProcessor(
            _volume, _hashTable, new BlockHasher(_volume, _hashTable), new DuplicateResolver(_volume), _agent);
        _stateStore = new StateStore(_volume.StateDirectory);
        _state = _hashTable.IsNew ? new ScanState() : _stateStore.Load();
    }

    public void Run(CancellationToken cancellationToken)
    {
        Console.WriteLine($"Volume {_volume.RootPath}, {_volume.ClusterSize / 1024} KB clusters, " +
                          $"{_options.HashTableSize / (1024 * 1024)} MB hash table, {_options.Workers} workers");

        _lastCheckpoint = _lastProgress = Stopwatch.GetTimestamp();
        if (_state.JournalId == 0)
            StartInitialScan("Scanning the volume");
        else if (!_state.InitialScanComplete)
        {
            Console.WriteLine("Resuming the volume scan");
            _walker = new DirectoryWalker(_volume, _state.PendingDirectories);
        }

        // _state only ever advances past work that is finished, so it can be saved whenever the loop ends.
        try
        {
            while (Step(cancellationToken))
            {
                if (Stopwatch.GetElapsedTime(_lastCheckpoint) >= CheckpointInterval)
                    Checkpoint();
                if (Stopwatch.GetElapsedTime(_lastProgress) >= ProgressInterval && _walker is not null)
                    PrintProgress();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            Checkpoint();
            PrintProgress();
        }
    }

    /// <summary>Do one batch of work, or wait if there is none. Returns false when done.</summary>
    private bool Step(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Changes go first, or a long scan would let the journal wrap.
        if (_scanner.ReadChanges(_state.JournalId, _state.LastUsn) is not { } changes)
        {
            StartInitialScan("The USN journal was reset or has wrapped; scanning the whole volume again");
            return true;
        }

        Process(changes.Files, cancellationToken);
        var advanced = changes.NextUsn != _state.LastUsn;
        _state.LastUsn = changes.NextUsn;

        if (_walker is not null)
        {
            Process(_walker.NextBatch(FilesPerBatch), cancellationToken);
            if (_walker.IsComplete)
            {
                _walker = null;
                _state.InitialScanComplete = true;
                _state.PendingDirectories = null;
                Checkpoint();
                PrintProgress();
                Console.WriteLine("Volume scan complete");
            }
            else
            {
                _state.PendingDirectories = _walker.SavePending();
            }
            return true;
        }

        if (changes.Files.Count > 0)
            PrintProgress();
        if (advanced)
            return true;
        if (_options.Once && _deferred.IsEmpty)
            return false;

        cancellationToken.WaitHandle.WaitOne(PollInterval);
        if (!_deferred.IsEmpty)
        {
            // Only once more, as files may stay in use forever.
            var files = _deferred.ToHashSet();
            _deferred = [];
            Process(files, cancellationToken, defer: false);
            PrintProgress();
        }
        return true;
    }

    private void StartInitialScan(string message)
    {
        Console.WriteLine(message);
        var journal = _scanner.QueryJournal();

        // Changes from here on are read from the journal, including those made during the scan.
        _state = new ScanState { JournalId = journal.JournalId, LastUsn = journal.NextUsn };
        _walker = new DirectoryWalker(_volume);
    }

    private void Process(IReadOnlyCollection<FILE_ID_128> files, CancellationToken cancellationToken, bool defer = true)
    {
        if (files.Count == 0)
            return;

        Parallel.ForEach(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = _options.Workers, CancellationToken = cancellationToken },
            file =>
            {
                if (!_processor.Process(file, cancellationToken) && defer)
                    _deferred.Add(file);
            });
        FilesProcessed += files.Count;
    }

    private void Checkpoint()
    {
        // In this order, a crash in between only means that some files are processed again.
        _hashTable.Flush();
        _stateStore.Save(_state);
        _lastCheckpoint = Stopwatch.GetTimestamp();
    }

    private void PrintProgress()
    {
        Console.WriteLine($"  {FilesProcessed} files processed, {_agent.OperationsPerformed} clones, " +
                          $"{_agent.BytesDeduplicated / (1024.0 * 1024):F1} MB deduplicated, " +
                          $"{_agent.ErrorsEncountered} clone errors, {_processor.UnreadableFiles} unreadable files");
        _lastProgress = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        _hashTable.Dispose();
        _volume.Dispose();
    }
}
