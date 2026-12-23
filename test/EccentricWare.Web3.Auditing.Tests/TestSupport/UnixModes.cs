namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Reads and sets Unix file modes for tests. Every caller has already skipped on Windows (<c>Assert.Inconclusive</c>), and the
/// platform guard here satisfies the platform analyser once, in one place.
/// </summary>
internal static class UnixModes
{
    public const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public const UnixFileMode OwnerAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>True when the test can rely on permission checks: not Windows, and not a process that bypasses them.</summary>
    public static bool CanTestDeniedAccess => !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

    public static UnixFileMode Get(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        return File.GetUnixFileMode(path);
    }

    public static void Set(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        File.SetUnixFileMode(path, mode);
    }
}
