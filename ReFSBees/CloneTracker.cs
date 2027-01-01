using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Remembers for a while which files were cloned from which. When a file that others were cloned from is itself
/// cloned from another one, they are the only ones left with its old clusters, and have to be processed again.
/// That happens if files with the same new data are processed at the same time. Thread-safe.
/// </summary>
/// <param name="processAgain">Called with the files to process again. Must be thread-safe.</param>
/// <param name="maxClones">How many clones to remember. Copies that are missed are merged by the next scan.</param>
public sealed class CloneTracker(Action<FILE_ID_128> processAgain, int maxClones = 100_000)
{
    /// <summary>No file is processed again more often than this while the files involved are active.</summary>
    private const int MaxRepeats = 3;

    private readonly record struct Clone(long Number, long SourceStart, long SourceEnd, FILE_ID_128 Dest);

    private readonly Lock _lock = new();
    private readonly Dictionary<FILE_ID_128, Queue<Clone>> _clones = []; // by source, oldest first
    private readonly Queue<(long Number, FILE_ID_128 Source)> _order = []; // of all of them
    private long _nextNumber;

    // Files that are being processed or are to be processed again, and the first clone that matters to them:
    // whatever was cloned since then may have got clusters that they are about to give up.
    private readonly Dictionary<FILE_ID_128, long> _active = [];
    private readonly Dictionary<FILE_ID_128, int> _repeats = [];

    /// <summary>How many clones are remembered.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _order.Count;
        }
    }

    /// <summary>A file is processed from now on, or continued.</summary>
    public void Begin(FILE_ID_128 file)
    {
        lock (_lock)
            _active.TryAdd(file, _nextNumber);
    }

    /// <summary>A file is done. Returns false if it is to be processed again.</summary>
    /// <param name="finish">Tells whether it is done. Called while no file can be added to those to process again.</param>
    public bool End(FILE_ID_128 file, Func<bool> finish)
    {
        lock (_lock)
        {
            if (!finish())
                return false;

            _active.Remove(file);
            if (_active.Count == 0)
                _repeats.Clear();

            var oldest = _active.Count == 0 ? long.MaxValue : _active.Values.Min();
            while (_order.TryPeek(out var first) && first.Number < oldest)
                ForgetFirst();
            return true;
        }
    }

    /// <summary>A part of one file now shares the clusters of another.</summary>
    /// <param name="changed">Whether it had other clusters before.</param>
    public void Add(DedupRequest request, bool changed)
    {
        lock (_lock)
        {
            if (changed && _clones.TryGetValue(request.DestFileId, out var clones))
            {
                var start = _active.GetValueOrDefault(request.DestFileId, _nextNumber);
                foreach (var clone in clones)
                {
                    if (clone.SourceStart < request.DestOffset + request.Length && clone.SourceEnd > request.DestOffset)
                        ProcessAgain(clone.Dest, start);
                }
            }

            if (!_clones.TryGetValue(request.SourceFileId, out var ofSource))
                _clones.Add(request.SourceFileId, ofSource = []);
            ofSource.Enqueue(new Clone(
                _nextNumber, request.SourceOffset, request.SourceOffset + request.Length, request.DestFileId));
            _order.Enqueue((_nextNumber++, request.SourceFileId));
            if (_order.Count > maxClones)
                ForgetFirst();
        }
    }

    private void ProcessAgain(FILE_ID_128 file, long start)
    {
        var repeats = _repeats.GetValueOrDefault(file);
        if (repeats == MaxRepeats)
            return;
        _repeats[file] = repeats + 1;

        // Others may have been cloned from this file in turn, so keep those clones until it is done.
        _active[file] = Math.Min(_active.GetValueOrDefault(file, start), start);
        processAgain(file);
    }

    private void ForgetFirst()
    {
        var source = _order.Dequeue().Source;
        var clones = _clones[source];
        clones.Dequeue();
        if (clones.Count == 0)
            _clones.Remove(source);
    }
}
