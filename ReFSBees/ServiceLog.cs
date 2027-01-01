using System.Globalization;
using System.Text;

namespace ReFSBees;

/// <summary>A text file for what would be written to the console. The previous one is kept when it gets too large.</summary>
public sealed class ServiceLog(string path, long maxSize = 10 * 1024 * 1024) : IDisposable
{
    private readonly Lock _lock = new();
    private StreamWriter? _file;

    /// <summary>A writer for <see cref="Console.SetOut"/> or <see cref="Console.SetError"/>.</summary>
    public TextWriter CreateWriter() => new LineWriter(this);

    private void WriteLine(string line)
    {
        lock (_lock)
        {
            try
            {
                if (_file?.BaseStream.Length > maxSize)
                {
                    Dispose();
                    File.Move(path, Path.ChangeExtension(path, ".old.log"), overwrite: true);
                }
                _file ??= new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete)) { AutoFlush = true };
                _file.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nowhere to report it. A full disk is no reason to stop.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            var file = _file;
            _file = null;
            file?.Dispose();
        }
    }

    private sealed class LineWriter(ServiceLog log) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                log.WriteLine(_line.ToString());
                _line.Clear();
            }
            else if (value != '\r')
            {
                _line.Append(value);
            }
        }
    }
}
