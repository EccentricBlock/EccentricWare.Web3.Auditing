using System.Reflection;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>A refused page holds no result, so nothing of it can be read as one: every member that describes results throws.</summary>
[TestClass]
public sealed class EfAuditReaderRefusedPageTests
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static IEnumerable<AuditReadStatus> Refusals => Enum.GetValues<AuditReadStatus>().Where(s => s != AuditReadStatus.Success);

    // Every public property but Status, found by reflection, so that a member added later cannot answer for a refused page unnoticed.
    private static void AssertNothingCanBeRead(object page, AuditReadStatus status)
    {
        List<string> read = [];
        foreach (PropertyInfo property in page.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.Name == nameof(AuditRowPage.Status))
            {
                Assert.AreEqual(status, property.GetValue(page));
                continue;
            }

            object[] arguments = [.. property.GetIndexParameters().Select(_ => (object)0)];
            TargetInvocationException thrown = Assert.ThrowsExactly<TargetInvocationException>(() => property.GetValue(page, arguments), $"{status}: {property.Name}");
            Assert.IsInstanceOfType<InvalidOperationException>(thrown.InnerException, $"{status}: {property.Name}");
            Assert.AreEqual(
                $"The audit read was refused with status {status}, so the page has no results to read. Check Status before reading anything else.",
                thrown.InnerException.Message);
            read.Add(property.Name);
        }

        CollectionAssert.AreEquivalent(
            page is AuditRowPage ? ["Count", "HasMore", "Item", "NextCursor"] : new[] { "Events", "HasMore", "NextCursor" },
            read);
    }

    [TestMethod]
    public void EveryMemberThatDescribesResults_ThrowsOnARefusedPageOfEitherKind()
    {
        foreach (AuditReadStatus status in Refusals)
        {
            using AuditRowPage rows = AuditRowPage.Refused(status);
            AssertNothingCanBeRead(rows, status);
            AssertNothingCanBeRead(AuditEventPage.Refused(status), status);

            // Whatever the index, and after disposal too, the refusal is what is said.
            Assert.ThrowsExactly<InvalidOperationException>(() => rows[-1]);
            rows.Dispose();
            rows.Dispose();
            Assert.ThrowsExactly<InvalidOperationException>(() => rows[0]);
            Assert.ThrowsExactly<InvalidOperationException>(() => rows.Count);
            Assert.AreEqual(status, rows.Status);
        }
    }

    // The read call itself returns, and says why, for a refusal before admission, at the context and in the middle of the rows.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ARefusedRead_ReturnsAPageWhoseContentsCannotBeRead()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1"), ReadEvents.Decision("tenant-a", "evt-2", at: 1)], Token);
        TestContextFactory factory = host.NewFactory();
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);

        async Task RefusedAsync(AuditReadStatus status, string? cursor = null, CancellationToken? token = null)
        {
            using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), 10, cursor, token ?? Token);
            AuditEventPage events = await reader.ReadEventsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), 10, cursor, token ?? Token);
            AssertNothingCanBeRead(rows, status);
            AssertNothingCanBeRead(events, status);
        }

        await RefusedAsync(AuditReadStatus.InvalidCursor, cursor: "!");
        await RefusedAsync(AuditReadStatus.Cancelled, token: new CancellationToken(true));
        factory.FailCreate = _ => new IOException("injected");
        await RefusedAsync(AuditReadStatus.StorageUnavailable);
        factory.FailCreate = null;

        // The second row is damaged: the sound one before it is not left to be read.
        await host.TamperAsync("tenant-a", "evt-2", "kind", "nonsense", Token);
        await RefusedAsync(AuditReadStatus.CorruptRecord);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASuccessfulPageWithNoMatch_ReadsAsEmptyAndThrowsNothing()
    {
        await using SqliteReadHost host = new();
        EfAuditReader<AuditTestContext> reader = host.Reader();

        using AuditRowPage rows = await reader.ReadRowAsync("tenant-a", "evt-absent", Token);
        AuditEventPage events = await reader.ReadEventAsync("tenant-a", "evt-absent", Token);

        Assert.AreEqual((AuditReadStatus.Success, 0, false, null), (rows.Status, rows.Count, rows.HasMore, rows.NextCursor));
        Assert.AreEqual((AuditReadStatus.Success, 0, false, null), (events.Status, events.Events.Length, events.HasMore, events.NextCursor));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => rows[0]);
    }
}
