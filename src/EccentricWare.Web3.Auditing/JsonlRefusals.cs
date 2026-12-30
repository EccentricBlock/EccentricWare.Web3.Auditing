namespace EccentricWare.Web3.Auditing;

/// <summary>
/// What the JSONL writer's constructor throws when it may not use what is at its directory. A host reads these at start, so each
/// says where, what is wrong and what to do. They hold full paths, which the writer's log entries never do, and nothing of an event.
/// </summary>
internal static class JsonlRefusals
{
    // errno EROFS on Linux and macOS, which .NET puts in the HResult of the IOException it throws for it.
    private const int ReadOnlyFileSystemError = 30;

    public static bool IsReadOnlyFileSystem(IOException error) => !OperatingSystem.IsWindows() && error.HResult == ReadOnlyFileSystemError;

    public static IOException WritableDirectory(string directory, UnixFileMode mode, bool groupAllowed)
    {
        bool others = (mode & UnixFileMode.OtherWrite) != 0;
        string who = !others ? "its group" : (mode & UnixFileMode.GroupWrite) == 0 ? "every other user" : "its group and every other user";

        // Allowing the group would not help where others may write, so the setting is not named there.
        string setting = others ? string.Empty : $" If every member of the group may be trusted with the audit files, set {nameof(JsonlAuditWriterOptions)}.{nameof(JsonlAuditWriterOptions.AllowGroupWritableDirectory)}.";

        return new IOException(
            $"The audit directory '{directory}' has mode {Octal(mode)}, so {who} may write to it. Whoever may write to a directory may remove or replace " +
            $"the files in it, audit files included, so the writer does not use it. Remove the permission (chmod {(groupAllowed ? "o-w" : "go-w")}), or give a subdirectory of it that " +
            "does not exist yet, which the writer creates with mode 0700. Where the mount options fix the modes (usual for SMB/CIFS, vfat, NTFS and WSL " +
            "/mnt drives), chmod has no effect and a new subdirectory gets the same mode: change the mount options to remove the write permission." + setting);
    }

    public static UnauthorizedAccessException DirectoryNotReached(string directory, UnauthorizedAccessException error) =>
        new($"The audit directory '{directory}' could not be created or reached: permission was denied. The user that runs the process needs search (x) permission on every directory above it, and write permission on the one it is to be created in.", error);

    public static IOException ReadOnlyDirectory(string directory, IOException error) =>
        new($"The audit directory '{directory}' could not be created: it would be on a read-only file system. Mount that file system for writing, or give the writer a directory on a writable one.", error);

    public static IOException ReadOnlyLockFile(string directory, string lockFile, IOException error) =>
        new($"The lock file '{lockFile}' could not be opened for writing: the audit directory '{directory}' is on a read-only file system. Mount that file system for writing, or give the writer a directory on a writable one.", error);

    // A lock file that cannot be seen is one that is not there, or one in a directory that may not be searched: either way the
    // directory is what to look at.
    public static UnauthorizedAccessException LockFileDenied(string directory, string lockFile, UnauthorizedAccessException error) =>
        Path.Exists(lockFile)
            ? new($"The lock file '{lockFile}'{Mode(lockFile)} could not be opened for reading and writing: permission was denied. The user that runs the process must be able to do both: give that user the file (chown) or the permission (chmod u+rw). If it is not an ordinary file, such as a directory or a named pipe, or a link to one, remove it. Never remove the lock file while a writer uses the directory.", error)
            : new($"The lock file '{lockFile}' could not be opened or created: permission was denied. The user that runs the process needs read, write and search permission on the audit directory '{directory}'{Mode(directory)}: give that user the directory (chown) or the permission (chmod u+rwx).", error);

    public static UnauthorizedAccessException NotListed(string directory, UnauthorizedAccessException error) =>
        new($"The audit directory '{directory}'{Mode(directory)} could not be listed: permission was denied. The writer reads the directory to number and expire its files, so the user that runs the process needs read and search permission on it: give that user the directory (chown) or the permission (chmod u+rx).", error);

    public static IOException NotARegularFile(string path) =>
        new($"'{path}' is, or leads to, a named pipe or another file that cannot be sought, so the writer does not use the audit directory. Remove it, or the link that leads to it, while no writer uses the directory.");

    // " (mode 0500)", or nothing where there is no mode to read.
    private static string Mode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            return $" (mode {Octal(File.GetUnixFileMode(path))})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    // As chmod and stat write it: UnixFileMode's values are the permission bits themselves.
    private static string Octal(UnixFileMode mode) => Convert.ToString((int)mode, 8).PadLeft(4, '0');
}
