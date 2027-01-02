using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees.Test;

[TestFixture]
public class OptionsTests
{
    [TestCase("4096", 4096L)]
    [TestCase("64KB", 64L << 10)]
    [TestCase("512mb", 512L << 20)]
    [TestCase("1G", 1L << 30)]
    [TestCase("2TB", 2L << 40)]
    public void Parse_Size(string text, long expected)
        => Assert.That(Options.Parse(["--volume", "R:", "--hash-table-size", text]).HashTableSize, Is.EqualTo(expected));

    [TestCase("--volume", "R:", "--hash-table-size", "1XB")]
    [TestCase("--volume", "R:", "--hash-table-size", "-1")]
    [TestCase("--volume", "R:", "--hash-table-size", "9999999999TB")]
    [TestCase("--volume", "R:", "--hash-table-size", "100")]
    [TestCase("--volume", "R:", "--workers", "0")]
    [TestCase("--volume", "R:", "--block-size", "12KB")]
    [TestCase("--volume", "R:", "--block-size", "2MB")]
    [TestCase("--volume", "R:", "--state-directory", "")]
    [TestCase("--volume")]
    [TestCase("--once")]
    [TestCase("R:")]
    public void Parse_Invalid(params string[] args)
        => Assert.That(() => Options.Parse(args), Throws.InstanceOf<FormatException>());
}

[TestFixture]
public class FileQueueTests
{
    private static readonly FILE_ID_128 Id = new(1, 2);

    [Test]
    public void ChangeWhilePaused_ContinuesFirst_ThenStartsOverOnce()
    {
        var queue = new FileQueue();
        queue.Add(Id);
        var file = queue.Take()!;
        file.Offset = 100;
        queue.Pause(file);

        queue = new FileQueue(queue.Save()); // must survive this
        queue.AddChanged(Id);
        file = queue.Take()!;
        Assert.That(file.Offset, Is.EqualTo(100));

        Assert.That(queue.Finish(file), Is.False);
        file = queue.Take()!;
        Assert.That(file.Offset, Is.Zero);
        Assert.That(queue.Finish(file), Is.True);
        Assert.That(queue.Count, Is.Zero);
        Assert.That(queue.Take(), Is.Null);
    }

    [Test]
    public void AddAgain_WhileTaken_StartsOverOnce()
    {
        var queue = new FileQueue();
        queue.AddAgain(Id);
        var file = queue.Take()!;
        queue.AddAgain(Id);
        Assert.That(queue.Finish(file), Is.False);
        queue.AddAgain(Id); // is waiting already
        file = queue.Take()!;
        Assert.That(queue.Finish(file), Is.True);
        Assert.That(queue.Count, Is.Zero);
    }

    [Test]
    public void SameFile_IsQueuedOnce_AndChangedOnesGoFirst()
    {
        var other = new FILE_ID_128(3, 4);
        var queue = new FileQueue();
        queue.Add(Id);
        queue.Add(Id, isRetry: true);
        queue.AddChanged(Id);
        queue.AddChanged(other);
        Assert.That(queue.Save().Select(static f => f.Id), Is.EqualTo(new[] { other.ToString(), Id.ToString() }));
    }
}

[TestFixture]
public class ServiceTests
{
    [TestCase("r:", "ReFSBees-R")]
    [TestCase(@"R:\", "ReFSBees-R")]
    [TestCase(@"C:\mnt\my disk", "ReFSBees-C-MNT-MY-DISK")]
    public void NameFor(string volume, string expected)
        => Assert.That(ServiceInstaller.NameFor(volume), Is.EqualTo(expected));

    [Test]
    public void CommandLine_QuotesAndMakesPathsAbsolute()
    {
        var directory = Environment.CurrentDirectory;
        Assert.That(
            ServiceInstaller.CommandLine(@"C:\Program Files\x.exe", ["--volume", "R:", "--log", "a", "--state-directory", @"C:\my state\", "--verify"]),
            Is.EqualTo($"\"C:\\Program Files\\x.exe\" --service --volume R: --log {Path.Combine(directory, "a")} --state-directory \"C:\\my state\\\\\" --verify"));
    }

    [Test]
    public void Log_StartsOverWhenLarge_KeepingThePrevious()
    {
        var directory = Directory.CreateTempSubdirectory("refsbees-test-").FullName;
        var path = Path.Combine(directory, "x.log");
        using (var log = new ServiceLog(path, maxSize: 1000))
        {
            var (output, error) = (log.CreateWriter(), log.CreateWriter());
            for (var i = 0; i < 100; i++)
                (i % 2 == 0 ? output : error).WriteLine($"line {i}");
        }
        var old = File.ReadAllLines(Path.Combine(directory, "x.old.log"));
        var current = File.ReadAllLines(path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current[^1], Does.EndWith(" line 99"));
            Assert.That(old[^1].Split(' ')[^1], Is.EqualTo((int.Parse(current[0].Split(' ')[^1]) - 1).ToString()));
            Assert.That(new FileInfo(path).Length, Is.LessThan(1200));
        }
        Directory.Delete(directory, recursive: true);
    }

    [Test]
    public void KeepRunning_RetriesAndReportsOnce_ButStopsOnCorruption()
    {
        var problems = new List<string>();
        var runs = 0;
        var exitCode = ServiceHost.KeepRunning(
            _ => throw (++runs < 4 ? new IOException("gone") : new CorruptionException("bad")),
            TimeSpan.FromMilliseconds(200), problems.Add, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(3));
            Assert.That(runs, Is.EqualTo(4));
            Assert.That(problems, Has.Count.EqualTo(2));
            Assert.That(problems[1], Does.Contain("bad"));
        }
    }

    [Test]
    public void KeepRunning_StoppedWhileWaiting_ReturnsAtOnce()
    {
        using var stop = new CancellationTokenSource();
        Assert.That(
            ServiceHost.KeepRunning(_ => throw new IOException("gone"), TimeSpan.FromHours(1), _ => stop.CancelAfter(50), stop.Token),
            Is.Zero);
    }

    [Test]
    public void FindUnprotected_FindsWhatUsersCanChange()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), $"refsbees-test-{Guid.NewGuid()}");
        Permissions.CreateProtectedDirectory(directory, readable: true);
        try
        {
            var program = Path.Combine(directory, "x.exe");
            var library = Path.Combine(directory, "x.dll");
            File.WriteAllText(program, "");
            File.WriteAllText(library, "");
            Assert.That(Permissions.FindUnprotected(program), Is.Null);

            var security = new FileInfo(library).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
            new FileInfo(library).SetAccessControl(security);
            Assert.That(Permissions.FindUnprotected(program), Is.EqualTo(library));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void DriveUnpluggedWhileIdle_IsNoticed()
    {
        Privileges.EnableBackupAndRestore();
        var state = Directory.CreateTempSubdirectory("refsbees-test-").FullName;
        using (var volume = ReFsVolume.Create(2UL * 1024 * 1024 * 1024))
        {
            File.WriteAllBytes(Path.Combine(volume.RootPath, "a"), new byte[100_000]);
            using var daemon = new Daemon(new Options { Volume = volume.DriveLetter, HashTableSize = 4 * 1024 * 1024, StateDirectory = state });
            var run = Task.Run(() => daemon.Run(CancellationToken.None));
            Assert.That(() => daemon.FilesProcessed, Is.Positive.After(60_000, 50));
            Thread.Sleep(5000);
            Assert.That(run.IsCompleted, Is.False);
            volume.Dispose();
            Assert.That(() => run.IsCompleted, Is.True.After(20_000, 50));
            Assert.That(run.IsFaulted, Is.True);
        }
        Directory.Delete(state, recursive: true);
    }

    [Test]
    public void DriveUnplugged_KeepsSavedState()
    {
        Privileges.EnableBackupAndRestore();
        var state = Directory.CreateTempSubdirectory("refsbees-test-").FullName;
        using var volume = ReFsVolume.Create(2UL * 1024 * 1024 * 1024);

        // Full of duplicates, as it could be read from the cache before the drive is gone. Cloning needs the drive.
        var block = new byte[1024 * 1024];
        Random.Shared.NextBytes(block);
        using (var stream = File.Create(Path.Combine(volume.RootPath, "a")))
        {
            for (var i = 0; i < 256; i++)
                stream.Write(block);
        }

        var options = new Options { Volume = volume.DriveLetter, HashTableSize = 4 * 1024 * 1024, Workers = 1, StateDirectory = state };
        RunUntilItReads(static _ => { });
        var file = Directory.GetFiles(state, "refsbees-state.json", SearchOption.AllDirectories).Single();
        var saved = File.ReadAllText(file);
        Assert.That(saved, Does.Contain("Offset"));

        Assert.That(() => RunUntilItReads(_ => volume.Dispose()), Throws.InstanceOf<Win32Exception>().Or.InstanceOf<IOException>());
        Assert.That(File.ReadAllText(file), Is.EqualTo(saved), "the file is not done");
        Directory.Delete(state, recursive: true);

        void RunUntilItReads(Action<Daemon> then)
        {
            using var cancel = new CancellationTokenSource();
            using var daemon = new Daemon(options);
            var run = Task.Run(() => daemon.Run(cancel.Token));
            Assert.That(() => daemon.BytesRead, Is.Positive.After(60_000, 1));
            then(daemon);
            if (volume.IsDisposed)
                Assert.That(() => run.IsCompleted, Is.True.After(60_000, 50), "must notice");
            cancel.Cancel();
            run.GetAwaiter().GetResult();
        }
    }
}

[TestFixture]
public class CloneTrackerTests
{
    private static readonly FILE_ID_128 A = new(1, 0), B = new(2, 0), C = new(3, 0), D = new(4, 0);

    private readonly List<FILE_ID_128> _again = [];

    [SetUp]
    public void SetUp() => _again.Clear();

    private static DedupRequest From(FILE_ID_128 source, FILE_ID_128 dest, long offset = 0, long length = 100)
        => new(source, dest, offset, offset, length);

    [Test]
    public void SourceGetsOtherClusters_ItsClonesFollow_AndTheirs()
    {
        var tracker = new CloneTracker(_again.Add);
        tracker.Begin(A);
        tracker.Add(From(A, B), changed: true);
        tracker.Begin(B);
        Assert.That(tracker.End(B, static () => true), Is.True);
        tracker.Add(From(B, C), changed: true);
        Assert.That(_again, Is.Empty);

        tracker.Add(From(D, A), changed: true);
        Assert.That(_again, Is.EqualTo(new[] { B }), "C has to wait, or it would find the old clusters in B again");
        tracker.End(A, static () => true);

        tracker.Begin(B);
        tracker.Add(From(D, B), changed: true);
        Assert.That(_again, Is.EqualTo(new[] { B, C }));
        tracker.End(B, static () => true);
        tracker.Begin(C);
        tracker.Add(From(D, C), changed: true);
        tracker.End(C, static () => true);
        Assert.That(_again, Is.EqualTo(new[] { B, C }));
        Assert.That(tracker.Count, Is.Zero, "nothing matters anymore");
    }

    [Test]
    public void UnrelatedChanges_AreIgnored()
    {
        var tracker = new CloneTracker(_again.Add);
        tracker.Begin(A);
        tracker.Add(From(A, B), changed: true);
        tracker.Add(From(D, A, offset: 100), changed: true); // another part
        tracker.Add(From(D, A), changed: false); // had them already
        Assert.That(_again, Is.Empty);
    }

    [Test]
    public void FilesThatKeepReplacingEachOther_ComeToAnEnd()
    {
        var tracker = new CloneTracker(_again.Add);
        tracker.Begin(A);
        for (var i = 0; i < 100; i++)
        {
            tracker.Add(From(A, B), changed: true);
            tracker.Add(From(B, A), changed: true);
        }
        Assert.That(_again, Has.Count.LessThan(10));
    }

    [Test]
    public void OldestClones_AreForgotten()
    {
        var tracker = new CloneTracker(_again.Add, maxClones: 10);
        tracker.Begin(A);
        tracker.Add(From(A, B), changed: true);
        for (var i = 0; i < 10; i++)
            tracker.Add(From(A, C), changed: true);
        tracker.Add(From(D, A), changed: true);
        Assert.That(tracker.Count, Is.EqualTo(10));
        Assert.That(_again, Does.Contain(C).And.Not.Contain(B));
    }
}

[TestFixture]
public class RetryListTests
{
    [Test]
    public void Failures_BackOffAndGiveUp_UnlessTheFileChanges()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var id = new FILE_ID_128(1, 2);
        var list = new RetryList();
        list.Failed(id, isDirectory: false, isRetry: false, now);
        Assert.That(list.HasNew, Is.True);

        var previous = TimeSpan.Zero;
        var attempts = 0;
        while (list.Count > 0)
        {
            list = new RetryList(list.Save()); // must survive this
            var due = list.Save()[0].Due;
            Assert.That(due - now, Is.GreaterThan(previous));
            Assert.That(list.Due(due.AddTicks(-1)).Files, Is.Empty);
            Assert.That(list.Due(due).Files, Is.EqualTo(new[] { id }));
            previous = due - now;
            list.Failed(id, isDirectory: false, isRetry: true, now = due);
            attempts++;
        }
        Assert.That(attempts, Is.InRange(3, 20));

        list.Failed(id, isDirectory: false, isRetry: false, now);
        list.Failed(id, isDirectory: false, isRetry: true, now);
        list.Failed(id, isDirectory: false, isRetry: false, now);
        Assert.That(list.HasNew, Is.True, "a change starts over");
    }
}

[TestFixture]
public class RangesTests
{
    [Test]
    public void Intersect_KeepsCommonParts()
        => Assert.That(
            Ranges.Intersect([new(0, 10), new(20, 30)], [new(5, 22), new(25, 40)]),
            Is.EqualTo(new ByteRange[] { new(5, 10), new(20, 22), new(25, 30) }));

    [Test]
    public void Complement_ReturnsGaps()
        => Assert.That(
            Ranges.Complement([new(5, 10), new(10, 12), new(20, 30)], 40),
            Is.EqualTo(new ByteRange[] { new(0, 5), new(12, 20), new(30, 40) }));

    [Test]
    public void SamePhysical_AccountsForOffsetsInsideExtents()
    {
        // Region at cluster 1 of a and cluster 4 of b; clusters 101-103 match, the rest does not.
        List<Extent> a = [new(0, 4096 * 4, 100), new(4096 * 4, 4096 * 6, -1)];
        List<Extent> b = [new(4096 * 3, 4096 * 7, 100), new(4096 * 7, 4096 * 9, -1)];
        Assert.That(
            Ranges.SamePhysical(a, 4096, b, 4096 * 4, 4096 * 5, 4096),
            Is.EqualTo(new ByteRange[] { new(0, 4096 * 3) }));
    }
}

/// <summary>Tests against a real ReFS volume on a temporary VHDX. Requires elevation.</summary>
[TestFixture(4096)]
[TestFixture(65536)]
public class VolumeTests(int clusterSize)
{
    private readonly int Cluster = clusterSize;

    private ReFsVolume _volume = null!;
    private VolumeHandle _handle = null!;
    private string _dir = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        Privileges.EnableBackupAndRestore();
        _volume = ReFsVolume.Create((clusterSize == 4096 ? 2UL : 6UL) * 1024 * 1024 * 1024, (uint)Cluster);
    }

    [OneTimeTearDown]
    // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
    public void OneTimeTearDown() => _volume?.Dispose();

    [SetUp]
    public void SetUp()
    {
        // Every test starts with an empty volume and no state.
        foreach (var directory in new[] { "data", ".refsbees" }.Select(d => Path.Combine(_volume.RootPath, d)))
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        _dir = Directory.CreateDirectory(Path.Combine(_volume.RootPath, "data")).FullName;
        _handle = new VolumeHandle(_volume.DriveLetter);
    }

    [TearDown]
    public void TearDown() => _handle.Dispose();

    #region Helpers

    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    /// <summary>Create a file and make sure it has clusters assigned.</summary>
    private string Create(string name, ReadOnlySpan<byte> data)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        stream.Write(data);
        stream.Flush(flushToDisk: true);
        return path;
    }

    private static SafeFileHandle OpenShared(string path, FileAccess access = FileAccess.Read)
        => File.OpenHandle(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);

    private static FILE_ID_128 IdOf(string path)
    {
        using var handle = OpenShared(path);
        return FileHelper.GetFileId(handle);
    }

    /// <summary>The LCN of every whole cluster of a file; -1 for holes.</summary>
    private long[] ClustersOf(string path)
    {
        using var handle = OpenShared(path, FileAccess.ReadWrite);
        RandomAccess.FlushToDisk(handle);
        var clusters = new long[RandomAccess.GetLength(handle) / Cluster];
        Array.Fill(clusters, -1);
        foreach (var extent in FileHelper.GetExtents(handle, 0, clusters.LongLength * Cluster, Cluster))
        {
            for (var i = extent.Start / Cluster; i < Math.Min(extent.End / Cluster, clusters.Length); i++)
                clusters[i] = extent.Lcn < 0 ? -1 : extent.Lcn + i - extent.Start / Cluster;
        }
        return clusters;
    }

    private void PunchHole(string path, int firstCluster, int count)
    {
        using var handle = OpenShared(path, FileAccess.ReadWrite);
        FileHelper.SetSparse(handle);
        FileHelper.SetZeroData(handle, firstCluster * Cluster, count * Cluster);
    }

    private DedupAgent Process(params string[] paths) => Process(0, paths);

    private DedupAgent Process(long minDedupSize, params string[] paths) => Process(minDedupSize, null, paths);

    private DedupAgent Process(long minDedupSize, int? blockSize, params string[] paths)
    {
        using var table = new HashTable(Path.Combine(_handle.StateDirectory, "test-table.dat"), 1024 * 1024);
        var agent = new DedupAgent(_handle, minDedupSize, verify: true);
        var processor = new FileProcessor(
            _handle, table, new BlockHasher(_handle, table, blockSize), new DuplicateResolver(_handle, blockSize), agent);
        foreach (var path in paths)
            processor.Process(IdOf(path));

        Assert.That(processor.UnreadableFiles, Is.Zero);
        Assert.That(agent.ErrorsEncountered, Is.Zero);
        return agent;
    }

    private long RunDaemon(int workers = 4) => RunDaemon(DaemonOptions with { Workers = workers });

    private Options DaemonOptions => new()
    {
        Volume = _volume.DriveLetter, HashTableSize = 4 * 1024 * 1024, Workers = 4, Once = true, Verify = true,
    };

    private static long RunDaemon(Options options)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var daemon = new Daemon(options);
        daemon.Run(timeout.Token);
        Assert.That(timeout.IsCancellationRequested, Is.False, "never finished");
        return daemon.FilesProcessed;
    }

    #endregion

    #region Hash table and state

    private HashTable OpenTable(int buckets = 1)
        => new(Path.Combine(_handle.StateDirectory, "table.dat"), buckets * HashTable.BucketSize);

    [Test]
    public void HashTable_LookupOrInsert_ReturnsFirstEntryForHash()
    {
        using var table = OpenTable();
        var first = new HashEntry(7, new FILE_ID_128(1, 0), 0);
        var second = new HashEntry(7, new FILE_ID_128(2, 0), Cluster);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(table.LookupOrInsert(first).IsEmpty, Is.True);
            Assert.That(table.LookupOrInsert(second), Is.EqualTo(first));
            Assert.That(table.Lookup(7), Is.EqualTo(first));
            Assert.That(table.Lookup(8).IsEmpty, Is.True);
        }
    }

    [Test]
    public void HashTable_Replace_SwapsEntry()
    {
        using var table = OpenTable();
        var stale = new HashEntry(7, new FILE_ID_128(1, 0), 0);
        var current = new HashEntry(7, new FILE_ID_128(2, 0), Cluster);
        table.LookupOrInsert(stale);

        table.Replace(stale, current);
        Assert.That(table.Lookup(7), Is.EqualTo(current));

        table.Replace(stale, stale); // no longer there
        Assert.That(table.Lookup(7), Is.EqualTo(current));
    }

    [Test]
    public void HashTable_PromotedEntry_OutlivesOthers()
    {
        using var table = OpenTable();
        var useful = new HashEntry(1000, new FILE_ID_128(1, 0), 0);
        table.LookupOrInsert(useful);

        // Without promotion, the entry is certain to be evicted by this many inserts.
        for (ulong hash = 2000; hash < 12000; hash++)
        {
            table.LookupOrInsert(new HashEntry(hash, new FILE_ID_128(2, 0), 0));
            table.Promote(useful);
        }
        Assert.That(table.Lookup(1000), Is.EqualTo(useful));
    }

    [Test]
    public void HashTable_Reopen_KeepsEntriesUnlessSizeChanged()
    {
        var entry = new HashEntry(42, new FILE_ID_128(77, 0), 8192);
        using (var table = OpenTable(4))
            table.LookupOrInsert(entry);

        var path = Path.Combine(_handle.StateDirectory, "table.dat");
        Assert.That(HashTable.Exists(path, 4 * HashTable.BucketSize), Is.True);
        using (var table = OpenTable(4))
            Assert.That(table.Lookup(42), Is.EqualTo(entry));

        Assert.That(HashTable.Exists(path, 3 * HashTable.BucketSize), Is.False);
        using (var table = OpenTable(3))
            Assert.That(table.Lookup(42).IsEmpty, Is.True);
    }

    [Test]
    public void HashTable_CountsEvictions()
    {
        using var table = OpenTable();
        for (var i = 0; i < 3 * HashTable.EntriesPerBucket; i++)
            table.LookupOrInsert(new HashEntry((ulong)i + 1, new FILE_ID_128(1, 1), 0));
        Assert.That(table.Evictions, Is.EqualTo(2 * HashTable.EntriesPerBucket), "none before the bucket is full");
    }

    [Test]
    public void HashTable_ConcurrentUse_KeepsBucketsConsistent()
    {
        using var table = OpenTable(2);
        Parallel.For(0, 200_000, i =>
        {
            var entry = new HashEntry((ulong)(i % 200), new FILE_ID_128(i % 200 + 1, 0), 0);
            var found = table.LookupOrInsert(entry);
            if (!found.IsEmpty && found != entry)
                throw new InvalidOperationException($"Torn entry {found}");
            table.Promote(entry);
        });

        // 100 distinct hashes per bucket fit into its 128 slots, so none may be lost or duplicated.
        for (ulong hash = 0; hash < 200; hash++)
            Assert.That(table.Lookup(hash).Hash, Is.EqualTo(hash));
    }

    [Test]
    public void StateStore_RoundTrips()
    {
        var store = new StateStore(_handle.StateDirectory);
        Assert.That(store.Load().JournalId, Is.Zero);

        store.Save(new ScanState { JournalId = ulong.MaxValue, LastUsn = 99999, PendingDirectories = ["a", "b"] });
        var loaded = store.Load();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.JournalId, Is.EqualTo(ulong.MaxValue));
            Assert.That(loaded.LastUsn, Is.EqualTo(99999));
            Assert.That(loaded.ScanComplete, Is.False);
            Assert.That(loaded.PendingDirectories, Is.EqualTo(new[] { "a", "b" }));
        }
    }

    [Test]
    public void StateStore_CorruptFile_StartsOver()
    {
        File.WriteAllText(Path.Combine(_handle.StateDirectory, "refsbees-state.json"), "{\"JournalId\": 12");
        Assert.That(new StateStore(_handle.StateDirectory).Load().JournalId, Is.Zero);
    }

    #endregion

    #region Volume queries

    [Test]
    public void VolumeHandle_NonReFs_IsRejected()
        => Assert.That(() => new VolumeHandle(Path.GetPathRoot(Environment.SystemDirectory)!), Throws.InstanceOf<NotSupportedException>());

    [Test]
    public void FileId_TextRoundTrips()
    {
        var id = new FILE_ID_128(-2, 0x0123456789ABCDEF);
        Assert.That(FILE_ID_128.Parse(id.ToString()), Is.EqualTo(id));
    }

    [Test]
    public void AllocatedRanges_And_Extents_CoverHeavilyFragmentedFile()
    {
        const int pieces = 600; // more than fit into one query
        var path = Create("fragmented", RandomBytes(pieces * 2 * Cluster));
        for (var i = 0; i < pieces; i++)
            PunchHole(path, i * 2, 1);

        using var handle = OpenShared(path);
        var ranges = FileHelper.QueryAllocatedRanges(handle, 0, pieces * 2 * Cluster, Cluster);
        Assert.That(ranges, Is.EqualTo(Enumerable.Range(0, pieces)
            .Select(i => new ByteRange((i * 2 + 1) * Cluster, (i * 2 + 2) * Cluster))));
        Assert.That(ClustersOf(path).Select(static c => c >= 0),
            Is.EqualTo(Enumerable.Range(0, pieces * 2).Select(static i => i % 2 == 1)));
    }

    [Test]
    public void DirectoryWalker_Resumed_FindsEveryFileOnce()
    {
        var expected = new HashSet<FILE_ID_128>();
        for (var i = 0; i < 20; i++)
        for (var j = 0; j < 5; j++)
            expected.Add(IdOf(Create($@"d{i}\sub{j % 2}\f{j}", "x"u8)));
        Create(@"..\.refsbees\own", "x"u8);

        var found = new List<FILE_ID_128>();
        var walker = new DirectoryWalker(_handle);
        while (!walker.IsComplete)
        {
            found.AddRange(walker.NextBatch(1, []));
            walker = new DirectoryWalker(_handle, walker.SavePending());
        }

        var own = IdOf(Path.Combine(_handle.StateDirectory, "own"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.Unique);
            Assert.That(expected.IsSubsetOf(found), Is.True);
            Assert.That(found, Does.Not.Contain(own));
        }
    }

    [Test]
    public void UsnScanner_ReportsFileOnceClosed()
    {
        var scanner = new UsnScanner(_handle);
        var (id, _, start) = scanner.QueryJournal();
        var path = Path.Combine(_dir, "changed");

        using (var stream = File.Create(path))
        {
            stream.Write(RandomBytes(Cluster));
            stream.Flush(flushToDisk: true);
            Assert.That(scanner.ReadChanges(id, start)!.Value.Files, Is.Empty);
        }

        var changes = scanner.ReadChanges(id, start)!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Files, Is.EqualTo(new[] { IdOf(path) }));
            Assert.That(changes.NextUsn, Is.GreaterThan(start));
            Assert.That(scanner.ReadChanges(id + 1, start), Is.Null, "other journal");
        }
    }

    /// <param name="readerStaysOpen">Then nothing is recorded as closed in between by itself.</param>
    [Test]
    public void UsnScanner_IgnoresOwnClones_ButNoOtherChanges(
        [Values("none", "before", "after", "both")] string otherWrite, [Values] bool readerStaysOpen)
    {
        var data = RandomBytes(4 * Cluster);
        var (a, b) = (Create("a", data), Create("b", data));
        var ownChanges = new OwnChanges();
        var scanner = new UsnScanner(_handle, ownChanges);
        var (id, _, start) = scanner.QueryJournal();

        using (readerStaysOpen ? OpenShared(b) : null)
        {
            if (otherWrite is "before" or "both")
                Write();
            Assert.That(
                new DedupAgent(_handle, ownChanges: ownChanges).Deduplicate(new DedupRequest(IdOf(a), IdOf(b), 0, 0, data.Length)),
                Is.EqualTo(DedupOutcome.Shared));
            if (otherWrite is "after" or "both")
                Write();
        }

        var expected = otherWrite == "none" ? [] : new[] { IdOf(b) };
        Assert.That(new UsnScanner(_handle).ReadChanges(id, start)!.Value.Files, Is.EqualTo(new[] { IdOf(b) }), "the clone is recorded");
        Assert.That(scanner.ReadChanges(id, start)!.Value.Files, Is.EqualTo(expected));

        void Write()
        {
            using var handle = OpenShared(b, FileAccess.ReadWrite);
            RandomAccess.Write(handle, data.AsSpan(0, 100), 0); // the same, to be still able to clone
        }
    }

    #endregion

    #region Deduplication

    [Test]
    public void IdenticalFiles_ShareAllWholeClusters()
    {
        var data = RandomBytes(5 * 1024 * 1024 + 1234); // spans several reads, with a partial last cluster
        var a = Create("a", data);
        var b = Create("b", data);
        var time = File.GetLastWriteTimeUtc(b);

        Process(a, b);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
            Assert.That(File.ReadAllBytes(a), Is.EqualTo(data));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
            Assert.That(File.GetLastWriteTimeUtc(b), Is.EqualTo(time));
        }
    }

    [Test]
    public void ThirdCopy_SharesWithTheFirstTwo()
    {
        var data = RandomBytes(8 * Cluster);
        // In reverse order of creation, so that file IDs decrease.
        var c = Create("c", data);
        var b = Create("b", data);
        var a = Create("a", data);

        Process(a, b, c);
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(a)));
    }

    [Test]
    public void AlreadyShared_IsNotClonedAgain()
    {
        var data = RandomBytes(20 * 1024 * 1024); // more than one region
        var a = Create("a", data);
        var b = Create("b", data);

        Assert.That(Process(a, b).BytesDeduplicated, Is.EqualTo(data.Length));
        Assert.That(Process(a, b, a, b).OperationsPerformed, Is.Zero);
    }

    [Test]
    public void DifferentFiles_AreLeftAlone()
    {
        var a = Create("a", RandomBytes(4 * Cluster));
        var b = Create("b", RandomBytes(4 * Cluster));
        Assert.That(Process(a, b).OperationsPerformed, Is.Zero);
    }

    [Test]
    public void PartialMatch_AtOtherOffset_SharesOnlyMatchingClusters()
    {
        var common = RandomBytes(6 * Cluster);
        byte[] dataA = [.. RandomBytes(3 * Cluster), .. common, .. RandomBytes(Cluster)];
        byte[] dataB = [.. RandomBytes(Cluster), .. common, .. RandomBytes(2 * Cluster)];
        var a = Create("a", dataA);
        var b = Create("b", dataB);

        Assert.That(Process(a, b).BytesDeduplicated, Is.EqualTo(common.Length));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b)[1..7], Is.EqualTo(ClustersOf(a)[3..9]));
            Assert.That(ClustersOf(b).Intersect(ClustersOf(a)).Count(), Is.EqualTo(6));
            Assert.That(File.ReadAllBytes(a), Is.EqualTo(dataA));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(dataB));
        }
    }

    [Test]
    public void RepeatedBlock_BeyondReferenceLimit_KeepsContent()
    {
        const int count = 9_000; // ReFS allows about 8175 references per cluster
        var block = RandomBytes(Cluster);
        var data = new byte[count * Cluster];
        for (var i = 0; i < count; i++)
            block.CopyTo(data, i * Cluster);
        var path = Create("repeated", data);

        Process(path);
        Assert.That(ClustersOf(path).Distinct().Count(), Is.LessThan(count / 100));
        Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(data), Is.True);
    }

    [Test]
    public void WriteAfterDedup_DoesNotAffectTheOtherFile()
    {
        var data = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        Process(a, b);

        using (var handle = OpenShared(a, FileAccess.ReadWrite))
            RandomAccess.Write(handle, new byte[] { 1, 2, 3 }, Cluster);
        Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
    }

    [Test]
    public void ChangedSource_IsNotTrusted()
    {
        var data = RandomBytes(4 * Cluster);
        var other = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        var c = Create("c", data);

        using var table = new HashTable(Path.Combine(_handle.StateDirectory, "stale.dat"), 1024 * 1024);
        var processor = new FileProcessor(
            _handle, table, new BlockHasher(_handle, table), new DuplicateResolver(_handle), new DedupAgent(_handle));
        processor.Process(IdOf(a));
        using (var handle = OpenShared(a, FileAccess.ReadWrite))
            RandomAccess.Write(handle, other, 0);

        processor.Process(IdOf(b));
        processor.Process(IdOf(c));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(a), Is.EqualTo(other));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
            Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(b)), "stale entries must be replaced");
        }
    }

    [Test]
    public void SourceWithNewIntegritySetting_IsReplaced()
    {
        // The same happens if the ID of a deleted file is assigned to a new one with the same data.
        var data = RandomBytes(4 * Cluster);
        var (a, b, c) = (Create("a", data), Create("b", data), Create("c", data));
        using var table = new HashTable(Path.Combine(_handle.StateDirectory, "integrity.dat"), 1024 * 1024);
        var agent = new DedupAgent(_handle);
        var processor = new FileProcessor(
            _handle, table, new BlockHasher(_handle, table), new DuplicateResolver(_handle), agent);
        processor.Process(IdOf(a));
        RunTool("powershell.exe", $"-NoProfile -Command Set-FileIntegrity -FileName '{a}' -Enable $true");

        processor.Process(IdOf(b));
        processor.Process(IdOf(c));
        Assert.That(agent.ErrorsEncountered, Is.Zero);
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(b)));
    }

    [Test]
    public void DeletedSource_IsReplaced()
    {
        var data = RandomBytes(4 * Cluster);
        var (a, b, c) = (Create("a", data), Create("b", data), Create("c", data));
        using var table = new HashTable(Path.Combine(_handle.StateDirectory, "deleted.dat"), 1024 * 1024);
        var processor = new FileProcessor(
            _handle, table, new BlockHasher(_handle, table), new DuplicateResolver(_handle), new DedupAgent(_handle));
        processor.Process(IdOf(a));
        var id = IdOf(a);
        File.Delete(a);

        Assert.That(processor.Process(id), Is.EqualTo(new FileResult(null, InUse: false)), "nothing to try again");
        Assert.That(processor.Process(IdOf(b)).InUse, Is.False);
        Assert.That(processor.Process(IdOf(c)).InUse, Is.False);
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(b)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HoleInOneFile_BecomesHoleInBoth(bool holeInFirst)
    {
        var data = RandomBytes(8 * Cluster);
        Array.Clear(data, 2 * Cluster, 3 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        PunchHole(holeInFirst ? a : b, 2, 3);

        Process(a, b);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(a)[2..5], Is.All.EqualTo(-1));
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
            Assert.That(ClustersOf(b).Count(static c => c >= 0), Is.EqualTo(5));
            Assert.That(File.ReadAllBytes(a), Is.EqualTo(data));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
        }
    }

    [Test]
    public void DifferentIntegritySettings_AreNotMatched()
    {
        var data = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        RunTool("powershell.exe", $"-NoProfile -Command Set-FileIntegrity -FileName '{b}' -Enable $true");
        using (var handle = OpenShared(b))
            Assert.That(FileHelper.GetChecksumAlgorithm(handle), Is.Not.Zero);

        Assert.That(Process(a, b).OperationsPerformed, Is.Zero); // and no errors either
    }

    [Test]
    public void IntegrityStreamsOnBothFiles_AreDeduplicated()
    {
        var data = RandomBytes(40 * Cluster);
        var directory = Directory.CreateDirectory(Path.Combine(_dir, "integrity")).FullName;
        RunTool("powershell.exe", $"-NoProfile -Command Set-FileIntegrity -FileName '{directory}' -Enable $true");
        var a = Create(@"integrity\a", data);
        var b = Create(@"integrity\b", data);
        using (var handle = OpenShared(b))
            Assert.That(FileHelper.GetChecksumAlgorithm(handle), Is.Not.Zero);

        Process(a, b);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
        }
    }

    [Test]
    public void SmallMatch_IsSkippedUnlessItIsTheWholeFile()
    {
        var common = RandomBytes(2 * Cluster);
        var a = Create("a", common);
        var part = Create("part", [.. common, .. RandomBytes(4 * Cluster)]);
        var whole = Create("whole", common);

        Process(4 * Cluster, a, part, whole);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(part).Intersect(ClustersOf(a)), Is.Empty);
            Assert.That(ClustersOf(whole), Is.EqualTo(ClustersOf(a)));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void FileOpenForWriting_IsSkipped(bool openFirst)
    {
        var data = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);

        using (OpenShared(openFirst ? a : b, FileAccess.ReadWrite))
            Assert.That(Process(a, b).OperationsPerformed, Is.Zero);
    }

    [Test]
    public void FileMappedForWriting_IsSkipped_EvenWithoutHandles()
    {
        var data = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);

        using (var map = MemoryMappedFile.CreateFromFile(b, FileMode.Open))
        {
            var view = map.CreateViewAccessor();
            map.Dispose(); // closes the file and the section, the view stays
            using (view)
            {
                Assert.That(Process(a, b).OperationsPerformed, Is.Zero);
                view.Write(0, (byte)~data[0]);
            }
        }
        Assert.That(File.ReadAllBytes(b)[0], Is.EqualTo((byte)~data[0]));
    }

    private static FileStream OpenForWriting(string path)
        => new(path, FileMode.Open, FileAccess.Write, FileShare.Read);

    [TestCase(false)]
    [TestCase(true)]
    public void ExclusiveFile_KeepsWriterWaitingUntilDisposed(bool write)
    {
        var path = Create("a", RandomBytes(Cluster));
        Task<FileStream> writer;
        using (var file = ExclusiveFile.Open(_handle.Handle, IdOf(path), write)!)
        {
            using (OpenShared(path))
                Assert.That(file.IsWanted, Is.False, "readers do not conflict");

            writer = Task.Run(() => OpenForWriting(path));
            Assert.That(() => file.IsWanted, Is.True.After(5000, 10));
            Assert.That(writer.Wait(300), Is.False);
        }

        Assert.That(writer.Wait(5000), Is.True);
        writer.Result.Dispose();
    }

    [Test]
    public void SharedFile_KeepsExclusiveOpenWaiting_EvenAfterChanges()
    {
        var path = Create("a", RandomBytes(4 * Cluster));
        Task<FileStream> opener;
        using (var file = SharedFile.Open(_handle.Handle, IdOf(path), out _)!)
        {
            for (var i = 0; i < 3; i++) // each takes the oplock away
            {
                using (var writer = OpenShared(path, FileAccess.ReadWrite))
                    RandomAccess.Write(writer, RandomBytes(100), 0);
                Assert.That(file.IsWanted, Is.False);
            }

            opener = Task.Run(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None));
            Assert.That(() => file.IsWanted, Is.True.After(5000, 10));
            Assert.That(opener.Wait(300), Is.False);
        }
        Assert.That(opener.Wait(5000), Is.True);
        opener.Result.Dispose();
    }

    [Test]
    public void ExclusiveFile_OwnOperationsDoNotBreakOplock()
    {
        var data = RandomBytes(8 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);

        using (var source = ExclusiveFile.Open(_handle.Handle, IdOf(a))!)
        using (var dest = ExclusiveFile.Open(_handle.Handle, IdOf(b), write: true)!)
        {
            Assert.That(FileHelper.ReadExactly(source.Handle, new byte[Cluster], 0), Is.True);
            FileHelper.SetSparse(dest.Handle);
            FileHelper.SetZeroData(dest.Handle, 0, Cluster);
            Assert.That((int)FileHelper.CloneRange(source.Handle, 0, dest.Handle, 0, data.Length), Is.Zero);
            Assert.That(source.IsWanted || dest.IsWanted, Is.False);

            // Still there, or the lines above prove nothing.
            var writer = Task.Run(() => OpenForWriting(b).Dispose());
            Assert.That(() => dest.IsWanted, Is.True.After(5000, 10));
            dest.Dispose();
            writer.Wait();
        }
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    [Test]
    public void WritersDuringDedup_NeverFailAndLoseNothing([Values] bool writeToSource)
    {
        const int size = 16 * 1024 * 1024;
        var data = RandomBytes(size);
        var a = Create("a", data);
        var b = Create("b", data);
        var (idA, idB) = (IdOf(a), IdOf(b));
        var target = writeToSource ? a : b;
        var expected = (byte[])data.Clone();
        var agent = new DedupAgent(_handle, verify: true);

        var outcomes = new Dictionary<DedupOutcome, int>();
        var latencies = new List<double>();
        var failures = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var writer = Task.Run(() =>
        {
            var random = new Random(1);
            while (!stop.IsCancellationRequested)
            {
                Thread.Sleep(random.Next(60));
                var start = Stopwatch.GetTimestamp();
                try
                {
                    using var stream = OpenForWriting(target);
                    latencies.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    // Write a new value half the time, else the original, so that regions keep matching.
                    var offset = random.Next(size / Cluster) * Cluster;
                    var value = random.Next(2) == 0 ? (byte)random.Next(256) : data[offset];
                    stream.Position = offset;
                    stream.WriteByte(value);
                    expected[offset] = value;
                    stream.Position = offset = random.Next(size / Cluster) * Cluster;
                    stream.WriteByte(data[offset]);
                    expected[offset] = data[offset];
                }
                catch (IOException)
                {
                    failures++;
                }
            }
        });
        while (!stop.IsCancellationRequested)
        {
            // Small regions reach the clone even when some clusters differ.
            var length = Random.Shared.Next(2) == 0 ? size : 16 * Cluster;
            var offset = Random.Shared.Next((size - length) / Cluster + 1) * (long)Cluster;
            var outcome = agent.Deduplicate(new DedupRequest(idA, idB, offset, offset, length));
            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
        }
        writer.Wait();

        latencies.Sort();
        Console.WriteLine($"{latencies.Count} writes, {failures} failed, open took {latencies[latencies.Count / 2]:F2} ms median, " +
                          $"{latencies[^1]:F1} ms at most; {string.Join(", ", outcomes)}; {agent.OperationsPerformed} clones");
        Assert.That(File.ReadAllBytes(target).AsSpan().SequenceEqual(expected), Is.True);
        Assert.That(File.ReadAllBytes(writeToSource ? b : a).AsSpan().SequenceEqual(data), Is.True);
        Assert.That(agent.OperationsPerformed, Is.Positive);
        Assert.That(outcomes.GetValueOrDefault(DedupOutcome.InUse), Is.Positive);
        Assert.That(failures, Is.Zero);
    }

    #endregion

    #region Block size

    private int LargeBlock => 16 * Cluster;

    [Test]
    public void LargeBlocks_IdenticalFiles_ShareAllWholeClusters([Values(3, 16, 37, 600)] int clusters)
    {
        var data = RandomBytes(clusters * Cluster + 1234);
        var a = Create("a", data);
        var b = Create("b", data);

        Process(0, LargeBlock, a, b);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
        }
    }

    [Test]
    public void LargeBlocks_MatchIsExtendedToClusters()
    {
        // The only whole common block is at 32 in one file and 16 in the other.
        var common = RandomBytes(40 * Cluster);
        byte[] dataA = [.. RandomBytes(27 * Cluster), .. common, .. RandomBytes(9 * Cluster)];
        byte[] dataB = [.. RandomBytes(11 * Cluster), .. common, .. RandomBytes(5 * Cluster)];
        var a = Create("a", dataA);
        var b = Create("b", dataB);

        Assert.That(Process(0, LargeBlock, a, b).BytesDeduplicated, Is.EqualTo(common.Length));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b)[11..51], Is.EqualTo(ClustersOf(a)[27..67]));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(dataB));
        }
    }

    [Test]
    public void LargeBlocks_OverlappingMatches_AreClonedOnce()
    {
        // The match with a ends in the middle of the second block, all of which is also in b.
        var data = RandomBytes(32 * Cluster);
        var a = Create("a", [.. data[..(24 * Cluster)], .. RandomBytes(8 * Cluster)]);
        var b = Create("b", [.. RandomBytes(16 * Cluster), .. data[(16 * Cluster)..]]);
        var c = Create("c", data);

        Assert.That(Process(0, LargeBlock, a, b, c).BytesDeduplicated, Is.EqualTo(data.Length));
        Assert.That(ClustersOf(c), Is.EqualTo((long[])[.. ClustersOf(a)[..24], .. ClustersOf(b)[24..]]));
        Assert.That(Process(0, LargeBlock, a, b, c, c).OperationsPerformed, Is.Zero);
        Assert.That(File.ReadAllBytes(c), Is.EqualTo(data));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LargeBlocks_HoleInOneFile_DoesNotShiftBlocks(bool holeInFirst)
    {
        var data = RandomBytes(40 * Cluster);
        Array.Clear(data, 0, 3 * Cluster);
        Array.Clear(data, 18 * Cluster, 2 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        PunchHole(holeInFirst ? a : b, 0, 3);
        PunchHole(holeInFirst ? a : b, 18, 2);

        Process(0, LargeBlock, a, b);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
            Assert.That(ClustersOf(b).Count(static c => c >= 0), Is.EqualTo(35));
            Assert.That(File.ReadAllBytes(a), Is.EqualTo(data));
            Assert.That(File.ReadAllBytes(b), Is.EqualTo(data));
        }
    }

    [Test]
    public void LargeBlocks_SourceChangedWithinBlock_IsReplaced()
    {
        var data = RandomBytes(LargeBlock);
        var (a, b, c) = (Create("a", data), Create("b", data), Create("c", data));
        using var table = new HashTable(Path.Combine(_handle.StateDirectory, "stale.dat"), 1024 * 1024);
        var processor = new FileProcessor(
            _handle, table, new BlockHasher(_handle, table, LargeBlock), new DuplicateResolver(_handle, LargeBlock), new DedupAgent(_handle));
        processor.Process(IdOf(a));
        using (var handle = OpenShared(a, FileAccess.ReadWrite))
            RandomAccess.Write(handle, RandomBytes(100), 5 * Cluster);

        processor.Process(IdOf(b));
        processor.Process(IdOf(c));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(b)));
            Assert.That(File.ReadAllBytes(c), Is.EqualTo(data));
        }
    }

    [Test]
    public void Daemon_BlockSizeChanged_ScansAgain()
    {
        var data = RandomBytes(40 * Cluster);
        var a = Create("a", data);
        RunDaemon();
        RunDaemon();
        Assert.That(RunDaemon(), Is.Zero);

        var large = DaemonOptions with { BlockSize = LargeBlock };
        Assert.That(RunDaemon(large), Is.Positive);
        var b = Create("b", data);
        RunDaemon(large); // finds a only if it is in the new table
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    [Test]
    public void Daemon_BlockSmallerThanCluster_IsRejected()
        => Assert.That(() => new Daemon(DaemonOptions with { BlockSize = Cluster / 2 }), Throws.InstanceOf<NotSupportedException>());

    [Test]
    public void Daemon_AccumulatesSavedSpaceStatistics()
    {
        var data = RandomBytes(4 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        RunDaemon();
        ChangeState(state =>
        {
            Assert.That(state.SavedBytes, Is.EqualTo((long)data.Length));
            Assert.That(state.SavedClones, Is.GreaterThanOrEqualTo(1));
            Assert.That(state.SavedUpdated, Is.Not.Null);
        });

        RunDaemon(); // nothing new to deduplicate
        ChangeState(state => Assert.That(state.SavedBytes, Is.EqualTo((long)data.Length)));

        var c = Create("c", data);
        RunDaemon();
        ChangeState(state =>
        {
            Assert.That(state.SavedBytes, Is.EqualTo(2L * data.Length));
            Assert.That(state.SavedClones, Is.GreaterThanOrEqualTo(2));
        });
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(a)));
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    #endregion

    #region State directory

    [TestCase(false)]
    [TestCase(true)]
    public void Daemon_StateDirectoryElsewhere_IsUsedAndNotScanned(bool sameVolume)
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        _handle.Dispose();
        Directory.Delete(Path.Combine(_volume.RootPath, ".refsbees"), recursive: true);
        var state = sameVolume ? Path.Combine(_dir, "state") : Directory.CreateTempSubdirectory("refsbees-test-").FullName;
        var options = DaemonOptions with { StateDirectory = state };

        RunDaemon(options);
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
        var c = Create("c", data);
        RunDaemon(options); // finds the others only if the table was kept
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(a)));
        RunDaemon(options);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RunDaemon(options), Is.Zero, "must settle");
            Assert.That(Directory.Exists(Path.Combine(_volume.RootPath, ".refsbees")), Is.False);
            Assert.That(Directory.GetDirectories(state), Has.Length.EqualTo(1), "one per volume");
        }
        Directory.Delete(state, recursive: true);
    }

    #endregion

    #region Daemon

    [Test]
    public void Daemon_FilesLargerThanATimeSlice_AreFinished()
    {
        // With clones in every slice.
        var a = RandomBytes(48 * 1024 * 1024);
        var b = RandomBytes(a.Length);
        const int piece = 1024 * 1024;
        for (var i = 0; i < b.Length; i += 2 * piece)
            a.AsSpan(i, piece).CopyTo(b.AsSpan(i));
        var (pathA, pathB) = (Create("a", a), Create("b", b));

        var options = DaemonOptions with { SliceDuration = TimeSpan.FromTicks(1) };
        RunDaemon(options);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClustersOf(pathA).Intersect(ClustersOf(pathB)).Count(), Is.EqualTo(b.Length / 2 / Cluster));
            Assert.That(File.ReadAllBytes(pathA).AsSpan().SequenceEqual(a), Is.True);
            Assert.That(File.ReadAllBytes(pathB).AsSpan().SequenceEqual(b), Is.True);
        }
        RunDaemon(options);
        Assert.That(RunDaemon(options), Is.Zero, "must settle");
    }

    [Test]
    public void Daemon_CancelledWithinFile_SavesOffset()
    {
        var path = Create("a", RandomBytes(256 * 1024 * 1024));
        using (var cancel = new CancellationTokenSource())
        using (var daemon = new Daemon(DaemonOptions with { Workers = 1 }))
        {
            var run = Task.Run(() => daemon.Run(cancel.Token));
            Assert.That(() => daemon.BytesRead, Is.Positive.After(60_000, 1));
            cancel.Cancel();
            run.Wait();
        }
        ChangeState(state =>
        {
            Assert.That(state.Files!.Single(f => f.Id == IdOf(path).ToString()).Offset, Is.Positive);
            Assert.That(state.ScanComplete, Is.False);
        });
    }

    [Test]
    public void Service_DeduplicatesAndSavesStateWhenStopped()
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        var volume = _volume.DriveLetter;
        Permissions.CreateProtectedDirectory(ServiceInstaller.LogDirectory, readable: true);
        File.Delete(ServiceInstaller.LogPathFor(volume));

        ServiceInstaller.Install(volume, ServiceInstaller.CommandLine(
            Path.ChangeExtension(typeof(Daemon).Assembly.Location, ".exe"),
            ["--volume", volume, "--hash-table-size", "4MB"]));
        IReadOnlyList<string> removed;
        try
        {
            Assert.That(() => ClustersOf(b).SequenceEqual(ClustersOf(a)), Is.True.After(120_000, 1000));
        }
        finally
        {
            removed = ServiceInstaller.UninstallAll();
        }
        Assert.That(removed, Does.Contain(ServiceInstaller.NameFor(volume)));
        ChangeState(static state => Assert.That(state.JournalId, Is.Not.Zero, "must be saved"));
        Assert.That(File.ReadAllLines(ServiceInstaller.LogPathFor(volume))[^1], Does.EndWith("Stopped"));
        Assert.That(() => ServiceInstaller.Uninstall(volume), Throws.InstanceOf<Win32Exception>(), "gone");
    }

    [Test]
    public void Program_ToldToStop_ExitsCleanly([Values("ctrl-c", "ctrl-break", "close", "end-session")] string how)
    {
        PInvoke.SetConsoleCtrlHandler(null, false); // Ctrl+C may be off, e.g. over SSH, which is inherited
        Create("a", RandomBytes(32 * 1024 * 1024));
        using var process = System.Diagnostics.Process.Start(new ProcessStartInfo(
            Path.ChangeExtension(typeof(Daemon).Assembly.Location, ".exe"),
            $"--volume {_volume.DriveLetter} --hash-table-size 4MB --workers 1")
        {
            UseShellExecute = true, // a console of its own
        })!;
        try
        {
            Assert.That(() => File.Exists(Path.Combine(_handle.StateDirectory, "refsbees-hashtable.dat")), Is.True.After(60_000, 10));
            Thread.Sleep(300);
            RunTool(Path.ChangeExtension(typeof(VolumeTests).Assembly.Location, ".exe"), $"stop {how} {process.Id}");
            Assert.That(process.WaitForExit(30_000), Is.True);
            Assert.That(process.ExitCode, Is.Zero, "not ended by Windows");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
        ChangeState(static state => Assert.That(state.JournalId, Is.Not.Zero, "must be saved"));
    }

    [Test]
    public void Daemon_Resumed_ContinuesAtOffset_AndStartsOverIfChanged([Values] bool changed)
    {
        var common = RandomBytes(16 * Cluster);
        var a = Create("a", common);
        RunDaemon();
        var b = Create("b", [.. common, .. RandomBytes(16 * Cluster)]);
        var (_, _, usn) = new UsnScanner(_handle).QueryJournal();
        ChangeState(state =>
        {
            state.LastUsn = usn;
            state.Files = [new QueuedFile { Id = IdOf(b).ToString(), Offset = 16 * Cluster, Changed = changed }];
        });

        RunDaemon();
        Assert.That(ClustersOf(b)[..16].Intersect(ClustersOf(a)).Count(), Is.EqualTo(changed ? 16 : 0));
    }

    private static void RunTool(string name, string arguments)
    {
        using var process = System.Diagnostics.Process.Start(
            new ProcessStartInfo(name, arguments) { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, $"{name} {arguments}");
    }

    [Test]
    public void Daemon_OwnClones_AreNotProcessedAgain()
    {
        var data = RandomBytes(16 * Cluster);
        Create("a", data);
        RunDaemon();
        Create("b", data);
        Create("c", data);
        Assert.That(RunDaemon(), Is.EqualTo(2));
        Assert.That(RunDaemon(), Is.Zero);
    }

    [Test]
    public void Daemon_InitialScanThenChanges()
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create(@"x\a", data);
        var b = Create(@"y\z\b", data);
        RunDaemon();
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)), "initial scan");

        var c = Create(@"y\c", data);
        RunDaemon();
        Assert.That(ClustersOf(c), Is.EqualTo(ClustersOf(a)), "change since the last run");

        RunDaemon(); // picks up the journal records of ClustersOf's flushes and our own clones, if any
        Assert.That(RunDaemon(), Is.Zero, "must settle");
    }

    [Test]
    public void Daemon_SourceTemporarilyInUse_TriesAgain()
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        RunDaemon();
        var writer = OpenShared(a, FileAccess.ReadWrite);
        var b = Create("b", data);

        // Released during the wait before the second attempt. The source does not change, so only that can help.
        var release = Task.Run(async () =>
        {
            await Task.Delay(1000);
            writer.Dispose();
        });
        RunDaemon();
        release.Wait();
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    [Test]
    public void Daemon_VolumeFull_KeepsContentAndFreesSpace()
    {
        RunDaemon(); // creates its files
        var data = RandomBytes(64 * 1024 * 1024);
        var a = Create("a", data);
        var b = Create("b", data);
        using (var filler = File.Create(Path.Combine(_dir, "filler")))
        {
            var chunk = RandomBytes(1024 * 1024);
            try
            {
                for (var i = 0; ; i++)
                {
                    BitConverter.TryWriteBytes(chunk, i);
                    filler.Write(chunk);
                    filler.Flush(flushToDisk: true);
                }
            }
            catch (IOException)
            {
                // full
            }
        }

        RunDaemon();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(a).AsSpan().SequenceEqual(data), Is.True);
            Assert.That(File.ReadAllBytes(b).AsSpan().SequenceEqual(data), Is.True);
            Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
        }
    }

    private void ChangeState(Action<ScanState> change)
    {
        var store = new StateStore(_handle.StateDirectory);
        var state = store.Load();
        change(state);
        store.Save(state);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Daemon_MovedDuringScan_IsNotMissed(bool moveDirectory)
    {
        RunDaemon(); // for the hash table and the journal
        var data = RandomBytes(16 * Cluster);
        var a = Create(@"old\sub\a", data);
        var b = Create(@"old\sub\deeper\b", data);
        var (id, _, usn) = new UsnScanner(_handle).QueryJournal();

        // Moved to a directory that has been visited, while the only one left does not contain it anymore.
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        if (moveDirectory)
        {
            Directory.Move(Path.Combine(_dir, @"old\sub"), Path.Combine(_dir, "new"));
            (a, b) = (Path.Combine(_dir, @"new\a"), Path.Combine(_dir, @"new\deeper\b"));
        }
        else
        {
            File.Move(a, a = Path.Combine(_dir, "a"));
            File.Move(b, b = Path.Combine(_dir, "b"));
        }
        ChangeState(state =>
        {
            (state.JournalId, state.LastUsn, state.ScanComplete) = (id, usn, false);
            state.PendingDirectories = [IdOfDirectory(other).ToString()];
        });

        RunDaemon();
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    private static FILE_ID_128 IdOfDirectory(string path)
    {
        using var handle = LockDirectory(path, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE);
        return FileHelper.GetFileId(handle);
    }

    private static SafeFileHandle LockDirectory(string path, FILE_SHARE_MODE share)
    {
        var handle = Windows.Win32.PInvoke.CreateFile(
            path, 0x80000000, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);
        Assert.That(handle.IsInvalid, Is.False);
        return handle;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Daemon_LockedDuringWholeRun_IsRetriedByLaterRun(bool lockDirectory)
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        var b = Create(@"x\y\b", data);

        using (lockDirectory
                   ? LockDirectory(Path.Combine(_dir, "x"), 0)
                   : File.OpenHandle(b, FileMode.Open, FileAccess.Read, FileShare.None))
            RunDaemon();
        Assert.That(ClustersOf(b), Is.Not.EqualTo(ClustersOf(a)));

        // ClustersOf writes nothing, so only the saved list can bring the file up again.
        ChangeState(static state => state.Retries = state.Retries!.Select(static r => r with { Due = DateTime.UtcNow }).ToList());
        RunDaemon();
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
        ChangeState(static state => Assert.That(state.Retries, Is.Empty));
    }

    [Test]
    public void Daemon_LastScanLongAgo_ScansAgain()
    {
        Create("a", RandomBytes(16 * Cluster));
        RunDaemon();
        RunDaemon();
        Assert.That(RunDaemon(), Is.Zero);

        ChangeState(static state => state.LastScan = DateTime.UtcNow.AddDays(-31));
        Assert.That(RunDaemon(), Is.Positive);
        Assert.That(RunDaemon(), Is.Zero);
    }

    [Test]
    public void Daemon_DryRun_ReportsButChangesNothing()
    {
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        var before = (a: ClustersOf(a), b: ClustersOf(b));
        _handle.Dispose();
        Directory.Delete(Path.Combine(_volume.RootPath, ".refsbees"), recursive: true);
        var log = Path.GetTempFileName();

        using (var daemon = new Daemon(new Options { Volume = _volume.DriveLetter, HashTableSize = 4 << 20, DryRun = true, LogFile = log }))
        {
            daemon.Run(CancellationToken.None);
            Assert.That(daemon.BytesDeduplicated, Is.EqualTo(data.Length));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That((ClustersOf(a), ClustersOf(b)), Is.EqualTo((before.a, before.b)));
            Assert.That(Directory.Exists(Path.Combine(_volume.RootPath, ".refsbees")), Is.False);
            Assert.That(File.ReadAllText(log), Does.Contain("would clone"));
        }
        File.Delete(log);
    }

    [Test]
    public void Log_NamesBothFilesAndOffsets()
    {
        var common = RandomBytes(16 * Cluster);
        Create("a", [.. RandomBytes(Cluster), .. common]);
        Create("b", [.. RandomBytes(2 * Cluster), .. common]);
        var log = Path.GetTempFileName();
        File.Delete(log);

        for (var i = 0; i < 2; i++) // the second run must append
        {
            using var daemon = new Daemon(new Options { Volume = _volume.DriveLetter, HashTableSize = 4 << 20, Once = true, LogFile = log });
            daemon.Run(CancellationToken.None);
        }

        var lines = File.ReadAllLines(log);
        Assert.That(lines, Has.Length.EqualTo(2), "header and one clone");
        var fields = lines[1].Split('\t');
        // Either file can come first.
        (string, string)[] ends = [(fields[4], fields[3]), (fields[6], fields[5])];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fields[1..3], Is.EqualTo(new[] { "clone", common.Length.ToString() }));
            Assert.That(ends, Is.EquivalentTo(new[] { (@"\data\a", $"{Cluster}"), (@"\data\b", $"{2 * Cluster}") }));
        }
        File.Delete(log);
    }

    [Test]
    public void Daemon_JournalRecreated_ScansAgain()
    {
        RunDaemon();
        var data = RandomBytes(16 * Cluster);
        var a = Create("a", data);
        var b = Create("b", data);
        RunTool("fsutil.exe", $"usn deletejournal /d {_volume.DriveLetter}");

        RunDaemon();
        Assert.That(ClustersOf(b), Is.EqualTo(ClustersOf(a)));
    }

    [Test]
    public void Daemon_Cancelled_ResumesScan()
    {
        var data = RandomBytes(4 * Cluster);
        for (var i = 0; i < 3000; i++)
            Create($@"d{i / 100}\f{i}", data);

        using (var cancel = new CancellationTokenSource())
        using (var daemon = new Daemon(new Options { Volume = _volume.DriveLetter, HashTableSize = 4 << 20, Workers = 2 }))
        {
            var run = Task.Run(() => daemon.Run(cancel.Token));
            Assert.That(() => daemon.FilesProcessed, Is.GreaterThan(0).After(60_000, 1), "first batch");
            cancel.Cancel();
            run.Wait();
        }

        RunDaemon();
        var first = ClustersOf(Path.Combine(_dir, @"d0\f0"));
        for (var i = 1; i < 3000; i++)
            Assert.That(ClustersOf(Path.Combine(_dir, $@"d{i / 100}\f{i}")), Is.EqualTo(first));
    }

    [Test]
    public void Daemon_ManyWorkersAndConcurrentWriters_KeepContent()
    {
        var blocks = Enumerable.Range(0, 8).Select(_ => RandomBytes(16 * Cluster)).ToArray();
        var expected = new Dictionary<string, byte[]>();
        for (var i = 0; i < 200; i++)
        {
            byte[] data = [.. blocks[i % 8], .. blocks[i * 7 % 5], .. RandomBytes(100)];
            expected[Create($"f{i}", data)] = data;
        }

        var writer = Task.Run(() =>
        {
            foreach (var (path, data) in expected.Where(static (_, i) => i % 3 == 0))
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        using var handle = OpenShared(path, FileAccess.ReadWrite);
                        var patch = RandomBytes(100);
                        RandomAccess.Write(handle, patch, 5000);
                        patch.CopyTo(data, 5000);
                        break;
                    }
                    catch (IOException) when (attempt < 1000)
                    {
                        Thread.Sleep(1); // being deduplicated right now
                    }
                }
            }
        });
        RunDaemon(workers: 8);
        writer.Wait();
        RunDaemon(workers: 8);

        foreach (var (path, data) in expected)
            Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(data), Is.True, path);
        var used = expected.Keys.SelectMany(ClustersOf).Distinct().Count();
        Assert.That(used, Is.LessThanOrEqualTo(8 * 16 + 67 * 2)); // the blocks, plus the patched clusters and the single ones before them
    }

    #endregion
}
