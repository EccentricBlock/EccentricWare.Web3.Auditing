namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>Finds the repository root from the test binaries, never from an absolute path, and filters build output folders.</summary>
internal static class BuildInputPaths
{
    public static string Root { get; } = FindRoot();

    /// <summary>True for a file under <c>bin</c>, <c>obj</c>, <c>deps</c> or <c>artifacts</c>, which are not build inputs.</summary>
    public static bool IsExcluded(string root, string file)
    {
        string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        return relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal)
            || relative.StartsWith("deps/", StringComparison.Ordinal) || relative.StartsWith("artifacts/", StringComparison.Ordinal);
    }

    private static string FindRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EccentricWare.Web3.Auditing.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }
}
