# ReFSBees — Project Context

## What This Is

ReFSBees is a best-effort block-level deduplication daemon for ReFS on Windows, adapted from [Zygo/bees](https://github.com/Zygo/bees) (btrfs deduplication agent). It scans a ReFS volume for duplicate data blocks and eliminates them using ReFS block cloning (`FSCTL_DUPLICATE_EXTENTS_TO_FILE`), reclaiming disk space transparently via copy-on-write.

## Tech Stack

- **Language**: C# on .NET 11.0
- **Target OS**: Windows (Server 2016+ or Windows 10/11 with ReFS)
- **Filesystem**: ReFS only (block cloning is ReFS-exclusive)
- **Build**: `dotnet build` / `dotnet run`

## Architecture Overview

The daemon has a pipeline of logical stages:

1. **Scanners** — discovers files to process. `DirectoryWalker` walks the directory tree by file ID for the initial crawl (ReFS does not implement `FSCTL_ENUM_USN_DATA`); `UsnScanner` reads `FSCTL_READ_USN_JOURNAL` for changes, also during the crawl.
2. **Block Hasher** — opens files via `OpenFileById`, reads cluster-aligned blocks, hashes with xxHash64, and looks up/inserts into the hash table.
3. **Duplicate Resolver** — on hash table hits, performs byte-for-byte content comparison (mandatory since `FSCTL_DUPLICATE_EXTENTS_TO_FILE` does NOT verify content), then extends matches forward/backward.
4. **Dedup Agent** — issues `DeviceIoControl(FSCTL_DUPLICATE_EXTENTS_TO_FILE)` for verified matches.
5. **Hash Table** — fixed-size, memory-mapped file with LRU buckets. 32-byte entries: `xxHash64 (8B) + FILE_ID_128 (16B) + Offset (8B)`, 128 entries per 4 KB bucket.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for full details.

## Key Windows APIs

| API | Usage |
|---|---|
| `GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)` | Initial volume enumeration (list directories with 128-bit file IDs) |
| `FSCTL_CREATE_USN_JOURNAL` | ReFS volumes have no journal by default |
| `FSCTL_GET_RETRIEVAL_POINTERS` | Detect regions that already share clusters |
| `FSCTL_QUERY_USN_JOURNAL` / `FSCTL_READ_USN_JOURNAL` | Incremental change detection via USN Change Journal |
| `GetFileInformationByHandleEx(FileIdInfo)` | Get 128-bit file ID (`FILE_ID_128`) |
| `OpenFileById` | Open file handle from 128-bit file ID (`ExtendedFileIdType`; ReFS rejects `FileIdType`) |
| `FSCTL_DUPLICATE_EXTENTS_TO_FILE` | ReFS block cloning (the actual dedup operation) |
| `FSCTL_QUERY_ALLOCATED_RANGES` | Query which byte ranges are allocated vs. sparse holes |
| `FSCTL_SET_SPARSE` / `FSCTL_SET_ZERO_DATA` | Reconcile sparse layouts before block cloning |

All of these are native Win32 APIs. Use [CsWin32](https://github.com/microsoft/CsWin32) to generate type-safe P/Invoke bindings.

## Critical Constraints

- **Content verification is mandatory** — `FSCTL_DUPLICATE_EXTENTS_TO_FILE` blindly remaps clusters. Always `memcmp` before cloning, with both files opened as `ExclusiveFile`: without `FILE_SHARE_WRITE`, and with an oplock so that others wait instead of failing. Byte-range locks are not enough: writes through mapped views ignore them.
- **Cluster alignment** — all block clone offsets/lengths must be multiples of the ReFS cluster size (4 KB or 64 KB).
- **4 GB limit** per block clone operation.
- **Same volume** — source and destination must be on the same ReFS volume.
- **Integrity Streams** — both files must have matching Integrity Streams settings.
- **Sparse files** — if source is sparse, destination must also be sparse.
- **Partial last cluster** — cloning it succeeds but allocates a private copy, so never do it.
- **Reference limit** — about 8175 references per cluster, then `ERROR_BLOCK_TOO_MANY_REFERENCES`.
- **Admin privileges required** for volume handle access, USN journal, and block cloning.

## Differences from Original bees

| Aspect | bees | ReFSBees |
|---|---|---|
| Hash | CRC64 | xxHash64 |
| Change tracking | btrfs `min_transid` / `TREE_SEARCH_V2` | USN Change Journal |
| Initial scan | btrfs extent tree | Directory tree walk by file ID |
| File identity | Physical block address → `LOGICAL_INO` | `FILE_ID_128` → `OpenFileById` |
| Dedup ioctl | `FILE_EXTENT_SAME` (content-verified) | `FSCTL_DUPLICATE_EXTENTS_TO_FILE` (no verification) |
| Hash table entry | 16 bytes (hash + phys addr) | 32 bytes (hash + FileId128 + offset) |
| Partial extent rewrite | Required (btrfs extents are all-or-nothing) | Not needed (ReFS COW is per-cluster) |

## Code Conventions

- Use [CsWin32](https://github.com/microsoft/CsWin32) for all Win32/DeviceIoControl bindings. List needed APIs in `NativeMethods.txt` and let the source generator produce type-safe wrappers. Only hand-write P/Invoke for APIs not covered by CsWin32's metadata.
- Prefer `SafeFileHandle` and `using` patterns for all file handles.
- Hash table operations must be thread-safe (per-bucket locking or lock-free).

## Persistence

- `refsbees-hashtable.dat` — memory-mapped hash table, periodically flushed
- `refsbees-state.json` — scan cursor: USN journal ID, last USN, queued files and their offsets, directories the scan has yet to visit, files to retry
