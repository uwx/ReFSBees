using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ReFSBees.Test;

/// <summary>
/// Changes files on a ReFS volume at random while ReFSBees runs on it, and compares them with what they should contain.
/// Another directory, on another volume, is used for logs and copies of what must survive a power cut.
/// <code>
/// soak  R: C:\work 600 [seed]   until the time is up; ReFSBees is killed and restarted all the time
/// control R: C:\work 600 [seed]  the same changes, but without ReFSBees
/// power R: C:\work 600 [seed]   until someone cuts the power
/// check R: C:\work              after a power cut: compare the files that were flushed
/// </code>
/// </summary>
public sealed class Soak
{
    private const int Slots = 240;
    private const int Writers = 4;
    private const int Directories = 8;
    private const int IntegrityDirectories = 2;
    private const int MaxSize = 3 * 1024 * 1024;

    private readonly int Unit;
    private readonly string _volume;
    private readonly string _root;
    private readonly string _mirror;
    private readonly int _seed;
    private readonly bool _power;
    private readonly byte[][] _pool;
    private readonly int[] _directoryOf = new int[Slots];
    private readonly CancellationTokenSource _stop = new();
    private FileStream? _log;
    private int _operations;
    private int _comparisons;
    private volatile string? _failure;
    private long _lastKill = -1;
    private volatile bool _dying; // it can take seconds until Windows has closed the handles of a killed process
    private int _violationsAtKill;
    private int _violations;
    private readonly Lock _longestLock = new();
    private (double Milliseconds, string What) _longest;
    private readonly bool _withDaemon;

    // Not another file: NTFS has been seen returning stale data after a file was truncated and extended.
    private readonly byte[]?[] _expected = new byte[]?[Slots];
    private readonly List<string>[] _history = Enumerable.Range(0, Slots).Select(static _ => new List<string>()).ToArray();

    private readonly string _arguments; // additional ones for ReFSBees

    private Soak(string volume, string mirror, int seed, bool power, bool withDaemon, string arguments)
    {
        _arguments = arguments;
        _withDaemon = withDaemon;
        using (var handle = new VolumeHandle(volume))
            Unit = handle.ClusterSize;
        _volume = volume;
        _root = volume + @"\soak";
        _mirror = mirror;
        _seed = seed;
        _power = power;
        var random = new Random(seed);
        _pool = Enumerable.Range(0, 48).Select(_ =>
        {
            var chunk = new byte[32 * Unit];
            random.NextBytes(chunk);
            return chunk;
        }).ToArray();
        for (var i = 0; i < Slots; i++)
            _directoryOf[i] = i % Directories;
    }

    public static int Run(string[] args)
    {
        Privileges.EnableBackupAndRestore();
        if (args[0] == "check")
            return Check(args[1] + @"\soak", args[2]);

        var seed = args.Length > 4 ? int.Parse(args[4]) : Random.Shared.Next();
        Console.WriteLine($"Seed {seed}");
        return new Soak(args[1], args[2], seed, power: args[0] == "power", withDaemon: args[0] != "control", string.Join(' ', args.Skip(5))).Run(TimeSpan.FromSeconds(int.Parse(args[3])));
    }

    private string PathOf(int slot) => $@"{_root}\d{_directoryOf[slot]}\{slot}";
    private string MirrorOf(int slot) => $@"{_mirror}\{slot}";

    private int Run(TimeSpan duration)
    {
        foreach (var directory in new[] { _root, _mirror })
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            Directory.CreateDirectory(directory);
        }
        for (var i = 0; i < Directories; i++)
            Directory.CreateDirectory($@"{_root}\d{i}");
        for (var i = 0; i < IntegrityDirectories; i++) // inherited by new files
            Process.Start("powershell.exe", $"-NoProfile -Command Set-FileIntegrity '{_root}\\d{i}' -Enable $true").WaitForExit();

        if (_power)
            _log = new FileStream(_mirror + @"\log", FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.WriteThrough);

        _stop.CancelAfter(duration);
        var writers = Enumerable.Range(0, Writers).Select(i => Task.Factory.StartNew(() => Guard(() => Write(i)), TaskCreationOptions.LongRunning)).ToArray();
        var restarts = 0;
        Guard(() => restarts = KeepDaemonRunning());
        Task.WaitAll(writers);

        if (_failure is null)
        {
            Guard(() =>
            {
                if (_withDaemon)
                {
                    // From scratch, as nothing is in use anymore.
                    Directory.Delete(_volume + @"\.refsbees", recursive: true);
                    var output = RunDaemon(Timeout.Infinite, "--once");
                    Console.WriteLine(output);
                    CheckSharing(output);
                }
                for (var slot = 0; slot < Slots; slot++)
                    Compare(slot);
            });
        }
        Console.WriteLine($"{_operations} operations, {_comparisons} comparisons, {restarts} restarts, " +
                          $"{_violations} conflicts, {_violationsAtKill} more while ReFSBees was killed; " +
                          $"the longest operation took {_longest.Milliseconds:F0} ms ({_longest.What})");
        if (_violations > 0)
            _failure ??= "conflicts; exclude the volume from virus scanning, which causes them too";
        Console.WriteLine(_failure is null ? "SOAK OK" : $"SOAK FAILED: {_failure}");
        return _failure is null ? 0 : 1;
    }

    /// <summary>Doing nothing at all would be safe, too.</summary>
    private void CheckSharing(string output)
    {
        if (output.Contains(" in use"))
            throw new InvalidOperationException("Files were in use although nobody used them.");

        var clusters = new List<long>();
        for (var slot = 0; slot < Slots; slot++)
        {
            if (_expected[slot] is null)
                continue;
            using var handle = File.OpenHandle(PathOf(slot), FileMode.Open, FileAccess.ReadWrite);
            RandomAccess.FlushToDisk(handle);
            foreach (var extent in FileHelper.GetExtents(handle, 0, RandomAccess.GetLength(handle), Unit))
            {
                for (var i = 0L; extent.Lcn >= 0 && i < (extent.End - extent.Start) / Unit; i++)
                    clusters.Add(extent.Lcn + i);
            }
        }
        var used = clusters.Distinct().Count();
        Console.WriteLine($"{clusters.Count} clusters are stored in {used}");
        // Most of the data does not line up with larger blocks.
        if (used > (_arguments.Contains("--block-size") ? clusters.Count * 19 / 20 : clusters.Count * 2 / 3))
            throw new InvalidOperationException("Too little was deduplicated.");
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _failure ??= ex.ToString();
            _stop.Cancel();
        }
    }

    #region Daemon

    private int KeepDaemonRunning()
    {
        var random = new Random(_seed + 1000);
        var restarts = 0;
        if (!_withDaemon)
            _stop.Token.WaitHandle.WaitOne();
        for (; !_stop.IsCancellationRequested; restarts++)
            RunDaemon(_power ? Timeout.Infinite : random.Next(2_000, 30_000));
        return restarts;
    }

    /// <summary>Run ReFSBees for a while and kill it. It is an error if it exits earlier, except for --once.</summary>
    private string RunDaemon(int killAfter, string arguments = "")
    {
        var output = new StringBuilder();
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, @"..\ReFSBees\ReFSBees.exe"),
            $"--volume {_volume} --hash-table-size 4MB --min-dedup-size 4KB --verify --workers 4 --log \"{_mirror}\\clones.tsv\" {_arguments} {arguments}")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var once = arguments.Contains("--once");
        var start = Stopwatch.StartNew();
        while (!process.WaitForExit(100))
        {
            if (once && start.Elapsed > TimeSpan.FromMinutes(15))
            {
                process.Kill();
                lock (output)
                    throw new InvalidOperationException($"ReFSBees never finished: {output}");
            }
            if (once || (!_stop.IsCancellationRequested && (killAfter < 0 || start.ElapsedMilliseconds < killAfter)))
                continue;
            Interlocked.Exchange(ref _lastKill, Stopwatch.GetTimestamp());
            _dying = true;
            process.Kill();
            process.WaitForExit();
            Interlocked.Exchange(ref _lastKill, Stopwatch.GetTimestamp());
            _dying = false;
            return "";
        }
        process.WaitForExit();
        lock (output)
        {
            if (!once || process.ExitCode != 0)
                throw new InvalidOperationException($"ReFSBees exited with code {process.ExitCode}: {output}");
            return output.ToString();
        }
    }

    #endregion

    #region Writers

    private void Write(int writer)
    {
        var random = new Random(_seed + writer);
        while (!_stop.IsCancellationRequested)
        {
            var slot = random.Next(Slots / Writers) * Writers + writer; // nobody else uses it
            Log('B', slot);
            Change(slot, random);
            Interlocked.Increment(ref _operations);

            if (_power)
            {
                if (random.Next(10) < 7)
                {
                    Flush(PathOf(slot));
                    File.WriteAllBytes(MirrorOf(slot), _expected[slot]!);
                    Flush(MirrorOf(slot));
                    Log('E', slot);
                }
            }
            else if (random.Next(5) == 0)
            {
                Compare(random.Next(Slots / Writers) * Writers + writer);
            }
            Thread.Sleep(random.Next(30));
        }
    }

    private static void Flush(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>The files between B and E are in an unknown state after a power cut.</summary>
    private void Log(char what, int slot)
    {
        if (_log is null)
            return;
        lock (_log)
            _log.Write(Encoding.ASCII.GetBytes($"{what} {slot} {_directoryOf[slot]}\n"));
    }

    private void Change(int slot, Random random)
    {
        var old = _expected[slot];
        switch (old is not null ? random.Next(13) : 0)
        {
            case 0 or 1:
                var content = Content(random, random.Next(MaxSize));
                Note(slot, $"write all {content.Length}");
                WhenAvailable(() => File.WriteAllBytes(PathOf(slot), content));
                _expected[slot] = content;
                break;
            case 2 or 3 or 4: // aligned writes, which often create more duplicates
                var parts = Enumerable.Range(0, random.Next(1, 5))
                    .Select(_ => (Offset: random.Next(MaxSize / Unit) * Unit, Data: Content(random, random.Next(1, 64) * Unit)))
                    .ToArray();
                Note(slot, $"write {string.Join(", ", parts.Select(static p => $"{p.Offset}+{p.Data.Length}"))}");
                WithHandle(slot, handle =>
                {
                    foreach (var (offset, data) in parts)
                        RandomAccess.Write(handle, data, offset);
                });
                foreach (var (offset, data) in parts)
                    Expect(slot, offset, data);
                break;
            case 5:
                var (position, bytes) = (random.Next(MaxSize), Content(random, random.Next(1, 10_000)));
                Note(slot, $"write {position}+{bytes.Length}");
                WithHandle(slot, handle => RandomAccess.Write(handle, bytes, position));
                Expect(slot, position, bytes);
                break;
            case 6:
                var length = random.Next(MaxSize);
                Note(slot, $"set length {length}");
                WithHandle(slot, handle => RandomAccess.SetLength(handle, length));
                Array.Resize(ref _expected[slot], length);
                break;
            case 7:
                var start = random.Next(MaxSize / Unit) * Unit;
                var end = Math.Min(start + random.Next(1, 100) * Unit, old!.Length);
                if (end <= start)
                    return;
                Note(slot, $"punch {start}..{end}");
                WithHandle(slot, handle =>
                {
                    FileHelper.SetSparse(handle);
                    FileHelper.SetZeroData(handle, start, end - start);
                });
                Array.Clear(old, start, end - start);
                break;
            case 8:
                var values = Content(random, 3 * Unit);
                if (old!.Length <= values.Length)
                    return;
                var at = random.Next(old.Length - values.Length);
                Note(slot, $"mapped write {at}+{values.Length}");
                WhenAvailable(() =>
                {
                    using var map = MemoryMappedFile.CreateFromFile(PathOf(slot), FileMode.Open);
                    using var view = map.CreateViewAccessor(at, values.Length);
                    view.WriteArray(0, values, 0, values.Length);
                });
                Expect(slot, at, values);
                break;
            case 9: // CopyFile clones blocks itself on some versions of Windows
                var other = random.Next(Slots / Writers) * Writers + slot % Writers;
                if (other == slot || _expected[other] is not { } source)
                    return;
                Note(slot, $"copy from {other}, {source.Length} bytes");
                WhenAvailable(() => File.Copy(PathOf(other), PathOf(slot), overwrite: true));
                _expected[slot] = [.. source];
                break;
            case 10 when !_power:
                var oldPath = PathOf(slot);
                _directoryOf[slot] = random.Next(Directories);
                if (PathOf(slot) == oldPath)
                    return;
                Note(slot, $"move to {PathOf(slot)}");
                WhenAvailable(() => File.Move(oldPath, PathOf(slot)));
                break;
            case 11 when !_power:
                Note(slot, "delete");
                WhenAvailable(() => File.Delete(PathOf(slot)));
                _expected[slot] = null;
                break;
            case 12:
                Note(slot, "exclusive open");
                WhenAvailable(() => File.OpenHandle(PathOf(slot), FileMode.Open, FileAccess.Read, FileShare.None).Dispose());
                break;
        }
    }

    private void Note(int slot, string what) => _history[slot].Add($"{DateTime.UtcNow:O} {what}");

    private void WithHandle(int slot, Action<SafeFileHandle> change)
        => WhenAvailable(() =>
        {
            using var handle = File.OpenHandle(PathOf(slot), FileMode.Open, FileAccess.ReadWrite);
            change(handle);
        });

    private void Expect(int slot, int offset, byte[] data)
    {
        if (_expected[slot]!.Length < offset + data.Length)
            Array.Resize(ref _expected[slot], offset + data.Length);
        data.CopyTo(_expected[slot]!, offset);
    }

    /// <summary>
    /// ReFSBees must keep others waiting, not make them fail. Only when it is killed, Windows may drop its oplocks
    /// before its handles.
    /// </summary>
    private void WhenAvailable(Action action)
    {
        var firstAttempt = Stopwatch.GetTimestamp();
        IOException? conflict = null;
        var atKill = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                break;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 1224 && attempt < 500)
            {
                atKill |= conflict is null && _dying;
                conflict ??= ex; // formatting it loads symbols, which can take a minute and must not be timed
                Thread.Sleep(20);
            }
        }
        var duration = Stopwatch.GetElapsedTime(firstAttempt).TotalMilliseconds;
        lock (_longestLock)
        {
            if (duration > _longest.Milliseconds)
                _longest = (duration, $"until {DateTime.UtcNow:HH:mm:ss}{(conflict is null ? "" : ", with conflicts")}");
        }
        if (conflict is null)
            return;

        var kill = Interlocked.Read(ref _lastKill);
        var sinceKill = kill < 0 ? double.MaxValue : Stopwatch.GetElapsedTime(kill, firstAttempt).TotalMilliseconds;
        atKill |= sinceKill < 50;
        Interlocked.Increment(ref atKill ? ref _violationsAtKill : ref _violations);
        Console.WriteLine($"Conflict {(atKill ? "while ReFSBees was killed" : $"{sinceKill:F0} ms after ReFSBees was killed")}, " +
                          $"for {duration:F0} ms: {conflict.Message} {conflict.StackTrace!.Split('\n').First(static l => l.Contains("Soak"))}");
    }

    /// <summary>A mix of chunks that occur over and over, zeros, and unique data.</summary>
    private byte[] Content(Random random, int size)
    {
        var data = new byte[size];
        for (var offset = 0; offset < size;)
        {
            var kind = random.Next(100);
            var chunk = _pool[random.Next(_pool.Length)];
            var skip = random.Next(4) * Unit;
            var part = data.AsSpan(offset, Math.Min(size - offset, random.Next(1, 29) * Unit));
            if (kind < 70)
                chunk.AsSpan(skip, part.Length).CopyTo(part);
            else if (kind < 85)
                random.NextBytes(part);
            offset += part.Length;
        }
        return data;
    }

    #endregion

    #region Comparison

    private void Compare(int slot)
    {
        Interlocked.Increment(ref _comparisons);
        string? difference = null;
        WhenAvailable(() => difference = Difference(PathOf(slot), _expected[slot]));
        if (difference is not null)
            throw new InvalidDataException(
                $"{difference}\nFile ID {FileIdOf(PathOf(slot))}. All that was done to it:\n{string.Join('\n', _history[slot])}\n");
    }

    private static string FileIdOf(string path)
    {
        using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
        return FileHelper.GetFileId(handle).ToString();
    }

    private static string? Difference(string path, byte[]? expected)
    {
        if (File.Exists(path) != (expected is not null))
            return $"{path}: must {(expected is null ? "not " : "")}exist";
        if (expected is null)
            return null;

        var actual = File.ReadAllBytes(path);
        if (actual.Length != expected.Length)
            return $"{path}: {actual.Length} bytes instead of {expected.Length}";
        var same = actual.AsSpan().CommonPrefixLength(expected);
        return same == actual.Length ? null : $"{path}: differs at offset {same} of {actual.Length}";
    }

    private static int Check(string root, string mirror)
    {
        var state = new Dictionary<string, (string What, string Directory)>();
        foreach (var line in File.ReadLines(mirror + @"\log"))
        {
            if (line.Split(' ') is [("B" or "E") and var what, var slot, var directory])
                state[slot] = (what, directory);
        }

        var flushed = state.Where(static s => s.Value.What == "E").ToArray();
        var differences = flushed
            .Select(s => Difference($@"{root}\d{s.Value.Directory}\{s.Key}", File.ReadAllBytes($@"{mirror}\{s.Key}")))
            .OfType<string>()
            .ToArray();
        foreach (var difference in differences)
            Console.WriteLine(difference);
        Console.WriteLine($"CHECK {(differences.Length == 0 && flushed.Length > 0 ? "OK" : "FAILED")}: " +
                          $"{flushed.Length} of {state.Count} files were flushed, {differences.Length} differ");
        return differences.Length == 0 && flushed.Length > 0 ? 0 : 1;
    }

    #endregion
}
