namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The two PostgreSQL fixtures report the settings they promise, and a missing Docker daemon is never a pass on GitHub Actions. Every
/// claim the other PostgreSQL tests make rests on the durable fixture's settings.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class PostgresFixtureTests
{
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(true, "on")]
    [DataRow(false, "off")]
    public async Task TheFixture_ReportsEverySettingItPromises(bool durable, string durability)
    {
        // The start also fails unless `docker port` shows loopback bindings only and every expected setting matches.
        PostgresServer server = await (durable ? PostgresFixture.Durable : PostgresFixture.Fast).ServerAsync(TestContext!.CancellationToken);

        Assert.AreEqual(durability, server.Settings["fsync"]);
        Assert.AreEqual(durability, server.Settings["full_page_writes"]);
        Assert.AreEqual(durability, server.Settings["synchronous_commit"]);
        Assert.AreEqual(string.Empty, server.Settings["synchronous_standby_names"]);
        Assert.AreEqual("128MB", server.Settings["shared_buffers"]);
        Assert.AreEqual("UTF8", server.Settings["server_encoding"]);
        Assert.AreEqual("en_US.utf8", server.Settings["datcollate"]);
        Assert.StartsWith("18.7 ", server.Settings["server_version"]);
        foreach ((string name, string value) in server.Settings)
        {
            TestContext.WriteLine($"{name}={value}");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void WithoutADockerDaemon_ATestFailsOnGitHubActions_AndIsInconclusiveElsewhere()
    {
        Assert.ThrowsExactly<AssertFailedException>(() => PostgresFixture.RefuseWithoutDocker("true", "no daemon"));
        Assert.ThrowsExactly<AssertInconclusiveException>(() => PostgresFixture.RefuseWithoutDocker(null, "no daemon"));
        Assert.ThrowsExactly<AssertInconclusiveException>(() => PostgresFixture.RefuseWithoutDocker("false", "no daemon"));
    }

    public TestContext? TestContext { get; set; }
}
