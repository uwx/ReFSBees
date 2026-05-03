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
│  │                        USN Scanner                            │  │
│  │  FSCTL_ENUM_USN_DATA (initial) / FSCTL_READ_USN_JOURNAL       │  │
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
Volume --FSCTL_ENUM_USN_DATA--> File reference list
       --FSCTL_READ_USN_JOURNAL--> Changed file references (incremental)
```

The scanner produces a stream of file reference numbers (128-bit file IDs on ReFS) representing files whose data blocks need to be hashed.

### Phase 2: Hashing

```
FileId --OpenFileById--> Handle --FSCTL_QUERY_ALLOCATED_RANGES--> Allocated map
                                 --ReadFile (allocated only)--> Block data --xxHash64--> Hash
```

For each file, the hasher first queries allocated ranges via `FSCTL_QUERY_ALLOCATED_RANGES` to build a map of which byte ranges contain data. Unallocated (sparse) regions are skipped entirely — they are known to be zero and do not need to be read, hashed, or stored in the hash table. Only allocated, cluster-aligned blocks are read, hashed, and looked up:
- **Miss**: Insert `(hash, FileId128, offset)` into the table.
- **Hit**: Forward `(newFileId, newOffset, existingFileId, existingOffset)` to the Duplicate Resolver.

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
| `FSCTL_ENUM_USN_DATA` | Enumerate all file references on the volume (initial crawl). Input: `MFT_ENUM_DATA_V1`. Returns `USN_RECORD` entries with file reference numbers. |
| `FSCTL_QUERY_USN_JOURNAL` | Query the journal state: current journal ID, first/next USN, max size. Used to detect journal deletion/recreation and determine the starting read position. |
| `FSCTL_READ_USN_JOURNAL` | Read USN change records from a given USN forward. Input: `READ_USN_JOURNAL_DATA_V1`. Returns `USN_RECORD_V2` or `USN_RECORD_V3` entries with change reasons and file references. |

### File Identity & Access

| API | Purpose |
|---|---|
| `GetFileInformationByHandleEx(FileIdInfo)` | Returns `FILE_ID_INFO`: `VolumeSerialNumber` (u64) + `FileId` (`FILE_ID_128`, 16 bytes). The 128-bit file ID is unique within the volume and stable across renames. |
| `OpenFileById(hVolumeHint, FILE_ID_DESCRIPTOR)` | Opens a file handle given a 128-bit file ID. The `FILE_ID_DESCRIPTOR` uses `ExtendedFileId` type with the `FILE_ID_128` value. Requires a handle to any file/directory on the same volume as a hint. |

### Block Cloning

| API | Purpose |
|---|---|
| `FSCTL_DUPLICATE_EXTENTS_TO_FILE` | Clone a byte range from a source file to a destination file at the cluster level. Input: `DUPLICATE_EXTENTS_DATA` struct containing `FileHandle` (source), `SourceFileOffset`, `TargetFileOffset`, and `ByteCount`. All offsets and the byte count must be cluster-aligned. |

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
| `VirtualLock` | Pin the hash table in physical RAM to avoid paging. |
| `FlushViewOfFile` | Periodic flush of dirty hash table pages to disk. |

### Binding Strategy: CsWin32

All Win32 API bindings are generated by [CsWin32](https://github.com/microsoft/CsWin32), a source generator that produces type-safe, `SafeHandle`-aware P/Invoke wrappers from Windows SDK metadata. APIs are listed in `NativeMethods.txt` at the project root. CsWin32 generates correct struct layouts, constants, and marshalling automatically — no manual `[StructLayout]` or `[DllImport]` declarations are needed for covered APIs.

For `DeviceIoControl`-based FSCTLs (which require manual input/output buffer management), CsWin32 still provides the `DeviceIoControl` binding and constant definitions (e.g. `FSCTL_DUPLICATE_EXTENTS_TO_FILE`). The IOCTL-specific input/output structs (`DUPLICATE_EXTENTS_DATA`, `MFT_ENUM_DATA_V1`, `READ_USN_JOURNAL_DATA_V1`, etc.) are generated as well where available in the metadata.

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

1. **Insertion**: New entries are inserted at a **random position** within the bucket. The entry at position 127 (tail) is evicted. Entries between the insertion point and the tail shift down by one.
2. **Promotion**: When an entry produces a confirmed dedupe match, it is moved to position 0 (head). This pins "useful" hashes near the front.
3. **Collision**: Multiple entries with the same hash value can coexist in a bucket (up to 128). This handles hash collisions and repeated data patterns.

### Sizing Guidelines

Following the bees heuristic, scaled for 32-byte entries:

| Hash Table Size | Entries | Unique Data Coverage (approx.) |
|---|---|---|
| 128 MB | 4 M | ~16 TB |
| 256 MB | 8 M | ~32 TB |
| 1 GB | 32 M | ~128 TB |

The "coverage" is an estimate — the actual hit rate depends on the duplication distance in the workload, not the total volume size.

---

## Scan Strategy

### Initial Scan

On the first run (no saved state), the scanner uses `FSCTL_ENUM_USN_DATA` to enumerate every file reference on the volume:

```
StartFileReferenceNumber = 0
loop:
    DeviceIoControl(hVolume, FSCTL_ENUM_USN_DATA, &enumData, ..., outBuf, ...)
    for each USN_RECORD in outBuf:
        enqueue (FileId, FileReferenceNumber) for hashing
    StartFileReferenceNumber = *(DWORDLONG*)outBuf  // next cursor
    if bytesReturned == sizeof(DWORDLONG): break    // no more records
```

After the initial scan completes, the current USN journal position and journal ID are saved.

### Incremental Scan

On subsequent runs or after the initial scan loop completes, the scanner reads only new USN journal entries:

```
loop:
    DeviceIoControl(hVolume, FSCTL_READ_USN_JOURNAL, &readData, ..., outBuf, ...)
    for each USN_RECORD in outBuf:
        if record.Reason & DATA_CHANGE_REASONS:
            enqueue (FileId, FileReferenceNumber) for hashing
    readData.StartUsn = nextUsn from output
    if no new records: sleep and poll
```

**Journal ID validation**: Before reading, the scanner calls `FSCTL_QUERY_USN_JOURNAL` to check the journal ID. If it differs from the saved ID (journal was deleted and recreated), a full re-scan is triggered.

### USN Reason Filtering

Only records with data-affecting reasons are processed:

| USN Reason Flag | Included |
|---|---|
| `USN_REASON_DATA_OVERWRITE` | Yes |
| `USN_REASON_DATA_EXTEND` | Yes |
| `USN_REASON_DATA_TRUNCATION` | Yes |
| `USN_REASON_FILE_CREATE` | Yes |
| `USN_REASON_RENAME_NEW_NAME` | No (data unchanged) |
| `USN_REASON_SECURITY_CHANGE` | No |
| `USN_REASON_BASIC_INFO_CHANGE` | No |

---

## Deduplication Pipeline

### Match Extension

When a hash hit is confirmed by content comparison, the resolver extends the match:

```
matchStart = offset
matchEnd   = offset + blockSize

// Extend forward
while (matchEnd < min(file1.Length, file2.Length)):
    read block at matchEnd from both files
    if blocks differ: break
    matchEnd += blockSize

// Extend backward
while (matchStart > 0):
    matchStart -= blockSize
    read block at matchStart from both files
    if blocks differ:
        matchStart += blockSize
        break
```

### Cost/Benefit Filter

Analogous to the bees "50% must-free" threshold. A dedup operation is only issued if:

$$\text{bytes\_freed} \geq \text{overhead\_cost}$$

Where `bytes_freed` is the total length of the matched region and `overhead_cost` accounts for:
- Metadata churn from the block clone operation
- I/O cost of content verification
- Fragmentation introduced by splitting extents

This prevents "nuisance dedup" of small matches within largely-unique regions.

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
2. **Size limit**: `ByteCount` must be < 4 GB. Larger regions are split into multiple operations.
3. **EOF check**: If the target region extends past the destination file's current size, `SetEndOfFile` must be called first.
4. **Integrity Streams**: Both files must have the same Integrity Streams setting; mismatched files are skipped.
5. **Sparse compatibility**: If the source is sparse, the destination must be sparse.

---

## Safety & Data Integrity

### Content Verification (Critical)

**`FSCTL_DUPLICATE_EXTENTS_TO_FILE` does NOT verify that source and destination data match**. Unlike btrfs's `FILE_EXTENT_SAME` ioctl (which atomically compares and deduplicates), the Windows block clone ioctl unconditionally remaps clusters.

ReFSBees **must** compare every byte of both regions before issuing the clone. A hash match alone is insufficient — xxHash64 has a $2^{-64}$ collision probability per block, which becomes non-negligible at scale (billions of blocks).

### Mandatory Byte-Range Locking

To close the TOCTOU gap between content verification and the block clone, ReFSBees must hold **exclusive byte-range locks** on the matched region in both files during the final verify-and-clone sequence. Unlike Unix advisory locks, Windows byte-range locks (`LockFileEx`) are **mandatory** — any `WriteFile` from any process to a locked range will fail with `ERROR_LOCK_VIOLATION`, preventing concurrent writes from racing the dedup.

The locking protocol:

```
1. Open both files (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
2. LockFileEx(EXCLUSIVE | LOCKFILE_FAIL_IMMEDIATELY) on [start, end) in BOTH files
     - If either lock fails: skip this candidate (the file is actively locked
       by another process; the USN journal will present it again next pass)
3. Re-read and memcmp the entire region under lock (final verification)
4. FSCTL_DUPLICATE_EXTENTS_TO_FILE
5. UnlockFileEx both regions
```

**Deadlock avoidance**: Always acquire locks in a canonical order — lower `FILE_ID_128` first (lexicographic comparison), then lower offset first. Combined with `LOCKFILE_FAIL_IMMEDIATELY` (non-blocking), this eliminates deadlocks: if the lock can't be acquired immediately, the operation is simply skipped.

**Lock granularity**: Lock exactly the cluster-aligned region being cloned, not the entire file. This minimizes contention with applications performing I/O to other regions of the same file.

**Applications with permanent locks** (e.g. databases holding byte-range locks): These files will naturally be skipped, which is correct — actively-locked regions are being written to and should not be deduplicated.

### No File Modification

Block cloning does not modify file attributes, timestamps, security descriptors, or visible contents. Files remain independently writable after dedup via copy-on-write.

### Error Handling

- Files deleted or locked between validation and clone: operation fails with a Windows error, logged and skipped.
- Volume full: clone may fail if metadata allocation is needed; logged and retried later.
- Journal overflow: if the USN journal wraps past our saved position, fall back to a full re-scan.

---

## Persistence & Crash Recovery

### Saved State

ReFSBees persists two pieces of state:

1. **Hash table file** (`refsbees-hashtable.dat`) — memory-mapped, periodically flushed. On crash, the hash table may be slightly stale (missing recent inserts), which only means some recent duplicates might be rescanned — no data is lost.

2. **Scan cursor file** (`refsbees-state.json`) — contains:
   - USN Journal ID (to detect journal recreation)
   - Last processed USN
   - Initial scan completion flag
   - Initial scan cursor (if the initial enumeration was interrupted)

### Recovery Behavior

| Scenario | Recovery |
|---|---|
| Clean shutdown | Resume from saved USN position |
| Crash during scanning | Resume from last saved USN; some files may be re-scanned (idempotent) |
| Crash during dedup | No harm — the clone ioctl is atomic. Either it completed or it didn't. |
| Journal ID changed | Full re-scan triggered |
| Hash table file missing | Full re-scan with empty table (all blocks are new) |
| State file missing | Full re-scan triggered |

---

## Platform Constraints

### FSCTL_ENUM_USN_DATA on ReFS

The official documentation for `FSCTL_ENUM_USN_DATA` states "The volume must be NTFS." However, ReFS supports USN journals (confirmed in the [ReFS feature comparison](https://learn.microsoft.com/en-us/windows-server/storage/refs/refs-overview#feature-comparison)). In practice, `FSCTL_ENUM_USN_DATA` works on ReFS volumes since Windows Server 2016, but this should be validated on each target OS version. If unsupported, the fallback is a recursive directory traversal using `FindFirstFile`/`FindNextFile` combined with `GetFileInformationByHandleEx(FileIdInfo)` to collect file IDs.

### FILE_ID_128 Stability

ReFS 128-bit file IDs are stable across renames but may be recycled after deletion. A stored file ID that has been deleted and recycled will open a different file. The content comparison step before cloning prevents this from causing data corruption — the blocks won't match, so the clone will be skipped.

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
  - `OpenFileById` with data read access across all files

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
