using System.Transactions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

// Every call these tests make either throws before it returns a ValueTask or is awaited.
#pragma warning disable CA2012

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What the reader refuses before any context exists, its options, the misconfigurations it reports loudly, and that no exception
/// message carries a value.
/// </summary>
[TestClass]
public sealed class EfAuditReaderArgumentTests
{
    private const string Canary = "canary-value-7f3a";

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    // A factory that must not be asked for anything.
    private static TestContextFactory Untouchable() => new(_ => Assert.Fail("a context was created"));

    private static (EfAuditReader<AuditTestContext> Reader, TestContextFactory Factory) Unused()
    {
        TestContextFactory factory = Untouchable();
        return (ReadHost.Reader(factory), factory);
    }

    public static IEnumerable<object?[]> InvalidIdentifiers()
    {
        yield return [string.Empty];
        yield return [new string('z', 65)];
        yield return ["-leading"];
        yield return [Canary + " with a space"];
        yield return [Canary + "'"];
        yield return ["A\u030A"]; // not in Normalization Form C
        yield return ["secretary"]; // a credential marker
    }

    [TestMethod]
    [DynamicData(nameof(InvalidIdentifiers))]
    [Timeout(60_000)]
    public void AnInvalidIdentifier_IsRefusedByEveryQuery_BeforeAnyContext_WithoutEchoingIt(string invalid)
    {
        (EfAuditReader<AuditTestContext> reader, TestContextFactory factory) = Unused();
        (string Parameter, Action Call)[] calls =
        [
            ("scope", () => reader.ReadRowAsync(invalid, "evt-1", Token)),
            ("eventId", () => reader.ReadRowAsync("tenant-a", invalid, Token)),
            ("scope", () => reader.ReadEventAsync(invalid, "evt-1", Token)),
            ("eventId", () => reader.ReadEventAsync("tenant-a", invalid, Token)),
            ("scope", () => reader.ReadRowsByOperationAsync(invalid, "op-1", cancellationToken: Token)),
            ("operationId", () => reader.ReadRowsByOperationAsync("tenant-a", invalid, cancellationToken: Token)),
            ("scope", () => reader.ReadEventsByOperationAsync(invalid, "op-1", cancellationToken: Token)),
            ("operationId", () => reader.ReadEventsByOperationAsync("tenant-a", invalid, cancellationToken: Token)),
            ("scope", () => reader.ReadRowsByTimeAsync(invalid, From, From.AddDays(1), cancellationToken: Token)),
            ("scope", () => reader.ReadEventsByTimeAsync(invalid, From, From.AddDays(1), cancellationToken: Token)),
        ];

        foreach ((string parameter, Action call) in calls)
        {
            ArgumentException refused = Assert.Throws<ArgumentException>(call);
            Assert.AreEqual(parameter, refused.ParamName);
            if (invalid.Length > 0)
            {
                Assert.DoesNotContain(invalid, refused.Message);
            }
        }

        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANullScopeOrIdentifier_IsAnArgumentNullException()
    {
        (EfAuditReader<AuditTestContext> reader, _) = Unused();

        Assert.AreEqual("scope", Assert.Throws<ArgumentNullException>(() => reader.ReadRowAsync(null!, "evt-1", Token)).ParamName);
        Assert.AreEqual("eventId", Assert.Throws<ArgumentNullException>(() => reader.ReadEventAsync("tenant-a", null!, Token)).ParamName);
        Assert.AreEqual("operationId", Assert.Throws<ArgumentNullException>(() => reader.ReadRowsByOperationAsync("tenant-a", null!, cancellationToken: Token)).ParamName);
        Assert.AreEqual("scope", Assert.Throws<ArgumentNullException>(() => reader.ReadEventsByTimeAsync(null!, From, From.AddDays(1), cancellationToken: Token)).ParamName);
        Assert.AreEqual("contextFactory", Assert.Throws<ArgumentNullException>(() => ReadHost.Reader(null!)).ParamName);
        Assert.AreEqual("options", Assert.Throws<ArgumentNullException>(() => new EfAuditReader<AuditTestContext>(Untouchable(), null!)).ParamName);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EachCap_AcceptsItsLargestValue_AndRefusesTheNextWithoutAdjustingIt()
    {
        await using SqliteReadHost host = new();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        TimeSpan longest = TimeSpan.FromDays(31);
        TimeSpan tick = TimeSpan.FromTicks(1);
        AuditReadStatus[] accepted =
        [
            (await reader.ReadRowsByTimeAsync("tenant-a", From, From + longest, 1000, null, Token)).Status,
            (await reader.ReadRowsByTimeAsync("tenant-a", From, From + tick, 1, null, Token)).Status,
            (await reader.ReadEventsByTimeAsync("tenant-a", From, From + longest, 200, null, Token)).Status,
            (await reader.ReadEventsByOperationAsync("tenant-a", "op-1", 1, null, 0, 0, Token)).Status,
            (await reader.ReadRowsByOperationAsync("tenant-a", "op-1", 1000, null, int.MaxValue, int.MaxValue, Token)).Status,
            (await reader.ReadEventsByOperationAsync("tenant-a", "op-1", pageSize: 200, cancellationToken: Token)).Status,
        ];
        CollectionAssert.AreEqual(Enumerable.Repeat(AuditReadStatus.Success, accepted.Length).ToArray(), accepted);

        (EfAuditReader<AuditTestContext> unused, TestContextFactory factory) = Unused();
        (string Parameter, Action Call)[] refused =
        [
            ("pageSize", () => unused.ReadRowsByTimeAsync("tenant-a", From, From + longest, 1001, null, Token)),
            ("pageSize", () => unused.ReadRowsByTimeAsync("tenant-a", From, From + longest, 0, null, Token)),
            ("pageSize", () => unused.ReadRowsByOperationAsync("tenant-a", "op-1", pageSize: 1001, cancellationToken: Token)),
            ("pageSize", () => unused.ReadRowsByOperationAsync("tenant-a", "op-1", pageSize: -1, cancellationToken: Token)),
            ("pageSize", () => unused.ReadEventsByTimeAsync("tenant-a", From, From + longest, 201, null, Token)),
            ("pageSize", () => unused.ReadEventsByTimeAsync("tenant-a", From, From + longest, 0, null, Token)),
            ("pageSize", () => unused.ReadEventsByOperationAsync("tenant-a", "op-1", pageSize: 201, cancellationToken: Token)),
            ("to", () => unused.ReadRowsByTimeAsync("tenant-a", From, From + longest + tick, cancellationToken: Token)),
            ("to", () => unused.ReadEventsByTimeAsync("tenant-a", From, From + longest + tick, cancellationToken: Token)),
            ("to", () => unused.ReadRowsByTimeAsync("tenant-a", From, From, cancellationToken: Token)),
            ("to", () => unused.ReadRowsByTimeAsync("tenant-a", From, From - tick, cancellationToken: Token)),
            ("minItemOrdinal", () => unused.ReadRowsByOperationAsync("tenant-a", "op-1", minItemOrdinal: -1, cancellationToken: Token)),
            ("maxItemOrdinal", () => unused.ReadRowsByOperationAsync("tenant-a", "op-1", minItemOrdinal: 3, maxItemOrdinal: 2, cancellationToken: Token)),
        ];
        foreach ((string parameter, Action call) in refused)
        {
            Assert.AreEqual(parameter, Assert.Throws<ArgumentOutOfRangeException>(call).ParamName);
        }

        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheOptions_AcceptTheirBounds_AndRefuseOneBeyondThem()
    {
        TestContextFactory factory = Untouchable();
        TimeSpan tick = TimeSpan.FromTicks(1);
        foreach (EfAuditReaderOptions options in new[]
        {
            new EfAuditReaderOptions(),
            new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0, ReadTimeout = tick },
            new EfAuditReaderOptions { MaxConcurrentReads = 64, MaxWaitingReads = 1024, ReadTimeout = TimeSpan.FromSeconds(60) },
        })
        {
            _ = ReadHost.Reader(factory, options);
        }

        foreach ((string name, EfAuditReaderOptions options) in new (string, EfAuditReaderOptions)[]
        {
            ("MaxConcurrentReads", new() { MaxConcurrentReads = 0 }),
            ("MaxConcurrentReads", new() { MaxConcurrentReads = 65 }),
            ("MaxWaitingReads", new() { MaxWaitingReads = -1 }),
            ("MaxWaitingReads", new() { MaxWaitingReads = 1025 }),
            ("ReadTimeout", new() { ReadTimeout = TimeSpan.Zero }),
            ("ReadTimeout", new() { ReadTimeout = TimeSpan.FromSeconds(60) + tick }),
        })
        {
            Assert.AreEqual(name, Assert.Throws<ArgumentOutOfRangeException>(() => ReadHost.Reader(factory, options)).ParamName);
        }

        EfAuditReaderOptions defaults = new();
        Assert.AreEqual((8, 64, TimeSpan.FromSeconds(5)), (defaults.MaxConcurrentReads, defaults.MaxWaitingReads, defaults.ReadTimeout));
        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnAmbientTransaction_Throws_Synchronously_BeforeAnyContext()
    {
        (EfAuditReader<AuditTestContext> reader, TestContextFactory factory) = Unused();
        using TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled);

        foreach (Action call in new Action[]
        {
            () => reader.ReadRowAsync("tenant-a", "evt-1", Token),
            () => reader.ReadEventAsync("tenant-a", "evt-1", Token),
            () => reader.ReadRowsByOperationAsync("tenant-a", "op-1", cancellationToken: Token),
            () => reader.ReadEventsByTimeAsync("tenant-a", From, From.AddDays(1), cancellationToken: Token),
        })
        {
            Assert.Throws<InvalidOperationException>(call);
        }

        Assert.AreEqual(0, factory.Creates);
    }

    private async Task AssertMisconfiguredAsync<TContext>(EfAuditReader<TContext> reader)
        where TContext : DbContext
    {
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadRowAsync("tenant-a", Canary, Token));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadEventAsync("tenant-a", Canary, Token));
        InvalidOperationException page = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadRowsByOperationAsync("tenant-a", Canary, cancellationToken: Token));
        Assert.DoesNotContain(Canary, page.Message);
        Assert.AreEqual(0, reader.InFlightReads, "a throw gives the admission back");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextThatAlreadyHasATransaction_IsRejected()
    {
        await using SqliteReadHost host = new();
        TestContextFactory factory = host.NewFactory();
        factory.OnCreated = context => context.Database.BeginTransaction();

        await AssertMisconfiguredAsync(ReadHost.Reader(factory));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnotherProvider_AModelWithoutTheEntity_AndNoProvider_AreRejected()
    {
        await using SqliteReadHost host = new();

        await AssertMisconfiguredAsync(ReadHost.Reader(host.NewFactory(b => b.ReplaceService<IDatabaseProvider, RenamedProvider>())));
        await AssertMisconfiguredAsync(new EfAuditReader<UnmappedContext>(
            new Factory<UnmappedContext>(() => new(new DbContextOptionsBuilder<UnmappedContext>().UseSqlite(host.ConnectionString).Options)),
            new EfAuditReaderOptions()));
        await AssertMisconfiguredAsync(new EfAuditReader<UnmappedContext>(
            new Factory<UnmappedContext>(() => new(new DbContextOptionsBuilder<UnmappedContext>().Options)),
            new EfAuditReaderOptions()));
    }

    // The reader's own commands would apply neither, so a host that maps one must be told rather than read past it.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AQueryFilterOrAValueConverterOnTheAuditEntity_IsRejected()
    {
        await using SqliteReadHost host = new();

        await AssertMisconfiguredAsync(ReadHost.Reader(host.NewFactory(b => b.ReplaceService<IModelCustomizer, FilterCustomizer>())));
        await AssertMisconfiguredAsync(ReadHost.Reader(host.NewFactory(b => b.ReplaceService<IModelCustomizer, ConverterCustomizer>())));
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }

    private sealed class FilterCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<Web3AuditRecord>().HasQueryFilter(r => r.Producer != "hidden");
        }
    }

    private sealed class ConverterCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<Web3AuditRecord>().Property(r => r.Record).HasConversion(new ValueConverter<string, string>(v => v, v => v));
        }
    }
}
