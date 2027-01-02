# ReFSBees Architecture

This document describes the architectural design of ReFSBees, a best-effort block-level deduplication daemon for ReFS on Windows. It is an adaptation of [Zygo/bees](https://github.com/Zygo/bees) for btrfs, re-designed around Windows kernel APIs and ReFS semantics.

## Table of Contents

- [Design Philosophy](#design-philosophy)
- [System Overview](#system-overview)
- [Data Flow](#data-flow)
- [Windows API Surface](#windows-api-surface)
- [Hash Table Design](#hash-table-design)
- [Scan Strategy](#scan-strategy)
- [Deduplication Pipeline](#deduplication-pipeline)
- [Safety & Data Integrity](#safety--data-integrity)
- [Persistence & Crash Recovery](#persistence--crash-recovery)
- [Running as a Service](#running-as-a-service)
- [Platform Constraints](#platform-constraints)
- [Key Architectural Differences from bees](#key-architectural-differences-from-bees)

---

## Design Philosophy

ReFSBees follows the same core philosophy as the original bees:

- **Best-effort**: A fixed-size hash table means some duplicates may be missed when the table is full. This is acceptable — even partial deduplication recovers significant space, and fixed memory usage is the tradeoff.
- **Online**: Runs on a live filesystem without requiring downtime or exclusive access.
- **Incremental**: After the initial full scan, only newly written data is re-scanned.
- **Safe**: Never modifies file contents. Block cloning preserves copy-on-write isolation; a write to either file after dedup allocates a new cluster transparently.

---

## System Overview

```
┌---------------------------------------------------------------------┐
│                          ReFSBees Daemon                            │
│                                                                     │
│  ┌---------------------------------------------------------------┐  │
│  │                         Scanners                              │  │
│  │  Directory walk (initial) / FSCTL_READ_USN_JOURNAL            │  │
│  └--------------------------┬------------------------------------┘  │
│                             │ File references                       │
│                             ▼                                       │
│  ┌---------------------------------------------------------------┐  │
│  │                     Block Hasher Pool                         │  │
│  │  OpenFileById → ReadFile → xxHash64 → Hash Table lookup       │  │
│  └-----------┬----------------------------------┬----------------┘  │
│              │ Hash miss: insert                │ Hash hit          │
│              ▼                                  ▼                   │
│  ┌----------------------┐          ┌-----------------------------┐  │
│  │     Hash Table       │          │    Duplicate Resolver       │  │
│  │  (memory-mapped file)│<---------│  Content compare + extend   │  │
│  └----------------------┘          └--------------┬--------------┘  │
│                                                   │ Verified match  │
│                                                   ▼                 │
│                                    ┌-----------------------------┐  │
│                                    │       Dedup Agent           │  │
│                                    │  FSCTL_DUPLICATE_EXTENTS    │  │
│                                    └-----------------------------┘  │
└---------------------------------------------------------------------┘
```

---

## Data Flow

### Phase 1: Discovery

```
Volume --directory walk--> File ID list
       --FSCTL_READ_USN_JOURNAL--> Changed file references (incremental)
```

The scanners produce batches of file reference numbers (128-bit file IDs on ReFS) representing files whose data blocks need to be hashed.

### Phase 2: Hashing

```
FileId --OpenFileById--> Handle --FSCTL_QUERY_ALLOCATED_RANGES--> Allocated map
                                 --ReadFile (allocated only)--> Block data --xxHash64--> Hash
```

For each file, the hasher first queries allocated ranges via `FSCTL_QUERY_ALLOCATED_RANGES` to build a map of which byte ranges contain data. Unallocated (sparse) regions are skipped entirely — they are known to be zero and do not need to be read, hashed, or stored in the hash table. Only allocated, cluster-aligned blocks are read, hashed, and looked up:
- **Miss**: Insert `(hash, FileId128, offset)` into the table.
- **Hit**: Forward `(newFileId, newOffset, existingFileId, existingOffset)` to the Duplicate Resolver.

Blocks are as large as a cluster, or larger with `--block-size`. They start at multiples of the block size in every file, regardless of holes; the last one of a file may be shorter, so that small files and the ends of files are covered. Matches are still extended and cloned by the cluster. If one ends within a block, that block is looked up as well, but only the part after the match is cloned.

On drives with a seek penalty (`IOCTL_STORAGE_QUERY_PROPERTY`), there is only one worker by default.

### Phase 3: Verification & Extension

```
Candidate pair --ReadFile both--> memcmp --match--> extend forward/backward
                                         --mismatch--> discard (hash collision)
```

The resolver confirms data identity between the two blocks. On a confirmed match, it walks adjacent blocks in both files to extend the deduplicated region to its maximum contiguous length.

### Phase 4: Deduplication

```
Verified region --FSCTL_DUPLICATE_EXTENTS_TO_FILE--> Clusters remapped
```

The dedup agent issues the block clone ioctl. After this, both files' logical clusters point to the same physical clusters. Subsequent writes trigger ReFS copy-on-write at cluster granularity.

---

## Windows API Surface

### File Enumeration & Change Tracking

| API | Purpose |
|---|---|
| `GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)` | List a directory with 128-bit file IDs and attributes (initial crawl). |
| `FSCTL_CREATE_USN_JOURNAL` | Create the journal if the volume has none, which is the default on ReFS. |
| `FSCTL_QUERY_USN_JOURNAL` | Query the journal state: current journal ID, first/next USN, max size. Used to detect journal deletion/recreation and determine the starting read position. |
| `FSCTL_READ_USN_JOURNAL` | Read USN change records from a given USN forward. Input: `READ_USN_JOURNAL_DATA_V1`. Returns `USN_RECORD_V3` entries with change reasons and file references. |

### File Identity & Access

| API | Purpose |
|---|---|
| `GetFileInformationByHandleEx(FileIdInfo)` | Returns `FILE_ID_INFO`: `VolumeSerialNumber` (u64) + `FileId` (`FILE_ID_128`, 16 bytes). The 128-bit file ID is unique within the volume and stable across renames. |
| `OpenFileById(hVolumeHint, FILE_ID_DESCRIPTOR)` | Opens a file handle given a 128-bit file ID. The `FILE_ID_DESCRIPTOR` uses `ExtendedFileId` type with the `FILE_ID_128` value. Requires a handle to any file/directory on the same volume as a hint. |

### Block Cloning

| API | Purpose |
|---|---|
| `FSCTL_DUPLICATE_EXTENTS_TO_FILE` | Clone a byte range from a source file to a destination file at the cluster level. Input: `DUPLICATE_EXTENTS_DATA` struct containing `FileHandle` (source), `SourceFileOffset`, `TargetFileOffset`, and `ByteCount`. All offsets and the byte count must be cluster-aligned. |
| `FSCTL_GET_RETRIEVAL_POINTERS` | Map file offsets to clusters, to find regions that are already shared. Data that is not flushed yet has no clusters. |
| `FSCTL_REQUEST_OPLOCK` | Make conflicting opens by other programs wait while a region is compared and cloned. |

### Sparse File Handling

| API | Purpose |
|---|---|
| `FSCTL_QUERY_ALLOCATED_RANGES` | Query which byte ranges within a file are allocated (non-sparse). Returns an array of `FILE_ALLOCATED_RANGE_BUFFER` describing the allocated regions. Used to determine which clusters contain data vs. which are sparse holes. |
| `FSCTL_SET_SPARSE` | Mark a file as sparse. Required before `FSCTL_SET_ZERO_DATA` can punch holes. If a file participating in dedup is not already sparse, it must be made sparse before reconciling zero ranges. |
| `FSCTL_SET_ZERO_DATA` | Deallocate clusters in a byte range, converting them to sparse holes that read back as zeros. Used to punch out zero-ranges during sparse reconciliation. |

### Hash & I/O

| API | Purpose |
|---|---|
| `ReadFile` | Read file data in cluster-aligned blocks for hashing and comparison. |
| `CreateFileMapping` / `MapViewOfFile` | Memory-map the persistent hash table file. |
| `FlushViewOfFile` | Periodic flush of dirty hash table pages to disk. |

### Binding Strategy: CsWin32

All Win32 API bindings are generated by [CsWin32](https://github.com/microsoft/CsWin32), a source generator that produces type-safe, `SafeHandle`-aware P/Invoke wrappers from Windows SDK metadata. APIs are listed in `NativeMethods.txt` at the project root. CsWin32 generates correct struct layouts, constants, and marshalling automatically — no manual `[StructLayout]` or `[DllImport]` declarations are needed for covered APIs.

For `DeviceIoControl`-based FSCTLs (which require manual input/output buffer management), CsWin32 still provides the `DeviceIoControl` binding and constant definitions (e.g. `FSCTL_DUPLICATE_EXTENTS_TO_FILE`). The IOCTL-specific input/output structs (`DUPLICATE_EXTENTS_DATA`, `READ_USN_JOURNAL_DATA_V1`, etc.) are generated as well where available in the metadata.

---

## Hash Table Design

### Structure

The hash table is a fixed-size, memory-mapped file. Its size is configured at startup and does not grow.

```
Hash Table File
├-- Bucket 0  (4096 bytes = 1 page)
│   ├-- Entry 0:  [xxHash64: 8B] [FILE_ID_128: 16B] [Offset: 8B]  = 32 bytes
│   ├-- Entry 1:  ...
│   ├-- ...
│   └-- Entry 127 (128 entries per bucket at 32 bytes each)
├-- Bucket 1  (4096 bytes)
│   └-- ...
├-- ...
└-- Bucket N
```

- **Entry size**: 32 bytes — `xxHash64 (8) + FILE_ID_128 (16) + Offset (8)`
- **Entries per bucket**: 128 (4096 / 32) — fits exactly in one 4 KB memory page
- **Bucket index**: Derived from the hash value (e.g. `hash % num_buckets` or top bits)
- **Table capacity**: `size_bytes / 32` entries total

### Eviction & LRU Policy

Each bucket operates as an independent LRU list, following the same algorithm as bees:

1. **Insertion**: New entries are inserted at a **random position** among the used entries of the bucket, and the ones after it shift down by one. Only when the bucket is full, the entry at position 127 (tail) is evicted. Evictions are counted, and if there are many, a larger table is recommended after the scan.
2. **Promotion**: When an entry produces a confirmed dedupe match, it is moved to position 0 (head). This pins "useful" hashes near the front.
3. **Replacement**: The first block with a given hash keeps its entry, so that all duplicates share the same clusters. If the entry turns out to be unusable (file deleted, content changed, reference limit reached), the block that was compared with it takes its place.

Buckets are guarded by striped locks. The bucket of a hash depends on the table size, so changing the size starts with an empty table and a full scan. So does changing the block size. The state is reset before the table is replaced, or a crash in between could leave an empty table that is believed to be complete.

### Sizing Guidelines

Every unique block takes one entry of 32 bytes:

| Hash Table Size | Entries | Unique data, 4 KB blocks | Unique data, 64 KB blocks |
|---|---|---|---|
| 128 MB | 4 M | 16 GB | 256 GB |
| 1 GB | 32 M | 128 GB | 2 TB |
| 8 GB | 256 M | 1 TB | 16 TB |

The table is accessed at random. If it does not fit into memory, nearly every block needs a read and later a write of 4 KB, so it should at least not be on a hard drive (`--state-directory`).

A smaller table still finds duplicates that are close to each other in the scan, and long ones, as a single remembered block is enough to find a whole match.

---

## Scan Strategy

### Full Scan

`FSCTL_ENUM_USN_DATA` fails with `ERROR_INVALID_FUNCTION` on ReFS (verified on version 3.14), so on the first run (no saved state), the volume is enumerated by walking the directory tree depth-first. Directories are opened by file ID, which avoids path length limits. Reparse points are not followed.

```
state.LastUsn = current end of the journal
stack = [root]
until stack and queue are empty:
    read the journal from state.LastUsn to its end; queue changed files at the front
    if there are fewer than 1024 files in the queue:
        pop and list directories until 1024 files are found; queue the files, push the subdirectories
    process files from the queue for 10 seconds, then pause them
    checkpoint = LastUsn, stack, queue
```

The journal position is taken *before* the walk, so changes made during the scan are not lost.

Work is done in time slices because a single file can take hours, during which the journal could wrap and all progress could be lost. When a slice is over, files that are being processed are put back into the queue with the offset to continue at. A file that changes while it is paused is processed again from the start, but only after it has been finished: starting over at once might never end with a large file that changes often.

The walk alone would miss what is moved from a directory it has yet to visit to one it has already visited. So while the scan is running, renamed files are queued, and renamed directories are walked (again). The scan is only complete once the journal has been read up to where it ended when the walk was finished.

The scan is repeated every 30 days (`--rescan-days`) to find duplicates of blocks that were evicted from the hash table, and files that were in use for too long.

### Retries

Files that are in use when they are hashed or cloned, and directories that cannot be listed, are tried again after 2 seconds, 1 minute, 10 minutes, 1 hour, 6 hours and 24 hours. After that, they have to wait until they change or for the next full scan. The list is part of the saved state.

### Incremental Scan

```
loop:
    query the journal; if its ID changed or state.LastUsn < FirstUsn: start a full scan
    DeviceIoControl(hVolume, FSCTL_READ_USN_JOURNAL, &readData, ..., outBuf, ...)
    for each USN_RECORD_V3 in outBuf:
        enqueue FileReferenceNumber if the file was closed, unless its parent is the state directory
    state.LastUsn = next USN from output
    repeat until there is nothing to read
    process files from the queue for 10 seconds
    if there was nothing to do: wait 2 seconds
```

Only records with `USN_REASON_CLOSE` count: files that are open for writing cannot be deduplicated, and the record written when they are closed has all the reasons accumulated since they were opened. Renames count at once.

Cloning writes journal records itself. They must not get files processed again: apart from the wasted time, that might never end, as files can keep getting the same data cloned from each other in turns. ReFS ignores `USN_SOURCE_DATA_MANAGEMENT`, which is meant for this. Instead, `FSCTL_WRITE_USN_CLOSE_RECORD` is called right after a file is opened exclusively and again before it is closed. Nobody else can write to it in between, so the records after the first and up to the second are our own and are skipped. What others changed before is part of the first record, even if someone still has the file open.

### USN Reason Filtering

Only records with data-affecting reasons are processed:

| USN Reason Flag | Included |
|---|---|
| `USN_REASON_DATA_OVERWRITE` | Yes |
| `USN_REASON_DATA_EXTEND` | Yes |
| `USN_REASON_DATA_TRUNCATION` | Yes |
| `USN_REASON_FILE_CREATE` | Yes |
| `USN_REASON_RENAME_NEW_NAME` | During a full scan (data unchanged) |
| `USN_REASON_SECURITY_CHANGE` | No |
| `USN_REASON_BASIC_INFO_CHANGE` | No |

---

## Deduplication Pipeline

### Match Extension

When a hash hit is confirmed by content comparison, the resolver extends the match:

```
matchStart = offset
matchEnd   = offset + blockSize

// Skip the comparison if both regions use the same clusters already.
// Regions are at most 16 MB long and must not overlap within a file.

// Extend forward
while (matchEnd < min(whole clusters of file1, of file2)):
    read block at matchEnd from both files
    if blocks differ: break
    matchEnd += blockSize

// Extend backward
while (matchStart > end of the last region cloned):
    matchStart -= blockSize
    read block at matchStart from both files
    if blocks differ:
        matchStart += blockSize
        break
```

The existing block is always the source of the clone. The other way round, earlier duplicates would keep its clusters allocated and nothing would be freed.

With several workers, that can still happen: if two files with the same new data are processed at once, each can become the source of a part of it. When one of them is then cloned from the other, files that were cloned from it before are left with the old clusters, and may pass them on. `CloneTracker` therefore remembers clones for as long as a file is being processed that was there before them. When a file gets other clusters, those cloned from that part of it are queued again. They go through the same steps as any file, which also covers those cloned from them in turn. The number of clones remembered, and how often a file is queued again, are limited; whatever is missed is merged by the next scan of the whole volume.

### Cost/Benefit Filter

A clone fragments the file and adds metadata, so matches that free less than `--min-dedup-size` (16 KB) are skipped, unless they make up all whole clusters of a file. Clusters that are already shared do not count.

### Sparse Range Reconciliation

When two files have verified-identical data in a region to be deduplicated, their sparse layouts may still differ — one file may have allocated clusters where the other has sparse holes (both reading as zeros). Since `FSCTL_DUPLICATE_EXTENTS_TO_FILE` requires the source to be sparse if the destination is sparse, and since block cloning remaps physical clusters, the sparse layouts must be reconciled **before** cloning.

The reconciliation strategy: compute the **union** of all zero-ranges across the files being deduplicated within the matched region. Since the data is verified to be byte-identical, any zero-range in any file represents data that is already zeros in all of them. Punching those ranges as sparse holes in all files before cloning maximizes space savings.

```
For each file pair (source, dest) with a verified match region [start, end):

1. Query allocated ranges in both files over [start, end):
     FSCTL_QUERY_ALLOCATED_RANGES on source → allocated_src[]
     FSCTL_QUERY_ALLOCATED_RANGES on dest   → allocated_dest[]

2. Compute zero_ranges = union of unallocated ranges from both files
   (i.e. ranges that are sparse holes in at least one file)

3. For each file that has allocated clusters in a zero_range:
     a. Ensure the file is sparse: FSCTL_SET_SPARSE (no-op if already sparse)
     b. Punch the hole:           FSCTL_SET_ZERO_DATA over the zero_range

4. Now both files have identical sparse layouts in [start, end).
   Proceed with FSCTL_DUPLICATE_EXTENTS_TO_FILE.
```

This ensures that after deduplication, shared clusters are only allocated for regions that actually contain non-zero data, and sparse holes are consistent.

**Note**: `FSCTL_SET_ZERO_DATA` only deallocates whole clusters. If a zero-range does not align to cluster boundaries, the partial clusters at the edges remain allocated. The reconciliation should restrict zero-range punching to cluster-aligned boundaries.

### Alignment Enforcement

Before issuing `FSCTL_DUPLICATE_EXTENTS_TO_FILE`:

1. **Cluster alignment**: `SourceFileOffset`, `TargetFileOffset`, and `ByteCount` must all be multiples of the volume's cluster size.
2. **Partial last cluster**: Left out. ReFS accepts a byte count that is rounded up beyond the end of the file, but gives the destination a private copy of that cluster.
3. **Size limit**: `ByteCount` must be < 4 GB. Regions are limited to 16 MB anyway.
4. **Integrity Streams**: Both files must have the same Integrity Streams setting. The checksum algorithm is the seed of the block hash, so blocks of files with different settings never match. The setting is compared again before cloning, as it can change and file IDs can be reused.
5. **Sparse compatibility**: If the source is sparse, the destination must be sparse.
6. **Reference limit**: ReFS allows about 8175 references per cluster and then fails with `ERROR_BLOCK_TOO_MANY_REFERENCES`. The block at hand replaces the exhausted one in the hash table.

---

## Safety & Data Integrity

### Content Verification (Critical)

**`FSCTL_DUPLICATE_EXTENTS_TO_FILE` does NOT verify that source and destination data match**. Unlike btrfs's `FILE_EXTENT_SAME` ioctl (which atomically compares and deduplicates), the Windows block clone ioctl unconditionally remaps clusters.

ReFSBees **must** compare every byte of both regions before issuing the clone. A hash match alone is insufficient — xxHash64 has a $2^{-64}$ collision probability per block, which becomes non-negligible at scale (billions of blocks).

### Excluding Writers

To close the gap between content verification and the block clone, both files are opened **without `FILE_SHARE_WRITE`** for the final verify-and-clone sequence. Oplocks make other programs wait for us instead of failing with a sharing violation:

```
For the destination (reading and writing), then the source (reading):
  1. Open a guard handle (FILE_READ_ATTRIBUTES, sharing everything) and request a read-handle oplock on it
  2. Open the data handle (FILE_SHARE_READ | FILE_SHARE_DELETE) and request a read-handle oplock on it
       - If this fails, the file is in use: skip the region and try the file once more later
  3. Close the guard; if its oplock was broken, close the data handle first and give up
Then:
  4. Read and memcmp the entire region
  5. FSCTL_DUPLICATE_EXTENTS_TO_FILE
  6. Close both files
```

The open fails if anyone has the file open for writing, **or has a writable view of it mapped**, even if the handles are closed. Until the files are closed again, nobody else can open them for writing.

An open that conflicts with ours breaks the oplock and waits until we close the file. The broken oplock is noticed between 1 MB reads and before every clone; the request is then abandoned like one for a file in use. Programs that ask not to wait for oplocks get a sharing violation.

- The guard is needed because opening the data handle can take long: virus scanners read the file before the open returns. Others are locked out by then, but there is no handle to request an oplock on yet.
- The data handle needs an oplock of its own because our writes break the guard's.
- Files that are only being read for hashing or matching are opened the same way, but share everything. Their oplock keeps programs waiting that want the file for themselves. Changes through other handles, such as our own clones, take it away, so it is renewed.
- When ReFSBees is killed, its oplocks are gone as soon as its threads are, but Windows then closes its files one at a time. Each close needs a lock on the file within ReFS, which can be held up while ReFS writes data back. Others get sharing violations for the files that are still open: usually for less than a second, but 7 seconds have been seen in the soak test. Nothing in ReFSBees can prevent that, as it does not run anymore. Without kills, there were neither violations nor waits of more than 6 seconds.
- The data handle is opened by `NtCreateFile` with `FILE_OPEN_REQUIRING_OPLOCK`. If someone has the file open for writing, `OpenFileById` would wait for our own guard forever, and it ignores `FILE_FLAG_OPEN_REQUIRING_OPLOCK`.

Byte-range locks (`LockFileEx`) are not sufficient: writes through mapped views ignore them. A view written to between the comparison and the clone silently loses the write (verified on ReFS 3.14). They also block readers.

Requests are executed one at a time, or workers could lock each other out.

### Durability

`FSCTL_DUPLICATE_EXTENTS_TO_FILE` makes the source's data durable by itself. This matters because the destination may have been flushed already, while the source's data may only exist in memory. Verified on ReFS 3.14 by cutting the power of a virtual machine: unflushed files were lost, but no file that was flushed and then cloned from an unflushed one. Hence ReFSBees does not flush the source, which would require opening it for writing and thus shut out readers.

### Safety Nets

- **Holes**: Before a range is deallocated because the other file has a hole there, it is checked to contain only zeros.
- **`--verify`**: A checksum of the destination is taken while it is compared. After cloning, it is read back without the cache. On a mismatch, ReFSBees stops with exit code 3.
- **`--log`**: Every clone and deallocation is logged before it is made, and not made if that fails.
- **`--dry-run`**: Goes through the same steps up to the comparison, but opens files only for reading, does not touch the journal, and keeps its hash table in a temporary directory. As nothing gets shared, matches that overlap may be counted more than once.

### No File Modification

Block cloning does not modify timestamps, security descriptors, or visible contents. The sparse attribute may be set (see above). Files remain independently writable after dedup via copy-on-write.

### Error Handling

- Files deleted or locked between validation and clone: operation fails with a Windows error, logged and skipped.
- Volume full: clone may fail if metadata allocation is needed; logged and skipped.
- Journal overflow: if the USN journal wraps past our saved position, fall back to a full re-scan.

---

## Persistence & Crash Recovery

### Saved State

ReFSBees persists two pieces of state, in `.refsbees` on the volume or in `<--state-directory>\{volume GUID}`:

1. **Hash table file** (`refsbees-hashtable.dat`) — memory-mapped, periodically flushed. On crash, the hash table may be slightly stale (missing recent inserts), which only means some recent duplicates might be rescanned — no data is lost.

2. **Scan cursor file** (`refsbees-state.json`) — contains:
   - USN Journal ID (to detect journal recreation)
   - Last USN read
   - Files in the queue, and where to continue in them
   - Whether the last full scan was completed, and when
   - IDs of the directories the scan has yet to visit
   - Files and directories to try again, and when

### Recovery Behavior

| Scenario | Recovery |
|---|---|
| Clean shutdown | Resume from saved USN position |
| Console closed, logoff, or Windows shutdown | Files are released first, then the state is saved. If that takes longer than Windows allows (about 5 seconds), resume from the last checkpoint |
| Service stopped, or Windows shutdown while running as a service | As for a clean shutdown. Services get `SERVICE_CONTROL_PRESHUTDOWN` before the others are stopped, and the timeout is set to 5 minutes |
| Drive unplugged | Nothing is saved, as files on it look as if they had been deleted. Before every save, the first sector of the volume is read, because ReFS still answers journal queries from memory. A service tries again every minute, and resumes from the last checkpoint |
| Crash during scanning | Resume from the last checkpoint (every minute, or less often if writing the hash table takes more than 6 seconds); some files may be re-scanned (idempotent) |
| Crash or power loss during dedup | No harm — both files have the same content, so it does not matter how far the clone got. |
| Journal ID changed or journal wrapped | Full re-scan triggered |
| Hash table file missing or of another size | Full re-scan with empty table (all blocks are new) |
| State file missing or corrupt | Full re-scan triggered |

---

## Running as a Service

`ServiceHost` runs the same `Daemon` as the console program, and only differs in where the stop signal comes from, and in that errors make it try again instead of exiting. The exception is corruption: it stops with service-specific exit code 3, and the configured restart does not apply, as that is only for crashes. One crash is expected: if the drive with the memory-mapped hash table is unplugged, accessing it cannot be handled.

The service runs as LocalSystem. `--install-service` therefore checks that only administrators can change the program's directory, its contents, and the directories above it. The directories for logs and state are created with access for administrators only (and read access for users to the logs).

While there is nothing to do, nothing is written, so that hard drives can spin down.

`ReFSBees.Configurator` is a separate WinUI 3 program. It does not contain any deduplication logic: it runs `ReFSBees.exe --install-service` and `--uninstall-service`, uses the service control manager to start and stop services, and reads the options back from the service command line. Release builds publish both programs with Native AOT and package them into an MSI with WiX; see the README. The MSI runs `ReFSBees.exe --uninstall-all-services` before removing files, which stops and removes every `ReFSBees-*` service while keeping their state.

---

## Platform Constraints

### FILE_ID_128 Stability

ReFS 128-bit file IDs are stable across renames but may be recycled after deletion. Opening the ID of a deleted file fails with `ERROR_ACCESS_DENIED`. A stored file ID that has been deleted and recycled will open a different file. The content comparison step before cloning prevents this from causing data corruption — the blocks won't match, so the clone will be skipped.

### Block Clone Restrictions

- Cluster-aligned offsets and lengths only (4 KB or 64 KB depending on volume format)
- Maximum 4 GB per operation
- Same volume only
- Same Integrity Streams setting
- Sparse file compatibility required

### Privileges

- **Administrator** or **Backup Operator** privileges required for:
  - Opening the volume handle for USN journal access
  - `FSCTL_DUPLICATE_EXTENTS_TO_FILE` operations
  - `OpenFileById` with data access across all files (`SeBackupPrivilege` and `SeRestorePrivilege` are enabled to bypass access control lists)

---

## Key Architectural Differences from bees

### 1. Hash Table Entry Size

bees stores `(hash: u64, physical_address: u64)` = 16 bytes per entry, with 256 entries per 4 KB bucket. ReFSBees stores `(hash: u64, FileId128: 16B, offset: u64)` = 32 bytes per entry, with 128 entries per bucket. This halves the number of entries per bucket but is necessary because Windows/ReFS does not provide a physical-to-logical reverse mapping.

### 2. No Physical Block Addresses

bees operates on physical block addresses and resolves them to `(root, inode, offset)` on demand via `LOGICAL_INO`. ReFSBees stores logical identifiers `(FileId, offset)` directly. This means:
- No reverse-mapping ioctl needed (which doesn't exist on Windows)
- Hash table entries are larger
- Deleted-file detection requires attempting `OpenFileById` and handling failure

### 3. Content Verification is Mandatory

btrfs `FILE_EXTENT_SAME` atomically verifies content match. Windows `FSCTL_DUPLICATE_EXTENTS_TO_FILE` does not. ReFSBees must perform explicit content comparison in userspace, adding I/O overhead but ensuring data safety.

### 4. Change Detection Mechanism

bees uses btrfs transaction IDs (`min_transid` in `TREE_SEARCH_V2`). ReFSBees uses the USN Change Journal, which is a richer but fundamentally different mechanism — it provides per-file change records with reasons, rather than a filesystem-wide transaction counter.

### 5. No Partial Extent Replacement

bees can rewrite non-matching portions of an extent to free the entire extent (since btrfs extents are all-or-nothing). ReFS block cloning operates at cluster granularity with independent copy-on-write per cluster. There is no need to rewrite non-matching clusters — each cluster is independently shared or not. This simplifies the dedup pipeline (no temporary file copies needed) but means ReFSBees cannot batch-free large extents containing a mix of duplicate and unique data.
