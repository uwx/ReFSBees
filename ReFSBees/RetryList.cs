using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>A file or directory that was in use, as saved in <see cref="ScanState"/>.</summary>
public sealed record RetryEntry(string Id, bool IsDirectory, int Attempts, DateTime Due);

/// <summary>Files and directories to try again because they were in use, at increasing intervals.</summary>
public sealed class RetryList
{
    /// <summary>After the last one, a file has to wait until it changes or the volume is scanned again.</summary>
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10),
        TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24),
    ];

    private readonly Dictionary<FILE_ID_128, (bool IsDirectory, int Attempts, DateTime Due)> _entries = [];

    public RetryList(IEnumerable<RetryEntry>? saved = null)
    {
        foreach (var entry in saved ?? [])
            _entries[FILE_ID_128.Parse(entry.Id)] = (entry.IsDirectory, entry.Attempts, entry.Due);
    }

    public int Count => _entries.Count;

    /// <summary>Whether anything has not been tried a second time yet.</summary>
    public bool HasNew => _entries.Values.Any(static e => e.Attempts == 0);

    /// <param name="isRetry">Whether this was a retry. If not, the intervals start over.</param>
    public void Failed(FILE_ID_128 id, bool isDirectory, bool isRetry, DateTime now)
    {
        var attempts = isRetry && _entries.TryGetValue(id, out var entry) ? entry.Attempts + 1 : 0;
        if (attempts < Delays.Length)
            _entries[id] = (isDirectory, attempts, now + Delays[attempts]);
        else
            _entries.Remove(id);
    }

    public void Succeeded(FILE_ID_128 id) => _entries.Remove(id);

    /// <summary>What to try again now. Stays in the list until the outcome is reported.</summary>
    public (List<FILE_ID_128> Files, List<FILE_ID_128> Directories) Due(DateTime now)
    {
        var (files, directories) = (new List<FILE_ID_128>(), new List<FILE_ID_128>());
        foreach (var (id, entry) in _entries)
        {
            if (entry.Due <= now)
                (entry.IsDirectory ? directories : files).Add(id);
        }
        return (files, directories);
    }

    public List<RetryEntry> Save()
        => _entries.Select(static e => new RetryEntry(e.Key.ToString(), e.Value.IsDirectory, e.Value.Attempts, e.Value.Due)).ToList();
}
