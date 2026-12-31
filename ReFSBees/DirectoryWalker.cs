using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>
/// Finds every file on the volume by walking the directory tree by file ID.
/// (ReFS does not implement FSCTL_ENUM_USN_DATA.) The walk can be saved and resumed between batches.
/// </summary>
public sealed class DirectoryWalker
{
    private readonly IVolumeHandle _volume;
    private readonly Stack<FILE_ID_128> _pending;
    private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(64 * 1024, pinned: true);

    /// <param name="pending">Result of <see cref="SavePending"/> to resume from, or null to start at the root.</param>
    public DirectoryWalker(IVolumeHandle volume, List<string>? pending = null)
    {
        _volume = volume;
        if (pending is null)
        {
            using var root = OpenRoot(volume);
            _pending = new Stack<FILE_ID_128>([FileHelper.GetFileId(root)]);
        }
        else
        {
            _pending = new Stack<FILE_ID_128>(pending.Select(FILE_ID_128.Parse));
        }
    }

    public bool IsComplete => _pending.Count == 0;

    /// <summary>The directories left to visit, bottom of the stack first.</summary>
    public List<string> SavePending() => _pending.Reverse().Select(static id => id.ToString()).ToList();

    /// <summary>
    /// Visit directories until at least <paramref name="minCount"/> files are found or none are left.
    /// </summary>
    public HashSet<FILE_ID_128> NextBatch(int minCount)
    {
        var files = new HashSet<FILE_ID_128>(); // hard links can list a file more than once
        while (files.Count < minCount && _pending.TryPop(out var directory))
            Visit(directory, files);
        return files;
    }

    private unsafe void Visit(FILE_ID_128 directory, HashSet<FILE_ID_128> files)
    {
        using var handle = FileHelper.OpenById(_volume.Handle, directory);
        if (handle is null)
            return; // deleted meanwhile, or inaccessible

        fixed (byte* buffer = _buffer)
        {
            while (GetFileInformationByHandleEx(
                       (HANDLE)handle.DangerousGetHandle(), FILE_INFO_BY_HANDLE_CLASS.FileIdExtdDirectoryInfo,
                       buffer, (uint)_buffer.Length))
            {
                for (var position = buffer; ;)
                {
                    var entry = (FILE_ID_EXTD_DIR_INFO*)position;
                    Add(entry->FileId, (FileAttributes)entry->FileAttributes, NameOf(entry), files);
                    if (entry->NextEntryOffset == 0)
                        break;
                    position += entry->NextEntryOffset;
                }
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != (int)WIN32_ERROR.ERROR_NO_MORE_FILES)
                Console.Error.WriteLine($"Cannot list directory {directory}: {new Win32Exception(error).Message}");
        }
    }

    private static unsafe ReadOnlySpan<char> NameOf(FILE_ID_EXTD_DIR_INFO* entry)
        => new(Unsafe.AsPointer(ref entry->FileName), (int)(entry->FileNameLength / sizeof(char)));

    private void Add(FILE_ID_128 id, FileAttributes attributes, ReadOnlySpan<char> name, HashSet<FILE_ID_128> files)
    {
        if ((attributes & (BlockHasher.SkippedAttributes & ~FileAttributes.Directory)) != 0)
            return;

        if ((attributes & FileAttributes.Directory) == 0)
            files.Add(id);
        else if (name is not ("." or "..") && id != _volume.StateDirectoryId)
            _pending.Push(id);
    }

    private static SafeFileHandle OpenRoot(IVolumeHandle volume) => VolumeHandle.OpenDirectory(volume.RootPath);
}
