using Windows.Win32.Storage.FileSystem;

namespace ReFSBees.Test;

[TestFixture]
public class Tests
{
    private ReFsVolume _volume = null!;
    private string _rootPath = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        // 512 MB VHDX, 4K cluster ReFS
        _volume = ReFsVolume.Create(512UL * 1024 * 1024, 4096);
        _rootPath = _volume.RootPath;
        Console.WriteLine($"Test volume mounted at {_volume.DriveLetter}");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
        _volume?.Dispose();
    }

    #region HashTable Tests

    [Test]
    public void HashTable_InsertAndLookup()
    {
        var path = Path.Combine(_rootPath, ".refsbees", "test-ht-1.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var ht = new HashTable(path, 4096 * 4); // 4 buckets

        var fileId = new FILE_ID_128(42, 0);
        var entry = new HashEntry(123456UL, fileId, 0);

        ht.Insert(entry);
        var found = ht.Lookup(123456UL);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.IsEmpty, Is.False);
            Assert.That(found.Hash, Is.EqualTo(123456UL));
            Assert.That(found.FileId, Is.EqualTo(fileId));
            Assert.That(found.Offset, Is.EqualTo(0L));
        }
    }

    [Test]
    public void HashTable_LookupMiss_ReturnsEmpty()
    {
        var path = Path.Combine(_rootPath, ".refsbees", "test-ht-2.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var ht = new HashTable(path, 4096 * 4);

        var found = ht.Lookup(999999UL);
        Assert.That(found.IsEmpty, Is.True);
    }

    [Test]
    public void HashTable_Promote_MovesToFront()
    {
        var path = Path.Combine(_rootPath, ".refsbees", "test-ht-3.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var ht = new HashTable(path, 4096 * 4);

        var fileId1 = new FILE_ID_128(1, 0);
        var fileId2 = new FILE_ID_128(2, 0);

        // Insert two entries that hash to the same bucket
        // Since bucket = hash % bucketCount, and we have 4 buckets,
        // hashes 0,4,8,... go to bucket 0
        var entry1 = new HashEntry(0UL, fileId1, 0);
        var entry2 = new HashEntry(0UL, fileId2, 4096);

        ht.Insert(entry1);
        ht.Insert(entry2);

        // Promote entry1
        ht.Promote(0UL, fileId1, 0);

        // Both should still be findable
        var found = ht.Lookup(0UL);
        Assert.That(found.IsEmpty, Is.False);
    }

    [Test]
    public void HashTable_FlushAndReopen_DataPersists()
    {
        var path = Path.Combine(_rootPath, ".refsbees", "test-ht-4.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var fileId = new FILE_ID_128(77, 0);
        var entry = new HashEntry(42UL, fileId, 8192);

        using (var ht = new HashTable(path, 4096 * 4))
        {
            ht.Insert(entry);
            ht.Flush();
        }

        // Reopen
        using (var ht = new HashTable(path, 4096 * 4))
        {
            var found = ht.Lookup(42UL);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found.IsEmpty, Is.False);
                Assert.That(found.Hash, Is.EqualTo(42UL));
                Assert.That(found.FileId, Is.EqualTo(fileId));
                Assert.That(found.Offset, Is.EqualTo(8192L));
            }
        }
    }

    #endregion

    #region StateStore Tests

    [Test]
    public void StateStore_SaveAndLoad_RoundTrips()
    {
        var stateDir = Path.Combine(_rootPath, ".refsbees", "test-state-1");
        Directory.CreateDirectory(stateDir);
        var store = new StateStore(stateDir);

        var state = new ScanState
        {
            JournalId = 12345UL,
            LastUsn = 99999,
            InitialScanComplete = true,
            InitialScanCursor = 42,
        };

        store.Save(state);
        var loaded = store.Load();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.JournalId, Is.EqualTo(12345UL));
            Assert.That(loaded.LastUsn, Is.EqualTo(99999));
            Assert.That(loaded.InitialScanComplete, Is.True);
            Assert.That(loaded.InitialScanCursor, Is.EqualTo(42));
        }
    }

    [Test]
    public void StateStore_LoadMissing_ReturnsDefault()
    {
        var stateDir = Path.Combine(_rootPath, ".refsbees", "test-state-2");
        Directory.CreateDirectory(stateDir);
        var store = new StateStore(stateDir);

        var loaded = store.Load();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.JournalId, Is.EqualTo(0UL));
            Assert.That(loaded.InitialScanComplete, Is.False);
        }
    }

    #endregion

    #region FileHelper Tests

    [Test]
    public void FileHelper_GetFileId_ReturnsNonEmpty()
    {
        var filePath = Path.Combine(_rootPath, "test-fileid.bin");
        File.WriteAllBytes(filePath, new byte[4096]);

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var fileId = FileHelper.GetFileId(handle);

        Assert.That(fileId, Is.Not.Null);
        Assert.That(fileId.Value.IsEmpty, Is.False);
    }

    [Test]
    public void FileHelper_GetFileSize_ReturnsCorrectSize()
    {
        var filePath = Path.Combine(_rootPath, "test-filesize.bin");
        var data = new byte[12345];
        File.WriteAllBytes(filePath, data);

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var size = FileHelper.GetFileSize(handle);

        Assert.That(size, Is.EqualTo(12345));
    }

    [Test]
    public void FileHelper_ReadBlock_ReadsCorrectData()
    {
        var filePath = Path.Combine(_rootPath, "test-readblock.bin");
        var data = new byte[8192];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(filePath, data);

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[4096];
        var ok = FileHelper.ReadBlock(handle, buf, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(buf, Is.EqualTo(data[..4096]));
        }

        ok = FileHelper.ReadBlock(handle, buf, 4096);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(buf, Is.EqualTo(data[4096..8192]));
        }
    }

    [Test]
    public void FileHelper_LockAndUnlock_Succeeds()
    {
        var filePath = Path.Combine(_rootPath, "test-lock.bin");
        File.WriteAllBytes(filePath, new byte[8192]);

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FileHelper.LockRange(handle, 0, 4096), Is.True);
            Assert.That(FileHelper.UnlockRange(handle, 0, 4096), Is.True);
        }
    }

    [Test]
    public void FileHelper_LockExclusive_SecondLockFails()
    {
        var filePath = Path.Combine(_rootPath, "test-lock-excl.bin");
        File.WriteAllBytes(filePath, new byte[8192]);

        using var handle1 = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var handle2 = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        using (Assert.EnterMultipleScope())
        {
            // First lock succeeds
            Assert.That(FileHelper.LockRange(handle1, 0, 4096), Is.True);

            // Second lock on same range from different handle should fail (FAIL_IMMEDIATELY)
            Assert.That(FileHelper.LockRange(handle2, 0, 4096), Is.False);

            // Non-overlapping lock should succeed
            Assert.That(FileHelper.LockRange(handle2, 4096, 4096), Is.True);

            // Cleanup
            Assert.That(FileHelper.UnlockRange(handle1, 0, 4096), Is.True);
            Assert.That(FileHelper.UnlockRange(handle2, 4096, 4096), Is.True);
        }
    }

    [Test]
    public void FileHelper_SparseFile_QueryAllocatedRanges()
    {
        var filePath = Path.Combine(_rootPath, "test-sparse.bin");

        // Create a file with data, mark sparse, punch a hole
        using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite))
        {
            var data = new byte[4096 * 4]; // 16 KB
            Random.Shared.NextBytes(data);
            fs.Write(data);
        }

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        FileHelper.SetSparse(handle);

        // Punch a hole in the middle (clusters 1-2)
        FileHelper.SetZeroData(handle, 4096, 8192);

        // Query allocated ranges — should show holes
        var ranges = FileHelper.QueryAllocatedRanges(handle, 0, 4096 * 4).ToList();

        // We expect at least two allocated ranges: [0, 4096) and [12288, 16384)
        // (the middle 8K was zeroed)
        Assert.That(ranges, Has.Count.GreaterThanOrEqualTo(2));
        Assert.That(ranges[0].Offset, Is.EqualTo(0));
    }

    #endregion

    #region Dedup Pipeline Integration Tests

    [Test]
    public void DedupPipeline_IdenticalFiles_Deduplicates()
    {
        // Create two identical files
        var data = new byte[4096 * 4]; // 16 KB, 4 clusters
        Random.Shared.NextBytes(data);

        var file1 = Path.Combine(_rootPath, "dedup-src.bin");
        var file2 = Path.Combine(_rootPath, "dedup-dst.bin");
        File.WriteAllBytes(file1, data);
        File.WriteAllBytes(file2, data);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-dedup-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16); // small

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        // Get file IDs
        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        // Hash file1 first (populates hash table)
        var hits1 = hasher.HashFile(id1).ToList();
        Assert.That(hits1, Is.Empty, "No duplicates expected for first file");

        // Hash file2 — should find duplicates
        var hits2 = hasher.HashFile(id2).ToList();
        Assert.That(hits2, Is.Not.Empty, "Should detect duplicates for second file");

        // Resolve and dedup
        var dedupCount = 0;
        foreach (var (existing, candidate) in hits2)
        {
            var request = resolver.Resolve(existing, candidate);
            if (request.HasValue)
            {
                var ok = agent.Deduplicate(request.Value);
                if (ok) dedupCount++;
            }
        }

        Assert.That(dedupCount, Is.GreaterThan(0), "Should have performed at least one dedup operation");
        Assert.That(agent.BytesDeduplicated, Is.GreaterThan(0));

        // Verify file contents are still correct after dedup
        var readBack1 = File.ReadAllBytes(file1);
        var readBack2 = File.ReadAllBytes(file2);
        Assert.That(readBack1, Is.EqualTo(data), "Source file corrupted after dedup");
        Assert.That(readBack2, Is.EqualTo(data), "Dest file corrupted after dedup");
    }

    [Test]
    public void DedupPipeline_DifferentFiles_NoDedup()
    {
        var data1 = new byte[4096 * 2];
        var data2 = new byte[4096 * 2];
        Random.Shared.NextBytes(data1);
        Random.Shared.NextBytes(data2);

        var file1 = Path.Combine(_rootPath, "diff-1.bin");
        var file2 = Path.Combine(_rootPath, "diff-2.bin");
        File.WriteAllBytes(file1, data1);
        File.WriteAllBytes(file2, data2);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-diff-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16);

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);

        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        hasher.HashFile(id1).ToList();
        var hits = hasher.HashFile(id2).ToList();

        // Any hash hits should fail content verification
        foreach (var (existing, candidate) in hits)
        {
            var request = resolver.Resolve(existing, candidate);
            Assert.That(request, Is.Null, "Different files should not produce valid dedup requests");
        }
    }

    [Test]
    public void DedupPipeline_DataIntegrity_AfterDedup()
    {
        // Write distinctive patterns to each cluster so we can verify per-cluster integrity
        var clusterSize = 4096;
        var clusterCount = 8;
        var data = new byte[clusterSize * clusterCount];
        for (int i = 0; i < clusterCount; i++)
        {
            // Fill each cluster with a repeating pattern of its index
            data.AsSpan(i * clusterSize, clusterSize).Fill((byte)(i + 1));
        }

        var file1 = Path.Combine(_rootPath, "integrity-src.bin");
        var file2 = Path.Combine(_rootPath, "integrity-dst.bin");
        File.WriteAllBytes(file1, data);
        File.WriteAllBytes(file2, data);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-integrity-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16);

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        hasher.HashFile(id1).ToList();
        foreach (var (existing, candidate) in hasher.HashFile(id2))
        {
            var request = resolver.Resolve(existing, candidate);
            if (request.HasValue)
                agent.Deduplicate(request.Value);
        }

        // Verify full content is intact
        var readBack1 = File.ReadAllBytes(file1);
        var readBack2 = File.ReadAllBytes(file2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(readBack1, Is.EqualTo(data));
            Assert.That(readBack2, Is.EqualTo(data));
        }

        // Verify per-cluster patterns
        for (int i = 0; i < clusterCount; i++)
        {
            var expected = (byte)(i + 1);
            for (int j = 0; j < clusterSize; j++)
            {
                Assert.That(readBack2[i * clusterSize + j], Is.EqualTo(expected),
                    $"Cluster {i} byte {j} corrupted in dest file");
            }
        }

        // Now modify one file after dedup — COW should keep the other intact
        var modified = new byte[clusterSize];
        modified.AsSpan().Fill(0xFF);
        using (var fs = new FileStream(file2, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(modified);
        }

        // Source file should still have original data (COW)
        var srcAfterModify = File.ReadAllBytes(file1);
        Assert.That(srcAfterModify, Is.EqualTo(data), "Source file corrupted after COW write to dest");

        // Dest file first cluster should be modified
        var dstAfterModify = File.ReadAllBytes(file2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dstAfterModify[..clusterSize], Is.EqualTo(modified));
            Assert.That(dstAfterModify[clusterSize..], Is.EqualTo(data[clusterSize..]));
        }
    }

    #endregion

    #region Sparse File Dedup Tests

    [Test]
    public void DedupPipeline_SparseFiles_PreservesHoles()
    {
        const int clusterSize = 4096;
        // Create a file, make it sparse, write data only to certain clusters
        var file1 = Path.Combine(_rootPath, "sparse-src.bin");
        var file2 = Path.Combine(_rootPath, "sparse-dst.bin");

        const int totalSize = clusterSize * 8; // 32 KB
        var data = new byte[totalSize];
        Random.Shared.NextBytes(data);

        File.WriteAllBytes(file1, data);
        File.WriteAllBytes(file2, data);

        // Make both sparse and punch identical holes
        using (var h = File.OpenHandle(file1, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            FileHelper.SetSparse(h);
            FileHelper.SetZeroData(h, clusterSize * 2, clusterSize * 2); // hole at clusters 2-3
        }
        using (var h = File.OpenHandle(file2, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            FileHelper.SetSparse(h);
            FileHelper.SetZeroData(h, clusterSize * 2, clusterSize * 2); // same hole
        }

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-sparse-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16);

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        hasher.HashFile(id1).ToList();
        foreach (var (existing, candidate) in hasher.HashFile(id2))
        {
            var request = resolver.Resolve(existing, candidate);
            if (request.HasValue)
                agent.Deduplicate(request.Value);
        }

        // Verify sparse holes are preserved — allocated ranges should still skip clusters 2-3
        using var hCheck = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var ranges = FileHelper.QueryAllocatedRanges(hCheck, 0, totalSize).ToList();

        // Should have allocated ranges that skip the hole
        var allocatedBytes = ranges.Sum(r => r.Length);
        Assert.That(allocatedBytes, Is.LessThan(totalSize),
            "Sparse holes should be preserved after dedup");

        // Content should still match
        var readBack1 = File.ReadAllBytes(file1);
        var readBack2 = File.ReadAllBytes(file2);
        Assert.That(readBack2, Is.EqualTo(readBack1));
    }

    [Test]
    public void DedupPipeline_SparseAndNonSparse_ReconcilesSparseLayout()
    {
        var clusterSize = 4096;
        var totalSize = clusterSize * 4;
        var data = new byte[totalSize];
        Random.Shared.NextBytes(data);

        var file1 = Path.Combine(_rootPath, "sparse-mixed-1.bin");
        var file2 = Path.Combine(_rootPath, "sparse-mixed-2.bin");

        // File1: sparse with hole at cluster 1
        File.WriteAllBytes(file1, data);
        using (var h = File.OpenHandle(file1, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            FileHelper.SetSparse(h);
            FileHelper.SetZeroData(h, clusterSize, clusterSize);
        }

        // File2: not sparse, but same content (data at cluster 1 is now zeros in file1)
        // Write file2 with zeros at cluster 1 to match
        var data2 = (byte[])data.Clone();
        Array.Clear(data2, clusterSize, clusterSize);
        File.WriteAllBytes(file2, data2);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-sparse-mixed-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16);

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        hasher.HashFile(id1).ToList();
        foreach (var (existing, candidate) in hasher.HashFile(id2))
        {
            var request = resolver.Resolve(existing, candidate);
            if (request.HasValue)
                agent.Deduplicate(request.Value);
        }

        // Both files should still read the same
        var readBack1 = File.ReadAllBytes(file1);
        var readBack2 = File.ReadAllBytes(file2);
        Assert.That(readBack2, Is.EqualTo(readBack1), "Content mismatch after sparse reconciliation");
    }

    #endregion

    #region Locking & Concurrency Tests

    [Test]
    public void Locking_ConcurrentDedupAttempts_NoCorruption()
    {
        var clusterSize = 4096;
        var totalSize = clusterSize * 16; // 64 KB
        var data = new byte[totalSize];
        Random.Shared.NextBytes(data);

        // Create 4 copies of the same file
        var files = new string[4];
        for (int i = 0; i < 4; i++)
        {
            files[i] = Path.Combine(_rootPath, $"concurrent-{i}.bin");
            File.WriteAllBytes(files[i], data);
        }

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-concurrent-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 64);

        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        // Get all file IDs
        var ids = new FILE_ID_128[4];
        for (int i = 0; i < 4; i++)
        {
            using var h = File.OpenHandle(files[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            ids[i] = FileHelper.GetFileId(h)!.Value;
        }

        // Hash all files
        for (int i = 0; i < 4; i++)
            hasher.HashFile(ids[i]).ToList();

        // Now try to dedup all pairs concurrently
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        Parallel.For(0, 4, i =>
        {
            try
            {
                foreach (var (existing, candidate) in hasher.HashFile(ids[i]))
                {
                    var request = resolver.Resolve(existing, candidate);
                    if (request.HasValue)
                        agent.Deduplicate(request.Value);
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        // Verify no unhandled exceptions
        Assert.That(errors, Is.Empty, $"Concurrent dedup errors: {string.Join("; ", errors.Select(e => e.Message))}");

        // Verify all files still readable and contain correct data
        for (int i = 0; i < 4; i++)
        {
            var readBack = File.ReadAllBytes(files[i]);
            Assert.That(readBack, Is.EqualTo(data), $"File {i} corrupted after concurrent dedup");
        }
    }

    [Test]
    public void Locking_WriteWhileLocked_IsBlocked()
    {
        var filePath = Path.Combine(_rootPath, "test-write-lock.bin");
        File.WriteAllBytes(filePath, new byte[8192]);

        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        // Lock the first cluster
        Assert.That(FileHelper.LockRange(handle, 0, 4096), Is.True);

        // Another handle trying to lock the same range should fail
        using var handle2 = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FileHelper.LockRange(handle2, 0, 4096), Is.False);

            // Unlock and try again — should succeed
            Assert.That(FileHelper.UnlockRange(handle, 0, 4096), Is.True);
            Assert.That(FileHelper.LockRange(handle2, 0, 4096), Is.True);
            Assert.That(FileHelper.UnlockRange(handle2, 0, 4096), Is.True);
        }
    }

    #endregion

    #region USN Scanner Tests

    [Test]
    public void UsnScanner_QueryJournal_Succeeds()
    {
        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var scanner = new UsnScanner(volumeHandle);

        var (journalId, firstUsn, nextUsn) = scanner.QueryJournal();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(journalId, Is.Not.EqualTo(0UL));
            Assert.That(nextUsn, Is.GreaterThanOrEqualTo(firstUsn));
        }
    }

    [Test]
    public void UsnScanner_EnumerateAllFiles_FindsFiles()
    {
        // Create some test files
        var testFile = Path.Combine(_rootPath, "usn-enum-test.bin");
        File.WriteAllBytes(testFile, new byte[4096]);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var scanner = new UsnScanner(volumeHandle);

        var files = scanner.EnumerateAllFiles().ToList();
        Assert.That(files, Is.Not.Empty, "Should find at least one file");
    }

    #endregion

    #region Block Clone Data Integrity Tests

    [Test]
    public void BlockClone_PartialOverlap_NoCorruption()
    {
        var clusterSize = 4096;
        // File1: AABBCCDD (4 clusters with distinct patterns)
        // File2: AABBCCDD (identical)
        // After dedup of clusters 0-1: file2's clusters 0-1 should point to file1's
        // Then modify file1's cluster 0 — file2 should be unaffected (COW)
        var data = new byte[clusterSize * 4];
        for (int i = 0; i < 4; i++)
            data.AsSpan(i * clusterSize, clusterSize).Fill((byte)('A' + i));

        var file1 = Path.Combine(_rootPath, "clone-partial-1.bin");
        var file2 = Path.Combine(_rootPath, "clone-partial-2.bin");
        File.WriteAllBytes(file1, data);
        File.WriteAllBytes(file2, data);

        using var volumeHandle = new VolumeHandle(_volume.DriveLetter);
        var htPath = Path.Combine(_rootPath, ".refsbees", "test-clone-partial-ht.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(htPath)!);
        using var hashTable = new HashTable(htPath, 4096 * 16);
        var hasher = new BlockHasher(volumeHandle, hashTable);
        var resolver = new DuplicateResolver(volumeHandle, hashTable);
        var agent = new DedupAgent(volumeHandle);

        using var h1 = File.OpenHandle(file1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var h2 = File.OpenHandle(file2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var id1 = FileHelper.GetFileId(h1)!.Value;
        var id2 = FileHelper.GetFileId(h2)!.Value;

        hasher.HashFile(id1).ToList();
        foreach (var (existing, candidate) in hasher.HashFile(id2))
        {
            var request = resolver.Resolve(existing, candidate);
            if (request.HasValue)
                agent.Deduplicate(request.Value);
        }

        // Modify file1 cluster 0
        using (var fs = new FileStream(file1, FileMode.Open, FileAccess.Write))
        {
            var newCluster = new byte[clusterSize];
            newCluster.AsSpan().Fill(0xFF);
            fs.Write(newCluster);
        }

        // File2 should be completely unchanged
        var readBack2 = File.ReadAllBytes(file2);
        Assert.That(readBack2, Is.EqualTo(data), "File2 should be unaffected by write to file1 (COW)");

        // File1 should have the modification
        var readBack1 = File.ReadAllBytes(file1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(readBack1[0], Is.EqualTo(0xFF));
            Assert.That(readBack1[clusterSize..], Is.EqualTo(data[clusterSize..]));
        }
    }

    #endregion
}