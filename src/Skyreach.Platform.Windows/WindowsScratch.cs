using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Skyreach.Core.Chat;

namespace Skyreach.Platform.Windows;

/// <summary>Only a successful FILE_CREATE mints a lease. Keep the original objects alive so
/// an NTFS file ID cannot be recycled between allocation and release.</summary>
internal sealed class WindowsScratch : IScratchDirectory
{
    public string DirectoryPath { get; }
    private readonly List<SafeFileHandle> _original = [];
    private readonly string[] _parts;
    private readonly string _root;
    private readonly SecurityIdentifier _user;
    private readonly SecurityIdentifier? _defaultOwner;

    internal static IScratchDirectory Create(string project, ScratchScope scope) =>
        new WindowsScratch(project, scope, Path.GetTempPath(), Guid.NewGuid());

    internal WindowsScratch(string project, ScratchScope scope, string temp, Guid nonce)
    {
        var parent = Path.TrimEndingDirectorySeparator(scope switch
        {
            ScratchScope.Temp => temp,
            ScratchScope.ProjectCache => project,
            _ => throw new ArgumentException(nameof(scope))
        });
        if (!Path.IsPathFullyQualified(parent) || Path.GetFullPath(parent) != parent ||
            Path.GetPathRoot(parent) is not { Length: 3 } root || parent == root ||
            new DriveInfo(root) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" }) throw new IOException();
        _root = root;
        using var user = WindowsIdentity.GetCurrent();
        _user = user.User ?? throw new IOException();
        _defaultOwner = user.Owner;
        if (scope == ScratchScope.ProjectCache) parent = Path.Combine(parent, ".cache");
        DirectoryPath = Path.Combine(parent, "skyreach-" + nonce.ToString("N"));
        _parts = DirectoryPath[root.Length..].Split('\\');
        try
        {
            _original.Add(Volume());
            Inspect(_original[0], true);
            for (int i = 0; i < _parts.Length; i++)
            {
                bool leaf = i == _parts.Length - 1;
                bool cache = scope == ScratchScope.ProjectCache && i == _parts.Length - 2;
                var handle = Open(_original[^1], _parts[i], true, leaf ? Attributes | ReadControl : Attributes, FileShare.ReadWrite | FileShare.Delete,
                    leaf ? CreateNew : cache ? OpenOrCreate : OpenExisting, leaf ? PrivateAccess() : null);
                _original.Add(handle);
                Inspect(handle, directory: true, disposable: leaf);
                if (leaf) CheckPrivate(handle, root: true);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private byte[] PrivateAccess()
    {
        var descriptor = new RawSecurityDescriptor($"O:{_user.Value}D:PAI(A;OICI;FA;;;{_user.Value})");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    // An object moved in from a shared location can retain its old permissions. Require
    // the private ACL on the root and its inherited grant on every disposable child.
    private void CheckPrivate(SafeFileHandle handle, bool root)
    {
        const uint fileObject = 1, ownerAndDacl = 1 | 4;
        if (GetSecurityInfo(handle, fileObject, ownerAndDacl, out _, 0, out _, 0, out var descriptor) != 0) throw new IOException();
        RawSecurityDescriptor security;
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            security = new RawSecurityDescriptor(bytes, 0);
        }
        finally { LocalFree(descriptor); }
        if (security.Owner != _user && (root || security.Owner != _defaultOwner)) throw new IOException("Unexpected owner.");
        if (security.DiscretionaryAcl is not { Count: 1 } acl || acl[0] is not CommonAce grant)
            throw new IOException("Unexpected scratch ACL.");
        if (grant.AceType != AceType.AccessAllowed || grant.AccessMask != 0x1f01ff || grant.SecurityIdentifier != _user)
            throw new IOException($"Unexpected scratch grant ({grant.AceType}, {grant.AccessMask:X}).");
        if (grant.IsInherited == root || security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) != root)
            throw new IOException($"Unexpected scratch inheritance (root={root}, {grant.AceFlags}, {security.ControlFlags}).");
    }

    public void Dispose()
    {
        foreach (var handle in _original) handle.Dispose();
        _original.Clear();
    }

    public void Remove(Func<bool> stillAllowed)
    {
        if (_original.Count != _parts.Length + 1) throw new IOException();
        var guards = new List<SafeFileHandle>();
        var tree = new List<(SafeFileHandle Handle, Identity Id, bool Directory)>();
        var contents = new Dictionary<SafeFileHandle, List<Child>>();
        try
        {
            guards.Add(Volume());
            for (int i = 0; i < _parts.Length; i++)
            {
                if (Inspect(guards[i], true) != Inspect(_original[i], true)) throw new IOException();
                if (i == _parts.Length - 1) break;
                guards.Add(Open(guards[i], _parts[i], true, Attributes | ReadData, FileShare.Read));
            }

            // Acquire every object exclusively before marking even one for deletion. Enumerate
            // through the same handles. A late arrival is never swept up by a recursive delete.
            var owned = Inspect(_original[^1], true, true);
            Pin(guards[^1], _parts[^1], true, owned, 0);
            if (!stillAllowed()) throw new IOException();
            for (int i = 0; i < guards.Count; i++)
                if (Inspect(guards[i], true) != Inspect(_original[i], true)) throw new IOException();
            foreach (var entry in tree)
            {
                if (Inspect(entry.Handle, entry.Directory, true) != entry.Id) throw new IOException();
                CheckPrivate(entry.Handle, entry.Handle == tree[0].Handle);
                if (entry.Directory && !Children(entry.Handle).SequenceEqual(contents[entry.Handle])) throw new IOException();
            }
            if (!stillAllowed()) throw new IOException();
            _original[^1].Dispose();
            for (int i = tree.Count - 1; i >= 0; i--)
            {
                var entry = tree[i];
                BuildOutputHandles.Remove(entry.Handle);
                entry.Handle.Dispose();
            }
        }
        finally
        {
            foreach (var entry in tree) entry.Handle.Dispose();
            foreach (var guard in guards) guard.Dispose();
        }

        void Pin(SafeFileHandle parent, string name, bool directory, Identity expected, int depth)
        {
            if (depth > 64 || tree.Count >= 4096 || !stillAllowed()) throw new IOException();
            var handle = Open(parent, name, directory, Attributes | ReadData | ReadControl | Delete, FileShare.None);
            tree.Add((handle, expected, directory));
            if (Inspect(handle, directory, true) != expected) throw new IOException();
            if (!directory) return;
            var entries = contents[handle] = [];
            foreach (var child in Children(handle))
            {
                entries.Add(child);
                Pin(handle, child.Name, child.Directory, new(expected.Volume, child.Index), depth + 1);
            }
        }
    }

    private readonly record struct Identity(uint Volume, ulong Index);

    private static Identity Inspect(SafeFileHandle handle, bool directory, bool disposable = false)
    {
        const FileAttributes unsafeType = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        const FileAttributes protectedFile = FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden;
        if (!GetFileInformationByHandle(handle, out var info) || info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
            (info.Attributes & unsafeType) != 0 || disposable && (info.Links != 1 || (info.Attributes & protectedFile) != 0))
            throw new IOException();
        return new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    private readonly record struct Child(string Name, ulong Index, bool Directory);

    private static IEnumerable<Child> Children(SafeFileHandle directory)
    {
        // FILE_ID_BOTH_DIR_INFO, with a variable length, non-NUL-terminated UTF-16 name.
        const int fileIdBothDirectoryInfo = 10, restart = 11, noMoreFiles = 18, header = 104;
        var buffer = new byte[16384];
        var query = restart;
        while (GetFileInformationByHandleEx(directory, query, buffer, buffer.Length))
        {
            query = fileIdBothDirectoryInfo;
            int offset = 0;
            while (true)
            {
                var next = BitConverter.ToInt32(buffer, offset);
                var attributes = (FileAttributes)BitConverter.ToUInt32(buffer, offset + 56);
                var length = BitConverter.ToInt32(buffer, offset + 60);
                var index = BitConverter.ToUInt64(buffer, offset + 96);
                if (length is <= 0 or > 510 || (length & 1) != 0 || offset + header + length > buffer.Length) throw new IOException();
                var name = new string(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(offset + header, length)));
                if (name is not ("." or "..")) yield return new(name, index, attributes.HasFlag(FileAttributes.Directory));
                if (next == 0) break;
                if (next < header + length || next > buffer.Length - offset - header) throw new IOException();
                offset += next;
            }
        }
        if (Marshal.GetLastPInvokeError() != noMoreFiles) throw new IOException();
    }

    private const uint Attributes = 0x80, ReadData = 1, Delete = 0x10000, ReadControl = 0x20000;
    private const uint OpenExisting = 1, CreateNew = 2, OpenOrCreate = 3;

    private SafeFileHandle Volume()
    {
        const uint backupSemantics = 0x02000000, openReparse = 0x00200000;
        var handle = CreateFileW(@"\\?\" + _root, Attributes, FileShare.ReadWrite | FileShare.Delete, 0, 3, backupSemantics | openReparse, 0);
        if (handle.IsInvalid) throw new IOException();
        return handle;
    }

    // Resolve exactly one component relative to an already verified directory. No absolute
    // delete opens, traversing reparse points, streams or create-then-reopen.
    private static unsafe SafeFileHandle Open(SafeFileHandle parent, string name, bool directory, uint access,
        FileShare share, uint disposition = OpenExisting, byte[]? security = null)
    {
        if (name.Length is 0 or > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException();
        const uint directoryFile = 1, nonDirectoryFile = 0x40, openReparse = 0x00200000, synchronous = 0x20, synchronize = 0x100000;
        fixed (char* chars = name)
        fixed (byte* descriptor = security)
        {
            var length = (ushort)(name.Length * sizeof(char));
            var text = new UnicodeString(length, length, (nint)chars);
            var attributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), Root = parent.DangerousGetHandle(), Name = (nint)(&text),
                Flags = 0x40, // OBJ_CASE_INSENSITIVE
                Security = (nint)descriptor
            };
            int status = NtCreateFile(out var handle, access | synchronize, ref attributes, out var io, 0, 0, share, disposition,
                (directory ? directoryFile : nonDirectoryFile) | openReparse | synchronous, 0, 0);
            GC.KeepAlive(parent);
            if (status != 0 || handle.IsInvalid || disposition == CreateNew && io.Information != 2) // FILE_CREATED
            {
                handle.Dispose();
                throw new IOException($"Scratch open failed (0x{status:X8}).");
            }
            return handle;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, nint Buffer);
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint Root, Name;
        public uint Flags;
        public nint Security, Quality;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint creation, uint flags, nint template);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatus status,
        nint size, uint fileAttributes, FileShare share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] buffer, int length);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint type, uint information, out nint owner,
        nint group, out nint dacl, nint sacl, out nint descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
