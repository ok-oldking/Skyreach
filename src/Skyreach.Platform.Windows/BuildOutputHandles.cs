using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Skyreach.Platform.Windows;

/// <summary>Pin every ancestor without delete sharing, opening each component itself, never a reparse target.
/// The file we compare is also the file we dispose of, even if its name could otherwise be replaced.</summary>
internal sealed class BuildOutputHandles : IDisposable
{
    private readonly Dictionary<string, SafeFileHandle> _directories = new(StringComparer.Ordinal);

    public void Pin(string directory)
    {
        if (_directories.ContainsKey(directory)) return;
        var root = Path.GetPathRoot(directory);
        if (root is not { Length: 3 } || !Path.IsPathFullyQualified(directory) || Path.GetFullPath(directory) != directory ||
            new DriveInfo(root).DriveType != DriveType.Fixed) throw new IOException();
        if (directory == root) return;
        Pin(Path.GetDirectoryName(directory)!);
        _directories.Add(directory, Open(directory, directory: true, delete: false));
    }

    public FileStream Read(string path, bool forDeletion = false)
    {
        Pin(Path.GetDirectoryName(path)!);
        return new FileStream(Open(path, directory: false, delete: forDeletion), FileAccess.Read);
    }

    private static SafeFileHandle Open(string path, bool directory, bool delete)
    {
        const uint read = 0x80000000, remove = 0x10000, readAttributes = 0x80;
        const uint openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException();
        var handle = CreateFileW(@"\\?\" + path, directory ? readAttributes : delete ? read | remove : read,
            directory ? FileShare.ReadWrite : delete ? FileShare.None : FileShare.Read,
            0, openExisting, openReparsePoint | backupSemantics, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 ||
            delete && (info.Links != 1 || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly)) != 0))
        {
            handle.Dispose();
            throw new IOException();
        }
        return handle;
    }

    public static void Remove(SafeFileHandle file)
    {
        const int fileDispositionInfo = 4;
        int delete = 1;
        if (!SetFileInformationByHandle(file, fileDispositionInfo, ref delete, sizeof(int))) throw new IOException();
    }

    public void Dispose()
    {
        foreach (var handle in _directories.Values) handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int value, uint size);
}
