namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

[TestClass]
public sealed class TempDirectoryCleanup
{
    // After every test: a test that timed out or crashed before its dispose leaves a directory, and this removes it. A leftover is
    // reported, because it means a test did not dispose what it created. The PostgreSQL containers that were started are removed here too:
    // an assembly has one cleanup method.
    [AssemblyCleanup]
    public static async Task DeleteWhatNoTestDeleted()
    {
        int leftovers = TempDirectory.DeleteLeftovers();
        if (leftovers > 0)
        {
            Console.Error.WriteLine($"{leftovers} temporary test directories were not disposed by their tests and were removed here.");
        }

        await PostgresFixture.DisposeStartedAsync();
    }
}
