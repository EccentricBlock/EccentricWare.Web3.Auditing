using System.Net;
using System.Transactions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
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
        await AssertMisconfiguredAsync(MappedReader<ShadowConverter>(host));
    }

    private static EfAuditReader<MappedContext<TMapping>> MappedReader<TMapping>(SqliteReadHost host)
        where TMapping : IAuditMapping =>
        new(new MappedFactory<TMapping>(b => b.UseSqlite(host.ConnectionString)), new EfAuditReaderOptions());

    // A conversion declared by its provider type alone sits on the column's type mapping. The writer applies it and the reader's own
    // commands would not: on SQLite the stored event below would be reported as absent.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AConversionDeclaredByItsProviderTypeAlone_IsRejectedToo()
    {
        await using SqliteReadHost host = new();
        MappedFactory<ScopeAsBytes> scopeAsBytes = new(b => b.UseSqlite(host.ConnectionString).AddInterceptors(new PragmaInterceptor("synchronous=EXTRA")));
        EfAuditWriter<MappedContext<ScopeAsBytes>> writer = new(scopeAsBytes, new EfAuditWriterOptions());
        Assert.AreEqual(AuditReceiptStatus.Committed, (await writer.WriteAsync(ReadEvents.Decision("tenant-a", Canary), Token)).Status);

        await AssertMisconfiguredAsync(MappedReader<ScopeAsBytes>(host));
        await AssertMisconfiguredAsync(MappedReader<FlagAsNumber>(host));
        await AssertMisconfiguredAsync(new EfAuditReader<TextAsBytesContext>(
            new Factory<TextAsBytesContext>(() => new(new DbContextOptionsBuilder<TextAsBytesContext>().UseSqlite(host.ConnectionString).Options)),
            new EfAuditReaderOptions()));
    }

    private sealed class FlagAsNumber : IAuditMapping
    {
        public static void Map(EntityTypeBuilder<Web3AuditRecord> record) => record.Property(r => r.ActionWithheld).HasConversion<int>();
    }

    // The same by a convention for every string of the host's model.
    private sealed class TextAsBytesContext(DbContextOptions<TextAsBytesContext> options) : DbContext(options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.Properties<string>().HaveConversion<byte[]>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
    }

    // EF Core converts some types by default. A host's own properties of those types are not among the columns the reader takes, so
    // they are no reason to refuse the model.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AHostsShadowPropertiesThatEfConvertsByDefault_DoNotStopARead()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1")], Token);
        EfAuditReader<MappedContext<HostProperties>> reader = MappedReader<HostProperties>(host);

        Assert.AreEqual(AuditReadStatus.Success, (await reader.ReadEventAsync("tenant-a", "evt-1", Token)).Status);
        using AuditRowPage row = await reader.ReadRowAsync("tenant-a", "evt-1", Token);
        Assert.AreEqual((AuditReadStatus.Success, 1), (row.Status, row.Count));
        using MappedContext<HostProperties> context = new MappedFactory<HostProperties>(b => b.UseSqlite(host.ConnectionString)).CreateDbContext();
        Assert.IsTrue(context.Model.FindEntityType(typeof(Web3AuditRecord))!.GetProperties().Any(p => p.GetTypeMapping().Converter is not null), "EF Core converts none of them, so this test proves nothing");
    }

    private sealed class HostProperties : IAuditMapping
    {
        public static void Map(EntityTypeBuilder<Web3AuditRecord> record)
        {
            record.Property<DayOfWeek>("HostDay");
            record.Property<DayOfWeek?>("HostOptionalDay");
            record.Property<Uri>("HostLink");
            record.Property<IPAddress>("HostAddress");
        }
    }

    // EF Core adds no converter for the nullable form of a column's own type, so it is no conversion.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AProviderTypeThatIsTheNullableOfTheColumnsOwnType_DoesNotStopARead()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1")], Token);

        Assert.AreEqual(AuditReadStatus.Success, (await MappedReader<NullableOrdinal>(host).ReadEventAsync("tenant-a", "evt-1", Token)).Status);
    }

    private sealed class NullableOrdinal : IAuditMapping
    {
        public static void Map(EntityTypeBuilder<Web3AuditRecord> record) => record.Property(r => r.ItemOrdinal).HasConversion<int?>();
    }

    // A converter the host names is refused on any property of the entity, one of the host's own too.
    private sealed class ShadowConverter : IAuditMapping
    {
        public static void Map(EntityTypeBuilder<Web3AuditRecord> record) => record.Property<string>("HostNote").HasConversion(new ValueConverter<string, string>(v => v, v => v));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AColumnsMapping_SaysWhetherItIsConverted_WhetherOrNotCodeCanBeGenerated(bool dynamicCodeSupported)
    {
        CoreTypeMapping plain = new StringTypeMapping("TEXT", dbType: null);
        CoreTypeMapping converted = plain.WithComposedConverter(new ValueConverter<string, string>(v => v, v => v));

        Assert.IsFalse(AuditReadPlan.ColumnConverts(() => plain, typeof(string), typeof(string), dynamicCodeSupported));
        Assert.IsTrue(AuditReadPlan.ColumnConverts(() => converted, typeof(string), providerType: null, dynamicCodeSupported));
    }

    // The model holds a declared provider type, also where the mapping cannot be had: without dynamic code and a compiled model
    // generated without the Native AOT option, and in a trimmed application, where building it can fail in other ways.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ADeclaredProviderTypeOfAnotherType_IsAConversion_WithoutTheMapping(bool dynamicCodeSupported) =>
        Assert.IsTrue(AuditReadPlan.ColumnConverts(() => throw new NotSupportedException(), typeof(string), typeof(byte[]), dynamicCodeSupported));

    // Native AOT with a compiled model generated without the Native AOT option stores no mapping and none can be built. Here the
    // lookup stands in for EF Core's; EfCompiledModelTests reads with such a model in a process without dynamic code.
    [TestMethod]
    [DataRow(null)]
    [DataRow(typeof(string))]
    public void AMappingThatCannotBeBuiltWithoutDynamicCode_IsTakenAsUnconverted(Type? providerType) =>
        Assert.IsFalse(AuditReadPlan.ColumnConverts(() => throw new InvalidOperationException(), typeof(string), providerType, dynamicCodeSupported: false));

    [TestMethod]
    public void AnyOtherFailureOfAMappingLookup_IsThrownAsItIs()
    {
        InvalidOperationException withDynamicCode = new();
        NotSupportedException ofAnotherType = new();

        Assert.AreSame(withDynamicCode, Assert.ThrowsExactly<InvalidOperationException>(() => AuditReadPlan.ColumnConverts(() => throw withDynamicCode, typeof(string), providerType: null, dynamicCodeSupported: true)));
        Assert.AreSame(ofAnotherType, Assert.ThrowsExactly<NotSupportedException>(() => AuditReadPlan.ColumnConverts(() => throw ofAnotherType, typeof(string), providerType: null, dynamicCodeSupported: false)));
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
