using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DuplicateVideoCleaner;

internal static class FileSnapshot
{
    internal static string GetIdentity(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("The file identity could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    // How many names the file has. Removing one name of a hard-linked file frees no space.
    // Returns 1 when it cannot be read, so the estimate errs towards the plain case.
    internal static int LinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info) ? (int)Math.Max(1u, info.NumberOfLinks) : 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 1; }
    }

    // Windows refuses to delete a read-only file. A video in its folder keeps that protection;
    // includeReadOnly is for Recovery payloads, which the user already removed and confirmed.
    internal static void DeleteValidated(VideoCandidate file, bool includeReadOnly = false)
    {
        using var directories = PinDirectories(Path.GetDirectoryName(Path.GetFullPath(file.FullPath))!);
        // Attribute access is asked for only when needed: a folder may allow deleting but not that.
        using var handle = OpenValidated(file, writeAttributes: includeReadOnly && (File.GetAttributes(file.FullPath) & FileAttributes.ReadOnly) != 0);
        if (!GetFileInformationByHandle(handle, out var information))
            throw new IOException("The validated file could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
        var readOnly = (information.FileAttributes & (uint)FileAttributes.ReadOnly) != 0;
        if (readOnly && !includeReadOnly)
            throw new IOException("The file is read-only, so it was not deleted. Clear its read-only attribute, or move it to Recovery instead.");
        if (readOnly) SetAttributes(handle, information.FileAttributes & ~(uint)FileAttributes.ReadOnly);
        var disposition = new FileDispositionInformation { DeleteFile = true };
        var deleted = SetFileInformationByHandle(handle, 4, ref disposition, 1);
        var error = Marshal.GetLastWin32Error();
        // Attributes belong to the file, not the name: other hard links stay read-only.
        if (readOnly) try { SetAttributes(handle, information.FileAttributes); } catch (IOException) { }
        if (!deleted) throw new IOException("The validated file could not be removed. " + new Win32Exception(error).Message, new Win32Exception(error));
    }

    private static void SetAttributes(SafeFileHandle handle, uint attributes)
    {
        // Zero times are left unchanged; zero attributes would be too, so "none" is FILE_ATTRIBUTE_NORMAL.
        var basic = new FileBasicInformation { FileAttributes = attributes == 0 ? (uint)FileAttributes.Normal : attributes };
        if (!SetBasicInformation(handle, 0, ref basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
            throw new IOException("The file attributes could not be changed.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    // 32 = ERROR_SHARING_VIOLATION.
    internal static string? InUseMessage(Win32Exception error) => error.NativeErrorCode == 32
        ? "The file is in use by another program. Close that program and try again."
        : null;

    internal static SafeFileHandle OpenValidated(VideoCandidate file, bool writeAttributes = false)
    {
        // Keep validation and deletion bound to one object, even if its path is replaced.
        const uint genericRead = 0x80000000, deleteAccess = 0x00010000, writeAttributesAccess = 0x00000100;
        const uint shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
        var path = Path.GetFullPath(file.FullPath);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFile(path, genericRead | deleteAccess | (writeAttributes ? writeAttributesAccess : 0), shareRead,
            IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new IOException(InUseMessage(error) ?? "The file could not be opened safely for removal. " + error.Message, error);
            }
            ValidateReadHandle(handle, file);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void ValidateReadHandle(SafeFileHandle handle, VideoCandidate expected)
    {
        var actual = CaptureReadHandle(handle, expected.FullPath);
        var fatFamily = IsFatFamily(handle);
        if (actual.FileIdentity != expected.FileIdentity || actual.Size != expected.Size ||
            !TimesMatch(actual.CreationTimeUtc, actual.LastWriteTimeUtc, expected.CreationTimeUtc, expected.LastWriteTimeUtc, fatFamily))
            throw new FileChangedException(expected.FullPath);
    }

    // FAT stores local times, which Windows converts with the current UTC offset: after a
    // daylight saving change both times read back shifted by the same whole hour.
    private static bool TimesMatch(DateTime? creation, DateTime? write, DateTime? expectedCreation, DateTime? expectedWrite, bool fatFamily)
    {
        if (creation == expectedCreation && write == expectedWrite) return true;
        if (!fatFamily || creation is not { } c || write is not { } w || expectedCreation is not { } ec || expectedWrite is not { } ew) return false;
        var shift = c - ec;
        return shift == w - ew && (shift == TimeSpan.FromHours(1) || shift == TimeSpan.FromHours(-1));
    }

    internal static bool IsFatFamily(SafeFileHandle handle)
    {
        var name = new System.Text.StringBuilder(64);
        if (!GetVolumeInformationByHandle(handle, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, name, (uint)name.Capacity)) return false;
        var fileSystem = name.ToString();
        return fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase);
    }

    internal static VideoCandidate CaptureReadHandle(SafeFileHandle handle, string fullPath)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("The file snapshot could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
        if ((info.FileAttributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("A metadata or removal source must be a regular file, not a reparse point.");
        var identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        var size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        // A damaged volume can hold times DateTime cannot represent; that is one unreadable file.
        static DateTime Utc(System.Runtime.InteropServices.ComTypes.FILETIME time)
        {
            try { return DateTime.FromFileTimeUtc(((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime); }
            catch (ArgumentOutOfRangeException ex) { throw new IOException("The file has an invalid timestamp.", ex); }
        }
        var creation = Utc(info.CreationTime);
        return new VideoCandidate(Path.GetFullPath(fullPath), Path.GetFileName(fullPath), creation,
            TimestampSource.CreationTime, size, creation, Utc(info.LastWriteTime), identity);
    }

    internal sealed class PinnedDirectories : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        // The innermost real directory: the requested directory, or the directory it
        // resolves to when it is itself a link.
        internal SafeFileHandle Last { get; set; } = null!;
        public void Dispose() { for (var index = Handles.Count - 1; index >= 0; index--) Handles[index].Dispose(); }
    }

    // Pins every directory from the volume root to the requested directory against
    // rename, deletion and link retargeting while the handles are held. A junction,
    // mounted volume or directory symbolic link on the way is pinned together with the
    // complete directory chain it resolves to, so the path cannot be redirected either.
    internal static PinnedDirectories PinDirectories(string directory)
    {
        var pinned = new PinnedDirectories();
        try
        {
            pinned.Last = PinChain(Path.GetFullPath(directory), pinned, 0);
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    private static SafeFileHandle PinChain(string full, PinnedDirectories pinned, int depth)
    {
        if (depth > 8) throw new IOException("A parent directory resolves through too many links. Removal and recovery are blocked.");
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var last = Pin(current);
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            last = Pin(current);
        }
        return last;

        SafeFileHandle Pin(string path)
        {
            // List access takes part in sharing checks (attribute-only opens do not), so other
            // processes cannot delete, rename or retarget the directory while this is held.
            var handle = CreateFile(ExtendedPath(path), 0x81, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid && Marshal.GetLastWin32Error() == 5)
            {
                // A traverse-only ancestor (common on network shares) refuses list access.
                // Hold it with attribute access, as 1.1.2 did; deeper pins still apply.
                handle.Dispose();
                handle = CreateFile(ExtendedPath(path), 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            }
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("A parent directory could not be pinned safely.", new Win32Exception(Marshal.GetLastWin32Error())); }
            pinned.Handles.Add(handle);
            if (!GetFileInformationByHandle(handle, out var information) || (information.FileAttributes & (uint)FileAttributes.Directory) == 0)
                throw new IOException("A parent path is not a directory. Removal and recovery are blocked.");
            if ((information.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0) return handle;
            var tag = ReparseTag(handle);
            // Non-link reparse points (for example cloud-sync folders) are ordinary directories.
            if ((tag & 0x20000000) == 0) return handle;
            if (tag is not (0xA0000003 or 0xA000000C))
                throw new IOException("A parent directory is an unsupported link type. Removal and recovery are blocked.");
            return PinChain(ResolveDirectory(path), pinned, depth + 1);
        }
    }

    private static string ResolveDirectory(string path)
    {
        using var target = CreateFile(ExtendedPath(path), 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (target.IsInvalid) throw new IOException("A linked parent directory could not be resolved.", new Win32Exception(Marshal.GetLastWin32Error()));
        var buffer = new System.Text.StringBuilder(32768);
        // DOS names cover drive letters and network shares (\\?\UNC\...), which have no
        // volume GUID. GUID paths cover mounted volumes without a drive letter.
        foreach (var flags in new uint[] { 0, 1 })
        {
            var length = GetFinalPathNameByHandle(target, buffer, (uint)buffer.Capacity, flags);
            if (length > 0 && length < buffer.Capacity) return buffer.ToString();
        }
        throw new IOException("A linked parent directory could not be resolved.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal static uint ReparseTag(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 9, out var information, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
            throw new IOException("The reparse point type could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
        return (information.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0 ? 0 : information.ReparseTag;
    }

    // True for junctions, mount points, symbolic links and other name-surrogate reparse
    // points that redirect a path. False for ordinary entries and data reparse points.
    internal static bool IsLink(string path)
    {
        using var handle = CreateFile(ExtendedPath(Path.GetFullPath(path)), 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("The entry could not be inspected.", new Win32Exception(Marshal.GetLastWin32Error()));
        return (ReparseTag(handle) & 0x20000000) != 0;
    }

    internal static void Rename(SafeFileHandle file, SafeFileHandle destinationDirectory, string name)
    {
        if (name != Path.GetFileName(name) || string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains(':'))
            throw new IOException("Invalid recovery destination name.");
        var directoryPath = new System.Text.StringBuilder(32768);
        var pathLength = GetFinalPathNameByHandle(destinationDirectory, directoryPath, (uint)directoryPath.Capacity, 0);
        if (pathLength == 0 || pathLength >= directoryPath.Capacity)
            throw new IOException("The pinned recovery destination could not be resolved.", new Win32Exception(Marshal.GetLastWin32Error()));
        // Resolve from the destination handle while its complete directory chain
        // remains pinned. SetFileInformationByHandle expects a full Win32 path.
        var nameBytes = System.Text.Encoding.Unicode.GetBytes(Path.Combine(directoryPath.ToString(), name));
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var size = nameOffset + nameBytes.Length + 2;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, buffer + nameOffset, nameBytes.Length);
            if (!SetRenameInformation(file, 3, buffer, (uint)size))
                throw new IOException("The validated file could not be moved. The destination must be on the same volume and must not exist. " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static FileStream OpenAppendLog(string path)
    {
        var handle = CreateFile(ExtendedPath(Path.GetFullPath(path)), 0x40000080, 1, IntPtr.Zero, 4, 0x00200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var information))
                throw new IOException("The audit log could not be opened safely.", new Win32Exception(Marshal.GetLastWin32Error()));
            if ((information.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || information.NumberOfLinks != 1)
                throw new IOException("The audit log must be a regular file with no additional hard links.");
            var stream = new FileStream(handle, FileAccess.Write, bufferSize: 1);
            stream.Seek(0, SeekOrigin.End);
            return stream;
        }
        catch { handle.Dispose(); throw; }
    }

    private static string ExtendedPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetRenameInformation(SafeFileHandle handle, int informationClass, IntPtr information, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo { public uint FileAttributes; public uint ReparseTag; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileAttributeTagInfo information, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeInformationByHandleW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, System.Text.StringBuilder? volumeName, uint volumeNameLength,
        IntPtr serialNumber, IntPtr maximumComponentLength, IntPtr flags, System.Text.StringBuilder fileSystemName, uint fileSystemNameLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, System.Text.StringBuilder path, uint length, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInformation
    {
        [MarshalAs(UnmanagedType.U1)] public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBasicInformation(SafeFileHandle handle, int informationClass, ref FileBasicInformation information, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref FileDispositionInformation information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}

// A file no longer matches its scan snapshot (identity, size or times). Callers that need to
// tell a changed file from a read failure catch this before IOException.
internal sealed class FileChangedException(string path)
    : IOException("The file changed since the scan. Scan again before continuing.")
{
    internal string Path { get; } = path;
}

// A pinned survivor no longer has the same bytes as the file being removed. Removal tries the
// next survivor before giving up.
internal sealed class ContentMismatchException(string message) : IOException(message);
