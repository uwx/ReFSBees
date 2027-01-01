using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// Which USN journal records our own clones have caused, so that they do not get files processed again. Apart from the
/// wasted time, that might never end: files can keep getting the same data cloned from each other in turns. Thread-safe.
/// </summary>
public sealed class OwnChanges
{
    private readonly Lock _lock = new();
    private readonly Dictionary<FILE_ID_128, List<(long After, long Through)>> _ranges = [];

    /// <summary>Add the records of a file with a USN after the first one up to and including the second.</summary>
    public void Add(FILE_ID_128 file, long after, long through)
    {
        lock (_lock)
        {
            if (!_ranges.TryGetValue(file, out var ranges))
                _ranges.Add(file, ranges = []);
            ranges.Add((after, through));
        }
    }

    public bool Contains(FILE_ID_128 file, long usn)
    {
        lock (_lock)
            return _ranges.TryGetValue(file, out var ranges) && ranges.Exists(r => usn > r.After && usn <= r.Through);
    }

    /// <summary>Forget everything before a USN, once the journal has been read up to there.</summary>
    public void ForgetBefore(long usn)
    {
        lock (_lock)
        {
            foreach (var (file, ranges) in _ranges)
            {
                ranges.RemoveAll(r => r.Through < usn);
                if (ranges.Count == 0)
                    _ranges.Remove(file); // allowed while enumerating
            }
        }
    }
}
