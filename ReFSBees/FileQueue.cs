using System.Text.Json.Serialization;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>A file waiting to be processed, as saved in <see cref="ScanState"/>.</summary>
public sealed class QueuedFile
{
    public required string Id { get; init; }

    /// <summary>Where to continue; 0 if processing has not started.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Offset { get; set; }

    /// <summary>It changed after processing started, so it has to be processed once more afterwards.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Changed { get; set; }

    /// <summary>It, or a file it has duplicates in, was in use at some point.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InUse { get; set; }

    /// <summary>It was queued because it was in use before.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsRetry { get; set; }

    /// <summary>It is being processed.</summary>
    [JsonIgnore]
    public bool IsTaken { get; set; }
}

/// <summary>
/// Files to process. Changed files go first, as they are likely to be opened again soon.
/// Taking and handing back files is thread-safe; adding and saving are only allowed while no file is taken.
/// </summary>
public sealed class FileQueue
{
    private readonly Lock _lock = new();
    private readonly LinkedList<QueuedFile> _waiting = [];
    private readonly Dictionary<FILE_ID_128, QueuedFile> _files = []; // including those taken

    public FileQueue(IEnumerable<QueuedFile>? saved = null)
    {
        foreach (var file in saved ?? [])
        {
            if (_files.TryAdd(FILE_ID_128.Parse(file.Id), file))
                _waiting.AddLast(file);
        }
    }

    public int Count => _files.Count;

    /// <summary>Add a file, unless it is waiting already.</summary>
    public void Add(FILE_ID_128 id, bool isRetry = false)
    {
        var file = new QueuedFile { Id = id.ToString(), IsRetry = isRetry };
        if (_files.TryAdd(id, file))
            _waiting.AddLast(file);
    }

    /// <summary>
    /// Add a file whose data changed. If it is in the middle of being processed, that continues first: starting over
    /// might never end with a large file that changes often.
    /// </summary>
    public void AddChanged(FILE_ID_128 id)
    {
        if (_files.TryGetValue(id, out var file))
        {
            file.Changed = file.Offset > 0;
            file.IsRetry = false;
            return;
        }
        file = new QueuedFile { Id = id.ToString() };
        _files.Add(id, file);
        _waiting.AddFirst(file);
    }

    /// <summary>Process a file from the start, again if it is being processed. Thread-safe.</summary>
    public void AddAgain(FILE_ID_128 id)
    {
        lock (_lock)
        {
            if (_files.TryGetValue(id, out var file))
            {
                file.Changed |= file.IsTaken || file.Offset > 0;
                return;
            }
            file = new QueuedFile { Id = id.ToString() };
            _files.Add(id, file);
            _waiting.AddFirst(file);
        }
    }

    /// <summary>Take the next file. It has to be handed back to <see cref="Pause"/> or <see cref="Finish"/>.</summary>
    public QueuedFile? Take()
    {
        lock (_lock)
        {
            var file = _waiting.First?.Value;
            if (file is not null)
            {
                _waiting.RemoveFirst();
                file.IsTaken = true;
            }
            return file;
        }
    }

    /// <summary>Hand back a file to be continued at its <see cref="QueuedFile.Offset"/>.</summary>
    public void Pause(QueuedFile file)
    {
        lock (_lock)
        {
            file.IsTaken = false;
            _waiting.AddFirst(file);
        }
    }

    /// <summary>Hand back a file that is done. Returns false if it changed meanwhile and thus stays in the queue.</summary>
    public bool Finish(QueuedFile file)
    {
        lock (_lock)
        {
            file.IsTaken = false;
            if (!file.Changed)
            {
                _files.Remove(FILE_ID_128.Parse(file.Id));
                return true;
            }
            (file.Offset, file.Changed, file.InUse) = (0, false, false);
            _waiting.AddLast(file);
            return false;
        }
    }

    public List<QueuedFile> Save() => [.. _waiting];
}
