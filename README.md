# ReFSBees

<img src="assets/app.png" width="96" align="right" alt="ReFSBees icon">

**Best-Effort Extent-Same for ReFS** — a block-level userspace deduplication agent for the Windows Resilient File System (ReFS).

ReFSBees is a port/adaptation of [Zygo/bees](https://github.com/Zygo/bees) (Best-Effort Extent-Same), re-targeted from btrfs on Linux to ReFS on Windows. It runs as a continuous background daemon that scans a ReFS volume for duplicate data blocks and eliminates them using ReFS block cloning, reclaiming disk space without affecting file contents or semantics.

## How It Works

1. **Initial crawl** — On first run, ReFSBees finds every file on the volume by walking the directory tree by file ID. An interrupted crawl resumes where it stopped. (ReFS does not implement `FSCTL_ENUM_USN_DATA`.)

2. **Incremental updates** — During and after the initial crawl, ReFSBees monitors the USN Change Journal (`FSCTL_QUERY_USN_JOURNAL` / `FSCTL_READ_USN_JOURNAL`) to discover only files that have been created or modified since the last scan position. Files are processed once they are closed. If the volume has no journal, ReFSBees creates one (64 MB).

3. **Block hashing** — Each file's data is read in blocks (as large as the volume's clusters, 4 KB or 64 KB, unless `--block-size` is used) and hashed with **xxHash64**. Hash→(FileId, Offset) pairs are inserted into a fixed-size, memory-mapped hash table.

4. **Duplicate detection** — When a newly hashed block matches an existing hash table entry, ReFSBees reads the candidate blocks from both files and performs a **byte-for-byte comparison** to confirm the match (since `FSCTL_DUPLICATE_EXTENTS_TO_FILE` does not verify content like btrfs `FILE_EXTENT_SAME`). Confirmed matches are extended forward and backward to find the longest contiguous run of duplicate data.

5. **Deduplication** — Verified duplicate regions are deduplicated via `DeviceIoControl(hFile, FSCTL_DUPLICATE_EXTENTS_TO_FILE, ...)`, which remaps the logical clusters so both files share the same physical storage. ReFS then uses copy-on-write to maintain isolation if either file is later modified.

6. **File resolution** — Because Windows/ReFS does not expose a `LOGICAL_INO`-style ioctl to resolve physical block addresses back to files, the hash table stores 128-bit file IDs (obtained via `GetFileInformationByHandleEx` with `FileIdInfo`). File handles are re-acquired on demand using `OpenFileById`.

## Key Differences from Original bees

| Aspect | bees (btrfs/Linux) | ReFSBees (ReFS/Windows) |
|---|---|---|
| Filesystem | btrfs | ReFS |
| Hash algorithm | CRC64 | xxHash64 |
| Scan mechanism | `TREE_SEARCH_V2` with `min_transid` | USN Change Journal |
| Initial enumeration | btrfs extent tree walk | Directory tree walk by file ID |
| Hash table value | Physical block address | `FILE_ID_128` + logical offset |
| Reverse mapping | `LOGICAL_INO` ioctl | `OpenFileById` via stored file ID |
| Dedupe ioctl | `FILE_EXTENT_SAME` (content-verified) | `FSCTL_DUPLICATE_EXTENTS_TO_FILE` (requires explicit verification) |
| Block alignment | 4 KB (btrfs block size) | 4 KB or 64 KB (ReFS cluster size) |

## Requirements

- **OS**: Windows Server 2016+ or Windows 10/11 with ReFS support
- **Filesystem**: ReFS-formatted volume (4 KB or 64 KB cluster size)
- **Runtime**: .NET 11.0+ (not needed for the self-contained release MSI)
- **Privileges**: Administrator / elevated process (required for USN journal access and block cloning)

## Building

```powershell
dotnet build
```

The tests create and format a temporary VHDX and must be run as administrator, preferably in a virtual machine:

```powershell
dotnet run --project ReFSBees.Test
```

A soak test changes files at random while ReFSBees runs, is killed and restarted, and compares them with what they should contain. It **deletes** `\soak` and `\.refsbees` on the ReFS volume and the work directory, which must be on another volume, first. Publish both projects next to each other, then:

```powershell
ReFSBees.Test.exe soak R: C:\work 600    # for 600 seconds
ReFSBees.Test.exe power R: C:\work 600   # cut the power while this runs, then:
ReFSBees.Test.exe check R: C:\work
```

## Usage

```powershell
# Run with administrator privileges
ReFSBees.exe --volume R: --hash-table-size 1GB

# See what would be deduplicated, without changing anything
ReFSBees.exe --volume R: --dry-run --log clones.tsv

# Scan once and exit, e.g. from a scheduled task
ReFSBees.exe --volume R: --once
```

### Running as a service

A service starts with Windows, runs while nobody is logged on, and has up to 5 minutes to save its work when Windows shuts down. There is one for each volume (the [configurator](#configurator) does the same from a window):

```powershell
dotnet publish ReFSBees -c Release -r win-x64 --self-contained -o "C:\Program Files\ReFSBees"
& "C:\Program Files\ReFSBees\ReFSBees.exe" --install-service --volume R: --hash-table-size 1GB
& "C:\Program Files\ReFSBees\ReFSBees.exe" --uninstall-service --volume R:
# Remove the services for every volume
& "C:\Program Files\ReFSBees\ReFSBees.exe" --uninstall-all-services
```

All options work except `--once` and `--dry-run`. To change them or to update ReFSBees, uninstall the service, and install it again; it continues where it was.

The service has full access to the computer, so it can only be installed from a directory that other users than administrators cannot change, such as one in `C:\Program Files`.

- **Output** goes to `C:\ProgramData\ReFSBees\ReFSBees-R.log`, and problems also to the Windows event log (Application, source ReFSBees).
- **External drives** can be unplugged. The service tries again every minute until the volume is back.
- **If `--verify` finds that data has changed**, the service stops with an error, and is not restarted until you or Windows start it again.

### Configurator

`ReFSBees.Configurator.exe` is a WinUI 3 app that manages the services from a window. The installer puts it in the Start Menu, next to `ReFSBees.exe`; it needs administrator rights, because the services do.

- Lists the ReFS volumes on the computer and the state of each service.
- Shows cumulative space saved and clone count from the volume's saved state, plus scan progress (queued files, folders to visit, retries, and the last progress summary from the service log). Updates every two seconds.
- Lets you choose the options from the table above, shows the exact command line, and installs, changes, starts, stops and removes the service. **Apply & restart** stops the service and installs it again with the new options; the hash table and scan position are kept.
- Shows the last lines of the service log and opens it.

The settings are stored in the service's command line, so the configurator reads them back from there.

### Installer and releases

The MSI installs `ReFSBees.exe` (Native AOT, a single file, no .NET runtime needed) and the configurator (also Native AOT, with the Windows App SDK included) into `C:\Program Files\ReFSBees`, with a Start Menu shortcut. It does not enable deduplication on any volume. Uninstalling the MSI stops and removes all ReFSBees services first, keeping their hash tables and scan positions. Upgrades also remove the services, so install them again in the configurator after upgrading.

To build the MSI locally, run from an elevated prompt in the repository:

```powershell
.\scripts\Build-Installer.ps1 -Version 1.0.0
```

This publishes both projects with Native AOT and builds `installer\bin\x64\Release\ReFSBees-1.0.0-x64.msi` with WiX. Pushing a tag like `v1.0.0` runs `.github/workflows/release.yml`, which does the same and attaches the MSI to a GitHub release. The binaries are not code-signed.

### Checking that nothing was changed

`scripts\Test-FileHashes.ps1` is an independent check. It saves a hash of every file before, and compares afterwards:

```powershell
.\scripts\Test-FileHashes.ps1 -Path R:\ -Manifest C:\hashes\R.tsv
ReFSBees.exe --volume R: --once
.\scripts\Test-FileHashes.ps1 -Path R:\ -Manifest C:\hashes\R.tsv -Compare
```

Files with a new size or modification time are only counted, as they were changed by other programs.

### Large volumes and hard drives

```powershell
ReFSBees.exe --volume R: --block-size 64KB --hash-table-size 4GB --state-directory C:\ReFSBees
```

The hash table is accessed in random order, so it should fit into memory and be on an SSD. Larger blocks make do with a smaller one: with `--block-size 64KB`, 4 GB are enough for 8 TB of unique data. In return, duplicates that do not include a whole block at a multiple of the block size in both files are missed. Whole files are still found, whatever their size.

## Configuration

| Option | Description | Default |
|---|---|---|
| `--volume` | ReFS volume drive letter or mount point | *(required)* |
| `--hash-table-size` | Size of the hash table. Changing it starts a full scan | `1GB` |
| `--min-dedup-size` | Skip matches that free less than this, unless they cover a whole file | `16KB` |
| `--block-size` | Size of the blocks that are looked up, a power of two from the cluster size to 1 MB. Larger ones need a smaller hash table, but find less. Changing it starts a full scan | Cluster size |
| `--state-directory` | Keep the hash table and scan position in this directory, in a subdirectory for the volume | `.refsbees` on the volume |
| `--workers` | Number of worker threads | 1 on hard drives, else CPU count |
| `--once` | Exit after the volume is scanned and the journal is drained | Off |
| `--rescan-days` | Scan the whole volume again after this many days, to find what was missed; `0` for never | `30` |
| `--verify` | Read deduplicated data back from disk, and stop with exit code 3 if it changed. Slower | Off |
| `--dry-run` | Scan once and estimate what would be deduplicated, but change nothing on the volume. Overlapping matches may be counted twice | Off |
| `--log` | Append every change to this tab-separated file. It is never truncated or rotated | Off |

The hash table needs 32 bytes per unique block to remember everything: 1 GB is enough for 128 GB of unique data with 4 KB blocks, or 2 TB with 64 KB blocks. A smaller table works, but misses some duplicates; ReFSBees suggests a size after the scan if it was too small.

The hash table and scan position are stored in `.refsbees` on the volume, unless `--state-directory` is used. Delete that directory to start over. It is not deleted when you switch to `--state-directory`.

Progress is saved every minute or so, even within large files. Stop ReFSBees with Ctrl+C at any time, and it continues there. Closing its window, logging off and shutting down Windows stop it cleanly, too. Windows only allows a few seconds for that, though, so with a large hash table on a slow drive, it may have to repeat what it did since progress was last saved. A [service](#running-as-a-service) has more time. Do not kill it in Task Manager if you can avoid it: until Windows has closed the files it was using, which can take a few seconds on a busy drive, other programs may be refused access to them.

## Constraints & Limitations

- **ReFS only** — Block cloning (`FSCTL_DUPLICATE_EXTENTS_TO_FILE`) is only available on ReFS.
- **Cluster alignment** — Deduplicated regions must start and end on cluster boundaries.
- **4 GB region limit** — A single block clone operation cannot exceed 4 GB.
- **Same volume** — Source and destination files must reside on the same ReFS volume.
- **Integrity Streams** — Only files with the same Integrity Streams setting are deduplicated against each other.
- **Sparse files** — If the source file is sparse, the destination is made sparse as well.
- **Not a substitute for backups** — Deduplicated files share one copy on disk. If it goes bad, all of them do.
- **Files in use** — Files that are open for writing (or mapped writable) are skipped until they are closed. Programs that open a file for writing while it is being deduplicated wait until ReFSBees lets go of it, usually a few milliseconds, but occasionally seconds when the disk is busy or a virus scanner is active.
- **Last cluster** — ReFS never shares a partly used last cluster, so files smaller than a cluster are not deduplicated.
- **Reference limit** — ReFS allows about 8175 references per cluster. Further duplicates share a new copy.
- **Main data stream only** — Alternate data streams, encrypted files, reparse points and offline files are skipped.
- **No content verification by kernel** — Unlike btrfs `FILE_EXTENT_SAME`, the block clone ioctl does not verify data matches. ReFSBees must compare block contents in userspace before issuing the clone.

## License

MIT — see [LICENSE](LICENSE).

## Acknowledgments

Based on the design and algorithms of [bees](https://github.com/Zygo/bees) by Zygo Blaxell, licensed under GPL-3.0.
