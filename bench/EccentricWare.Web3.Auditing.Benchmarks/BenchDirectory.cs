namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// A scratch directory for the file benchmarks. It lives under <c>AUDITING_BENCH_DIRECTORY</c> when that variable is set, else under
/// the system temporary directory. Set the variable to a directory on a real disk: on many Linux systems the temporary directory
/// is a RAM file system, where <c>fsync</c> costs nothing and a durability measurement means nothing.
/// </summary>
internal sealed class BenchDirectory : IDisposable
{
    internal const string VariableName = "AUDITING_BENCH_DIRECTORY";

    public BenchDirectory(string prefix)
    {
        string parent = Environment.GetEnvironmentVariable(VariableName) is { Length: > 0 } configured ? configured : Path.GetTempPath();
        FullPath = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
        // Owner only, whatever the umask: the JSONL writer refuses a directory that its group or others may write to.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(FullPath);
        }
        else
        {
            Directory.CreateDirectory(FullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>The full path of the scratch directory.</summary>
    public string FullPath { get; }

    public string Combine(string name) => Path.Combine(FullPath, name);

    public void Dispose()
    {
        if (Directory.Exists(FullPath))
        {
            Directory.Delete(FullPath, recursive: true);
        }
    }
}
