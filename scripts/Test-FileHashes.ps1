<#
.SYNOPSIS
Hashes every file below a directory, or checks the files against hashes taken earlier.

.DESCRIPTION
An independent check that deduplication did not change any data: save the hashes before running ReFSBees, and compare
afterwards. Files are read from disk, not from the cache.

Files whose size or modification time differ have been written to by someone, and are only counted. ReFSBees never
changes either, so a file that has other content but the same size and time is reported as CHANGED CONTENT.
(Programs that write through memory-mapped files or reset the time, such as virtual machines, can cause this, too.)

Exit codes: 0 if no content changed, 1 if any did, 2 if nothing is wrong so far, but some files could not be checked.
Run as administrator to be able to read all files.

.EXAMPLE
.\Test-FileHashes.ps1 -Path L:\ -Manifest C:\hashes\L.tsv
ReFSBees.exe --volume L: --once
.\Test-FileHashes.ps1 -Path L:\ -Manifest C:\hashes\L.tsv -Compare
#>
param(
    [Parameter(Mandatory)] [string] $Path,
    # Tab-separated file with the hashes. Keep it on another drive.
    [Parameter(Mandatory)] [string] $Manifest,
    # Check against the manifest instead of creating it.
    [switch] $Compare,
    # Overwrite an existing manifest.
    [switch] $Force
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath $Path).ProviderPath.TrimEnd('\')
$prefix = if ($root.StartsWith('\\')) { $root } else { "\\?\$root" } # allows long paths
$Manifest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Manifest)

$notRead = '-' # instead of the hash
$unsaved = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$known = $null
if ($Compare) {
    $known = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($line in [IO.File]::ReadLines($Manifest)) {
        $separator = $line.IndexOf("`t")
        $name = $line.Substring(0, $separator)
        if ($line.EndsWith("`t$notRead")) { [void] $unsaved.Add($name) }
        else { $known[$name] = $line.Substring($separator + 1) }
    }
}
elseif ((Test-Path -LiteralPath $Manifest) -and !$Force) {
    throw "$Manifest exists already. Use -Compare to check against it, or -Force to replace it."
}

# Reading past the cache needs a buffer that is aligned to the sector size.
$bufferSize = 4MB
$alignment = 64KB
$buffer = [byte[]]::new($bufferSize + $alignment)
$pin = [Runtime.InteropServices.GCHandle]::Alloc($buffer, 'Pinned')
$start = [int](($alignment - $pin.AddrOfPinnedObject().ToInt64() % $alignment) % $alignment)
$unbuffered = [IO.FileOptions] 0x20000000

function Get-Hash([string] $file) {
    # SHA256.Create() is slow in Windows PowerShell.
    $sha = if ($PSVersionTable.PSEdition -eq 'Core') { [Security.Cryptography.SHA256]::Create() } else { [Security.Cryptography.SHA256Cng]::new() }
    $stream = $null
    try {
        $stream = [IO.FileStream]::new(
            $file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare] 'ReadWrite, Delete', 1, $unbuffered)
        while (($read = $stream.Read($buffer, $start, $bufferSize)) -gt 0) {
            [void] $sha.TransformBlock($buffer, $start, $read, $null, 0)
            $script:bytes += $read
            Show-Progress
        }
        [void] $sha.TransformFinalBlock($buffer, 0, 0)
        return [BitConverter]::ToString($sha.Hash).Replace('-', '')
    }
    finally {
        if ($stream) { $stream.Dispose() }
        $sha.Dispose()
    }
}

function Get-Reason($failure) {
    $exception = $failure.Exception
    while ($exception.InnerException) { $exception = $exception.InnerException }
    return $exception.Message
}

function Show-Progress {
    if ($script:watch.ElapsedMilliseconds -lt $script:nextProgress) { return }
    $script:nextProgress = $script:watch.ElapsedMilliseconds + 1000
    Write-Progress -Activity "Hashing $root" -Status ('{0} files, {1:N1} GB' -f $script:files, ($script:bytes / 1GB))
}

$watch = [Diagnostics.Stopwatch]::StartNew()
$nextProgress = 1000
$files = $bytes = $same = $modified = $added = 0
$changed = [Collections.Generic.List[string]]::new()
$unreadable = [Collections.Generic.List[string]]::new()
$writer = $null

try {
    if (!$Compare) {
        [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Manifest))
        $writer = [IO.StreamWriter]::new("$Manifest.tmp", $false)
    }

    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push("$prefix\")
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        try { $entries = [IO.DirectoryInfo]::new($directory).GetFileSystemInfos() }
        catch {
            $name = $directory.Substring($prefix.Length)
            $unreadable.Add("${name}: $(Get-Reason $_)")
            if ($writer) { $writer.WriteLine("$name`t0`t0`t$notRead") }
            continue
        }

        foreach ($entry in $entries) {
            # Links lead elsewhere, and reading cloud files would download them.
            if ($entry.Attributes -band [IO.FileAttributes] 'ReparsePoint, Offline') { continue }
            $name = $entry.FullName.Substring($prefix.Length)
            if ($entry.Attributes -band [IO.FileAttributes]::Directory) {
                if ($name -notin '\.refsbees', '\System Volume Information') { $pending.Push($entry.FullName) }
                continue
            }

            $files++
            $stamp = "$($entry.Length)`t$($entry.LastWriteTimeUtc.Ticks)"
            $expected = $null
            if ($Compare) {
                if ($unsaved.Contains($name)) { continue }
                if (!$known.TryGetValue($name, [ref] $expected)) {
                    $added++
                    continue
                }
                [void] $known.Remove($name)
                if (!$expected.StartsWith("$stamp`t")) {
                    $modified++
                    continue
                }
            }

            try { $hash = Get-Hash $entry.FullName }
            catch {
                $unreadable.Add("${name}: $(Get-Reason $_)")
                if ($writer) { $writer.WriteLine("$name`t$stamp`t$notRead") }
                continue
            }

            if (!$Compare) { $writer.WriteLine("$name`t$stamp`t$hash") }
            elseif ($expected -ceq "$stamp`t$hash") { $same++ }
            else {
                # It may have been written to since the directory was listed.
                $entry.Refresh()
                if ($entry.Exists -and "$($entry.Length)`t$($entry.LastWriteTimeUtc.Ticks)" -ceq $stamp) { $changed.Add($name) }
                else { $modified++ }
            }
        }
        Show-Progress
    }

    if ($writer) {
        $writer.Dispose()
        $writer = $null
        Move-Item -LiteralPath "$Manifest.tmp" -Destination $Manifest -Force
    }
}
finally {
    if ($writer) { $writer.Dispose() }
    $pin.Free()
    Write-Progress -Activity "Hashing $root" -Completed
}

foreach ($name in $unreadable) { Write-Warning "Cannot read $root$name" }
foreach ($name in $unsaved) { Write-Warning "Not checked, as it could not be read when the hashes were saved: $root$name" }
if ($Compare) {
    foreach ($name in $changed) { Write-Host "CHANGED CONTENT: $root$name" -ForegroundColor Red }
    $unchecked = $unreadable.Count + $unsaved.Count
    Write-Host ("$same files are unchanged, $($changed.Count) have CHANGED CONTENT but the same size and time, " +
        "$modified were modified, $added are new, $($known.Count) are gone or could not be read, " +
        "$unchecked files or directories could not be checked")
    if ($changed.Count -gt 0) { exit 1 }
    if ($unchecked -gt 0) { exit 2 }
    exit 0
}
else {
    Write-Host ("Saved the hashes of $($files - $unreadable.Count) files ({0:N1} GB) to $Manifest; $($unreadable.Count) files or directories could not be read" -f ($bytes / 1GB))
}
if ($unreadable.Count -gt 0) { exit 2 }
exit 0
