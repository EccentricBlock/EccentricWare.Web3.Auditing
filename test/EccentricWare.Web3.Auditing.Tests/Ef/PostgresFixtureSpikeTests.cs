namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// Spike: proves the two PostgreSQL fixtures before any writer test uses them. It starts containers, so it runs only when
/// <c>AUDITING_PG_HEAVY=1</c> and is Inconclusive otherwise, which keeps the default suite and the release gates free of Docker until
/// the maintainer decides the test tiers.
/// </summary>
[TestClass]
[TestCategory("PostgresHeavy")]
public sealed class PostgresFixtureSpikeTests
{
    private const string Variable = "AUDITING_PG_HEAVY";

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    [DataRow(true, "on")]
    [DataRow(false, "off")]
    public async Task TheFixture_ReportsItsDurabilitySettings_AndListensOnTheLoopbackAddressOnly(bool durable, string expected)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(Variable), "1", StringComparison.Ordinal))
        {
            Assert.Inconclusive($"Set {Variable}=1 to run the PostgreSQL spikes (Docker is needed).");
        }

        // StartAsync fails unless `docker port` shows loopback bindings only and SHOW reports the settings the fixture form promises.
        await using PostgresServer server = await PostgresServer.StartAsync(durable, cpuSet: null, TestContext!.CancellationToken);

        Assert.AreEqual(expected, server.Settings["fsync"]);
        Assert.AreEqual(expected, server.Settings["full_page_writes"]);
        Assert.AreEqual(expected, server.Settings["synchronous_commit"]);
        Assert.AreEqual("UTF8", server.Settings["server_encoding"]);
        Assert.StartsWith("18.", server.Settings["server_version"]);
    }

    public TestContext? TestContext { get; set; }
}
