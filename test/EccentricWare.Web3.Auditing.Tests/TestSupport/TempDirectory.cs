namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// A unique directory under the system temporary directory, deleted on dispose even when the test failed or left an unreadable
/// directory behind. It never depends on the checkout path. Always create it in a <c>using</c> declaration.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    /// <summary>The prefix every test directory carries, so a leftover is easy to recognise.</summary>
    internal const string Prefix = "eccentricware-jsonl-test-";

    // The directories this process created and has not yet deleted. A test that times out never reaches its dispose, so the
    // assembly cleanup removes whatever is left here. It only ever touches directories this class created.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Live = new();

    /// <summary>Creates the directory under <paramref name="parent"/>, or under the system temporary directory.</summary>
    public TempDirectory(string? parent = null)
    {
        Path = System.IO.Path.Combine(parent ?? System.IO.Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N"));
        // Owner only, whatever the umask: the JSONL writer refuses a directory that its group or others may write to.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path);
        }
        else
        {
            Directory.CreateDirectory(Path, UnixModes.OwnerAll);
        }

        Live[Path] = true;
    }

    /// <summary>Deletes every directory this process created and did not dispose, for example after a test timed out.</summary>
    internal static int DeleteLeftovers()
    {
        int deleted = 0;
        foreach (string path in Live.Keys)
        {
            if (Directory.Exists(path))
            {
                DeleteTree(path);
                deleted++;
            }

            Live.TryRemove(path, out _);
        }

        return deleted;
    }

    /// <summary>The full path of the directory.</summary>
    public string Path { get; }

    /// <summary>A path inside the directory.</summary>
    public string Combine(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            DeleteTree(Path);
        }
        finally
        {
            Live.TryRemove(Path, out _);
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // A test may have removed read or write permission. Restore it so the deletion cannot fail.
        if (!OperatingSystem.IsWindows())
        {
            RestoreModes(path);
        }

        Directory.Delete(path, recursive: true);
    }

    private static void RestoreModes(string directory)
    {
        UnixModes.Set(directory, UnixModes.OwnerAll);
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (Directory.Exists(entry))
            {
                RestoreModes(entry);
            }
            else
            {
                UnixModes.Set(entry, UnixModes.OwnerReadWrite);
            }
        }
    }
}
