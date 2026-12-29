using EccentricWare.Web3.Auditing.Tests.Ef;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// The entry point of the test assembly, which the test host never calls. A test that needs a runtime setting that is read once per
/// process runs the assembly again with a runtimeconfig of its own.
/// </summary>
internal static class ChildProgram
{
    public static async Task<int> Main(string[] args)
    {
        if (args is [EfCompiledModelTests.ReadInChild, string connectionString])
        {
            await EfCompiledModelTests.ReadAndReportAsync(connectionString);
            return 0;
        }

        await Console.Error.WriteLineAsync("Unknown arguments.");
        return 2;
    }
}
