using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace ReFSBees;

/// <summary>Appends every change made to a file on the volume to a tab-separated text file. Thread-safe.</summary>
public sealed class CloneLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly Lock _lock = new();

    public CloneLog(string path)
    {
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream) { AutoFlush = true };
        if (stream.Position == 0)
            _writer.WriteLine("time\taction\tlength\toffset\tfile\tsource offset\tsource file");
    }

    /// <exception cref="IOException">The entry could not be written.</exception>
    public void Write(string action, long length, SafeFileHandle file, long offset, SafeFileHandle? source = null, long sourceOffset = 0)
    {
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:O}\t{action}\t{length}\t{offset}\t{FileHelper.GetPath(file)}");
        if (source is not null)
            line += string.Create(CultureInfo.InvariantCulture, $"\t{sourceOffset}\t{FileHelper.GetPath(source)}");

        lock (_lock)
            _writer.WriteLine(line);
    }

    public void Dispose() => _writer.Dispose();
}
