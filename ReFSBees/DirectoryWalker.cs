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

    /// <summary>A walker with nothing to do yet.</summary>
    public static DirectoryWalker Idle(IVolumeHandle volume) => new(volume, []);

    public bool IsComplete => _pending.Count == 0;

    /// <summary>The directories left to visit, bottom of the stack first.</summary>
    public List<string> SavePending() => _pending.Reverse().Select(static id => id.ToString()).ToList();

    /// <summary>Also visit this directory and everything below, even if that has been done before.</summary>
    public void Add(FILE_ID_128 directory) => _pending.Push(directory);

    /// <summary>
    /// Visit directories until at least <paramref name="minCount"/> files are found or none are left.
    /// </summary>
    /// <param name="failed">Receives the directories that could not be listed.</param>
    public HashSet<FILE_ID_128> NextBatch(int minCount, List<FILE_ID_128> failed)
    {
        var files = new HashSet<FILE_ID_128>(); // hard links can list a file more than once
        while (files.Count < minCount && _pending.TryPop(out var directory))
        {
            if (!Visit(directory, files))
                failed.Add(directory);
        }
        return files;
    }

    /// <summary>
    /// Add the files in a directory to <paramref name="files"/>, and its subdirectories to those left to visit.
    /// Returns false if it could not be listed (completely). It is no error if it does not exist anymore.
    /// </summary>
    public unsafe bool Visit(FILE_ID_128 directory, HashSet<FILE_ID_128> files)
    {
        using var handle = FileHelper.OpenById(_volume.Handle, directory, out var openError);
        if (handle is null)
            return Check(openError);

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

            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            return Check(error == WIN32_ERROR.ERROR_NO_MORE_FILES ? WIN32_ERROR.ERROR_SUCCESS : error);
        }

        bool Check(WIN32_ERROR error)
        {
            if (error != WIN32_ERROR.ERROR_SUCCESS)
                Console.Error.WriteLine($"Cannot list directory {directory}: {new Win32Exception((int)error).Message}");
            return error == WIN32_ERROR.ERROR_SUCCESS;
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
