using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WorldLyrics.Rendering;

internal static class LocalFiles
{
    internal static bool IsLocalDrive(DriveType type) =>
        type is DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom;

    internal static bool TryResolveLocalPath(string? raw, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (!HasDriveRoot(trimmed) || trimmed.IndexOf(':', 2) >= 0) return false;
        try
        {
            string resolved = Path.GetFullPath(trimmed);
            if (!HasDriveRoot(resolved) || !IsLocalDrive(new DriveInfo(resolved[..3]).DriveType)) return false;
            fullPath = resolved;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return false; }

        static bool HasDriveRoot(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
            path[1] == ':' && path[2] is '\\' or '/';
    }

    // Keep every component from the volume root to the catalog parent open while a decoder uses a path.
    // Refusing delete sharing on those directories prevents a checked component from being swapped for a junction.
    internal sealed class DirectoryChain : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];

        internal DirectoryChain(string path)
        {
            // A mapped drive may have changed since the catalog was indexed.
            if (!TryResolveLocalPath(path, out var localPath)) throw new IOException("仅支持本地磁盘目录");
            var ancestors = new Stack<string>();
            for (var dir = new DirectoryInfo(localPath); dir != null; dir = dir.Parent)
                ancestors.Push(dir.FullName);
            try
            {
                foreach (string ancestor in ancestors)
                {
                    var handle = OpenEntry(ancestor, directory: true);
                    handles.Add(handle);
                    if (!IsPlain(handle, directory: true)) throw new IOException("目录不可读或为链接");
                }
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }

    // OPEN_REPARSE_POINT opens the link itself. BACKUP_SEMANTICS allows a directory handle.
    internal static SafeFileHandle OpenEntry(string path, bool directory) =>
        CreateFileW(path, directory ? 0x80u : 0x80000000u, directory ? 3u : 1u, 0, 3,
                    0x00200000u | (directory ? 0x02000000u : 0u), 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public FileAttributes Attributes; public uint ReparseTag; }

    internal static bool IsPlain(SafeFileHandle handle, bool directory) =>
        !handle.IsInvalid && GetFileInformationByHandleEx(handle, 9, out var tag, 8) &&
        (tag.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
        (directory ? FileAttributes.Directory : 0);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
                                                      uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
                                                             out AttributeTag info, uint size);
}
