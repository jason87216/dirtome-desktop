using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DirTome.Core.Win32;

public readonly record struct FileMetadata(uint Attributes)
{
    public bool IsHidden => (Attributes & 0x2) != 0;
    public bool IsDirectory => (Attributes & 0x10) != 0;
    public bool IsReparsePoint => (Attributes & 0x400) != 0;
    public bool IsCloudPlaceholder => (Attributes & (0x1000 | 0x40000 | 0x400000)) != 0;
    public bool CanEnter => IsDirectory && !IsReparsePoint && !IsCloudPlaceholder;
}

public readonly record struct FolderIdentity(uint VolumeSerial, ulong FileId);

public static class Win32FileMetadata
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    // Walk from the drive down so even a bookmarked descendant cannot bypass a junction.
    public static FileMetadata? Read(string path) => Read(path, out _);

    public static FileMetadata? Read(string path, out bool missing)
    {
        missing = false;
        var norm = WindowsPathHelper.NormalizePath(path);
        if (!OperatingSystem.IsWindows() || norm is not [_, ':', '/', ..] || !char.IsAsciiLetter(norm[0])
            || norm.Contains('\0'))
            return null;
        var native = norm.Replace('/', '\\');
        var end = 3;
        while (true)
        {
            var attrs = GetFileAttributesW(native[..end]);
            if (attrs == uint.MaxValue)
            {
                missing = Marshal.GetLastWin32Error() is 2 or 3;
                return null;
            }
            var metadata = new FileMetadata(attrs);
            if (end == native.Length) return metadata;
            if (!metadata.CanEnter) return null;
            var next = native.IndexOf('\\', end + 1);
            end = next < 0 ? native.Length : next;
        }
    }

    public static bool IsReparsePoint(string path) => Read(path)?.IsReparsePoint == true;
    public static bool IsCloudPlaceholder(string path) => Read(path)?.IsCloudPlaceholder == true;

    /// <summary>Rejects paths whose target or any existing ancestor is a reparse point or cloud placeholder.</summary>
    public static void EnsureNoReparseOrCloud(string rawPath)
    {
        if (!OperatingSystem.IsWindows()) return;
        var norm = WindowsPathHelper.NormalizePath(Path.GetFullPath(rawPath));
        if (norm is not [_, ':', '/', ..] || !char.IsAsciiLetter(norm[0]) || norm.Contains('\0'))
            throw new IOException("不支援這個本機檔案位置。");
        var native = norm.Replace('/', '\\');
        var end = 3;
        while (true)
        {
            var attrs = GetFileAttributesW(native[..end]);
            if (attrs == uint.MaxValue)
            {
                var err = Marshal.GetLastWin32Error();
                if (err is 2 or 3) return; // Non-existent leaf/parent yet to be created; existing ancestors were clean.
                return;
            }
            var meta = new FileMetadata(attrs);
            if (meta.IsReparsePoint || meta.IsCloudPlaceholder)
                throw new IOException("不支援透過連結或僅限線上的位置讀寫檔案。");
            if (end == native.Length) return;
            var next = native.IndexOf('\\', end + 1);
            end = next < 0 ? native.Length : next;
        }
    }

    public static FolderIdentity? TryGetFolderIdentity(string path) => TryGetIdentity(path, folderOnly: true);

    public static FolderIdentity? TryGetItemIdentity(string path) => TryGetIdentity(path, folderOnly: false);

    private static FolderIdentity? TryGetIdentity(string path, bool folderOnly)
    {
        var norm = WindowsPathHelper.NormalizePath(path);
        if (norm is null || Read(norm) is not { IsReparsePoint: false, IsCloudPlaceholder: false } metadata ||
            folderOnly && !metadata.IsDirectory) return null;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(norm.Replace('/', '\\'), 0, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, backupSemantics | openReparsePoint, 0);
        return TryGetHandleIdentity(handle, folderOnly);
    }

    internal static FolderIdentity? TryGetHandleIdentity(SafeFileHandle handle, bool folderOnly = false)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
        var metadata = new FileMetadata(info.Attributes);
        if (metadata.IsReparsePoint || metadata.IsCloudPlaceholder || folderOnly && !metadata.IsDirectory) return null;
        return new(info.VolumeSerial, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }
}
