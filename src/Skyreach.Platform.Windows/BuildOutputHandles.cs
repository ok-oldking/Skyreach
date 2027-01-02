using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Skyreach.Core.Chat;

namespace Skyreach.Platform.Windows;

/// <summary>Pin every ancestor without delete sharing, opening each component itself, never a reparse target.
/// The file we compare is also the file we dispose of, even if its name could otherwise be replaced.</summary>
internal sealed class BuildOutputHandles : ILandingFiles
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

    public FileStream OpenForUpdate(string path, bool create)
    {
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        if (create && !Directory.Exists(folder)) Create(folder);
        Pin(folder);
        return new FileStream(Open(path, directory: false, delete: create, write: true), FileAccess.ReadWrite);

        void Create(string directory)
        {
            var parent = Path.GetDirectoryName(directory) ?? throw new IOException();
            if (!Directory.Exists(parent)) Create(parent);
            Pin(parent);
            Directory.CreateDirectory(directory);
        }
    }

    public void RemoveNew(FileStream stream) => Remove(stream.SafeFileHandle);

    private static SafeFileHandle Open(string path, bool directory, bool delete, bool write = false)
    {
        const uint read = 0x80000000, modify = 0x40000000, remove = 0x10000, readAttributes = 0x80;
        const uint createNew = 1, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException();
        var access = read | (delete ? remove : 0) | (write ? modify : 0);
        var handle = CreateFileW(@"\\?\" + path, directory ? readAttributes : access,
            directory ? FileShare.ReadWrite : delete ? FileShare.None : FileShare.Read,
            0, write && delete ? createNew : openExisting, openReparsePoint | backupSemantics, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 ||
            (delete || write) && (info.Links != 1 || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly)) != 0))
        {
            handle.Dispose();
            throw new IOException();
        }
        return handle;
    }

    /// <summary>Read-only evidence for a proposed command. Pin the route, reject links, shared
    /// files and active writers, and compare the complete bounded inventory across reviews.
    /// What is older than the folder it is in was moved there, and repositories and keys need the user.</summary>
    internal static string Inspect(string path, bool tree)
    {
        using var held = new BuildOutputHandles();
        var isFile = !File.GetAttributes(path).HasFlag(FileAttributes.Directory);
        held.Pin(isFile ? Path.GetDirectoryName(path)! : path);
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveFormat != "NTFS") throw new IOException();
        var entries = new List<string>();
        var made = long.MinValue;

        void Record(string name, SafeFileHandle handle, bool directory)
        {
            if (!GetFileInformationByHandle(handle, out var info) || !directory && info.Links != 1 ||
                (info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                throw new IOException();
            var creation = (long)info.Creation.dwHighDateTime << 32 | (uint)info.Creation.dwLowDateTime;
            if (creation < made) throw new IOException();
            if (entries.Count == 0) made = creation;
            var identity = $"{info.Volume}:{info.IndexHigh}:{info.IndexLow}:{info.Creation.dwHighDateTime}:{info.Creation.dwLowDateTime}";
            entries.Add(!tree ? identity : $"{name}:{identity}:{info.Attributes}:{info.Write.dwHighDateTime}:{info.Write.dwLowDateTime}:{info.SizeHigh}:{info.SizeLow}");
        }

        void Visit(string directory, int depth)
        {
            if (depth > 48) throw new IOException();
            held.Pin(directory);
            Record(directory, held._directories[directory], true);
            if (!tree) return;
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                if (entries.Count >= 16384 || TemporaryBuilds.IsProtected(Path.GetFileName(child))) throw new IOException();
                if (File.GetAttributes(child).HasFlag(FileAttributes.Directory)) Visit(child, depth + 1);
                else RecordFile(child);
            }
        }

        void RecordFile(string name)
        {
            using var file = held.Read(name);
            Record(name, file.SafeFileHandle, false);
        }

        if (isFile) RecordFile(path);
        else Visit(path, 0);
        return string.Join('\n', entries.Order(StringComparer.Ordinal));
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
