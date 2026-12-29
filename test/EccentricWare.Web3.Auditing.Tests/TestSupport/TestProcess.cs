using System.Diagnostics;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Runs a helper program (bash and git for the tests of the repository's scripts, dotnet for a test that needs a process of its own)
/// to completion. A run that takes longer than 60 seconds is
/// cancelled and its whole process tree is killed, so a hung script never outlives the test.
/// </summary>
internal static class TestProcess
{
    /// <summary>True when a file of that name is in a directory on the PATH.</summary>
    public static bool IsOnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, tool)));

    /// <summary>
    /// Requires the tools a test runs (and a platform that has them). A missing tool skips the test on a developer machine, but on GitHub
    /// Actions (<c>GITHUB_ACTIONS=true</c>) it fails it: a runner that lacks bash or git must not turn the checks of the release workflow into skips.
    /// </summary>
    public static void Require(params string[] tools) => RequireOnPath(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), tools);

    /// <summary>The decision behind <see cref="Require"/>, with the value of GITHUB_ACTIONS passed in.</summary>
    public static void RequireOnPath(string? githubActions, string[] tools)
    {
        string? missing = OperatingSystem.IsWindows() ? "a platform with bash (not Windows)" : tools.FirstOrDefault(tool => !IsOnPath(tool));
        if (missing is null)
        {
            return;
        }

        string message = $"The test needs {missing}, which is not available.";
        if (string.Equals(githubActions, "true", StringComparison.Ordinal))
        {
            Assert.Fail(message + " On GitHub Actions that is a failure, not a skip.");
        }

        Assert.Inconclusive(message);
    }

    /// <summary>Runs <paramref name="fileName"/> and returns its exit code, standard output and standard error.</summary>
    public static async Task<(int Exit, string Output, string Error)> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        ProcessStartInfo start = new(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (workingDirectory is not null)
        {
            start.WorkingDirectory = workingDirectory;
        }

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach ((string name, string value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using Process process = Process.Start(start)!;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
