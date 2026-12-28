using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The shape of <c>web3_audit_events</c> as EF Core sees it (table, key, index, columns, types, lengths) and what staging does.
/// The schema table in <c>docs/ef-writer.md</c> is compared with <see cref="ExpectedColumns"/>, so a host that writes provider
/// migrations from the page gets what these tests pin.
/// </summary>
[TestClass]
public sealed class EfModelTests
{
    /// <summary>One column: the CLR property, the column, the CLR type, nullability, maximum length and whether the width is fixed.</summary>
    internal sealed record Column(string Property, string Name, Type ClrType, bool Nullable, int? MaxLength, bool Fixed = false);

    internal static readonly Column[] ExpectedColumns =
    [
        new(nameof(Web3AuditRecord.Scope), "scope", typeof(string), false, 64),
        new(nameof(Web3AuditRecord.EventId), "event_id", typeof(string), false, 64),
        new(nameof(Web3AuditRecord.Producer), "producer", typeof(string), false, 64),
        new(nameof(Web3AuditRecord.OperationId), "operation_id", typeof(string), false, 64),
        new(nameof(Web3AuditRecord.ItemOrdinal), "item_ordinal", typeof(int), false, null),
        new(nameof(Web3AuditRecord.AttemptId), "attempt_id", typeof(string), false, 64),
        new(nameof(Web3AuditRecord.Kind), "kind", typeof(string), false, 16),
        new(nameof(Web3AuditRecord.ObservedAtUnixMilliseconds), "observed_at_ms", typeof(long), false, null),
        new(nameof(Web3AuditRecord.ParentEventId), "parent_event_id", typeof(string), true, 64),
        new(nameof(Web3AuditRecord.Disposition), "disposition", typeof(string), true, 16),
        new(nameof(Web3AuditRecord.Outcome), "outcome", typeof(string), true, 16),
        new(nameof(Web3AuditRecord.ActionWithheld), "action_withheld", typeof(bool), false, null),
        new(nameof(Web3AuditRecord.ContentFingerprint), "content_fingerprint", typeof(string), false, 16, Fixed: true),
        new(nameof(Web3AuditRecord.SchemaVersion), "schema_version", typeof(int), false, null),
        new(nameof(Web3AuditRecord.Record), "record", typeof(string), false, null),
    ];

    // The design-time model has the relational names and the index and key names. No database is touched.
    private static IEntityType Entity()
    {
        using AuditTestContext context = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite("Data Source=unused.db").Options);
        return context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Web3AuditRecord))!;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEntity_IsMappedToTheTableWeb3AuditEvents_WithNoSchema()
    {
        IEntityType entity = Entity();

        Assert.AreEqual("web3_audit_events", entity.GetTableName());
        Assert.IsNull(entity.GetSchema());
        Assert.IsNull(entity.FindAnnotation(RelationalAnnotationNames.ViewName), "the entity maps to a table only");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ThePrimaryKey_IsScopeThenEventId()
    {
        IKey key = Entity().FindPrimaryKey()!;

        CollectionAssert.AreEqual(new[] { nameof(Web3AuditRecord.Scope), nameof(Web3AuditRecord.EventId) }, key.Properties.Select(p => p.Name).ToArray());
        Assert.AreEqual("pk_web3_audit_events", key.GetName());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSecondaryIndexes_AreTheOperationOrderAndTheTimeOrder_BothEndingInTheEventId()
    {
        IEntityType entity = Entity();

        (string? Name, string Columns, bool Unique)[] actual =
        [
            .. entity.GetIndexes()
                .Select(i => (i.GetDatabaseName(), string.Join(',', i.Properties.Select(p => p.Name)), i.IsUnique))
                .OrderBy(i => i.Item1, StringComparer.Ordinal),
        ];

        CollectionAssert.AreEqual(
            new (string?, string, bool)[]
            {
                ("ix_web3_audit_events_scope_observed_event", "Scope,ObservedAtUnixMilliseconds,EventId", false),
                ("ix_web3_audit_events_scope_operation_item_event", "Scope,OperationId,ItemOrdinal,EventId", false),
            },
            actual);
        Assert.IsTrue(entity.GetIndexes().All(i => i.IsDescending is null && i.GetFilter() is null), "ascending, and over every row");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheColumns_AreExactlyTheDocumentedOnes_WithTheirNamesTypesNullabilityAndLengths()
    {
        IEntityType entity = Entity();

        CollectionAssert.AreEquivalent(
            ExpectedColumns.Select(c => c.Property).ToArray(),
            entity.GetProperties().Select(p => p.Name).ToArray(),
            "every mapped property is documented and every documented column is mapped");
        StoreObjectIdentifier table = StoreObjectIdentifier.Table("web3_audit_events");
        foreach (Column expected in ExpectedColumns)
        {
            IProperty property = entity.FindProperty(expected.Property)!;
            Assert.AreEqual(expected.Name, property.GetColumnName(table), expected.Property);
            Assert.AreEqual(expected.ClrType, property.ClrType.IsGenericType ? Nullable.GetUnderlyingType(property.ClrType) : property.ClrType, expected.Property);
            Assert.AreEqual(expected.Nullable, property.IsNullable, expected.Property + " nullability");
            Assert.AreEqual(expected.MaxLength, property.GetMaxLength(), expected.Property + " max length");
            Assert.AreEqual(expected.Fixed, property.IsFixedLength(table) ?? false, expected.Property + " fixed width");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void NoColumnUsesAProviderSpecificTypeAConversionOrAProviderAnnotation()
    {
        IEntityType entity = Entity();

        foreach (IProperty property in entity.GetProperties())
        {
            Assert.IsNull(property.FindAnnotation(RelationalAnnotationNames.ColumnType), $"{property.Name} sets an explicit store type");
            Assert.IsNull(property.GetValueConverter(), $"{property.Name} has a value converter");
            Assert.IsNull(property.GetProviderClrType(), $"{property.Name} has a provider type");
            Assert.IsFalse(property.GetAnnotations().Any(a => a.Name.StartsWith("Sqlite:", StringComparison.Ordinal) || a.Name.StartsWith("Npgsql:", StringComparison.Ordinal) || a.Name.StartsWith("SqlServer:", StringComparison.Ordinal)), $"{property.Name} has a provider annotation");
            Assert.IsNull(property.GetComputedColumnSql(), property.Name);
            Assert.IsNull(property.GetDefaultValueSql(), property.Name);
            Assert.AreEqual(ValueGenerated.Never, property.ValueGenerated, $"{property.Name}: the writer supplies every value, the store generates none");
        }

        Assert.IsTrue(entity.GetProperties().All(p => p.ClrType == typeof(string) || p.ClrType == typeof(int) || p.ClrType == typeof(long) || p.ClrType == typeof(bool)), "portable scalars only");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheCreateScript_OnSqlite_IsThePortableDdlTheDocumentationDescribes()
    {
        using AuditTestContext context = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite("Data Source=unused.db").Options);

        string script = context.Database.GenerateCreateScript();

        foreach (string expected in new[]
        {
            "CREATE TABLE \"web3_audit_events\"",
            "\"scope\" TEXT NOT NULL",
            "\"event_id\" TEXT NOT NULL",
            "\"producer\" TEXT NOT NULL",
            "\"operation_id\" TEXT NOT NULL",
            "\"item_ordinal\" INTEGER NOT NULL",
            "\"attempt_id\" TEXT NOT NULL",
            "\"kind\" TEXT NOT NULL",
            "\"observed_at_ms\" INTEGER NOT NULL",
            "\"parent_event_id\" TEXT NULL",
            "\"disposition\" TEXT NULL",
            "\"outcome\" TEXT NULL",
            "\"action_withheld\" INTEGER NOT NULL",
            "\"content_fingerprint\" TEXT NOT NULL",
            "\"schema_version\" INTEGER NOT NULL",
            "\"record\" TEXT NOT NULL",
            "CONSTRAINT \"pk_web3_audit_events\" PRIMARY KEY (\"scope\", \"event_id\")",
            "CREATE INDEX \"ix_web3_audit_events_scope_operation_item_event\" ON \"web3_audit_events\" (\"scope\", \"operation_id\", \"item_ordinal\", \"event_id\")",
            "CREATE INDEX \"ix_web3_audit_events_scope_observed_event\" ON \"web3_audit_events\" (\"scope\", \"observed_at_ms\", \"event_id\")",
        })
        {
            Assert.Contains(expected, script, "the create script lacks: " + expected);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AddWeb3Auditing_AppliesTheConfiguration_ReturnsTheBuilder_AndRejectsNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => Web3AuditModelBuilderExtensions.AddWeb3Auditing(null!));

        ModelBuilder builder = new();
        Assert.AreSame(builder, builder.AddWeb3Auditing());
        Assert.IsNotNull(builder.Model.FindEntityType(typeof(Web3AuditRecord)));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AModelThatNeverCallsAddWeb3Auditing_HasNoAuditTable()
    {
        using UnmappedContext context = new(new DbContextOptionsBuilder<UnmappedContext>().UseSqlite("Data Source=unused.db").Options);

        Assert.IsNull(context.Model.FindEntityType(typeof(Web3AuditRecord)), "the table is added only by the explicit extension, never by convention");
    }

    // ---- the row ----

    [TestMethod]
    [Timeout(60_000)]
    public void TheRow_RepeatsTheIdentityTimeKindAndFilters_ForADecision()
    {
        Web3AuditEvent entry = (EventSpec.Decision() with { ItemOrdinal = 3, ActionWithheld = true, Disposition = AuditDisposition.Deny, ParentEventId = "evt-parent" }).Build();

        Web3AuditRecord row = StageAndGet(entry);

        Assert.AreEqual("tenant-a", row.Scope);
        Assert.AreEqual("evt-0001", row.EventId);
        Assert.AreEqual("security.engine", row.Producer);
        Assert.AreEqual("op-0001", row.OperationId);
        Assert.AreEqual(3, row.ItemOrdinal);
        Assert.AreEqual("attempt-1", row.AttemptId);
        Assert.AreEqual("decision", row.Kind);
        Assert.AreEqual(EventSpec.Observed.ToUnixTimeMilliseconds(), row.ObservedAtUnixMilliseconds);
        Assert.AreEqual("evt-parent", row.ParentEventId);
        Assert.AreEqual("deny", row.Disposition);
        Assert.IsNull(row.Outcome);
        Assert.IsTrue(row.ActionWithheld);
        Assert.AreEqual(Web3AuditEvent.CurrentSchemaVersion, row.SchemaVersion);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheRow_CarriesTheCanonicalNamesForEveryKindDispositionAndOutcome()
    {
        foreach (Web3AuditEventKind kind in new[] { Web3AuditEventKind.Verification, Web3AuditEventKind.Decision, Web3AuditEventKind.Outcome })
        {
            Web3AuditEvent entry = kind switch
            {
                Web3AuditEventKind.Verification => EventSpec.Verification().Build(),
                Web3AuditEventKind.Decision => EventSpec.Decision().Build(),
                _ => EventSpec.Outcome().Build(),
            };
            Assert.AreEqual(kind.ToString().ToLowerInvariant(), StageAndGet(entry).Kind);
        }

        (AuditDisposition Value, string Name)[] dispositions =
            [(AuditDisposition.Allow, "allow"), (AuditDisposition.Deny, "deny"), (AuditDisposition.Review, "review"), (AuditDisposition.Unknown, "unknown")];
        foreach ((AuditDisposition value, string name) in dispositions)
        {
            Assert.AreEqual(name, StageAndGet((EventSpec.Decision() with { Disposition = value }).Build()).Disposition);
        }

        Assert.AreEqual("notRun", StageAndGet((EventSpec.Verification() with { Disposition = AuditDisposition.NotRun }).Build()).Disposition);
        Assert.IsNull(StageAndGet(EventSpec.Verification().Build()).Disposition, "a verification without a disposition stores null");

        (AuditObservedOutcome Value, string Name)[] outcomes =
            [(AuditObservedOutcome.NotDispatched, "notDispatched"), (AuditObservedOutcome.Succeeded, "succeeded"), (AuditObservedOutcome.Failed, "failed"), (AuditObservedOutcome.Unknown, "unknown")];
        foreach ((AuditObservedOutcome value, string name) in outcomes)
        {
            Assert.AreEqual(name, StageAndGet((EventSpec.Outcome() with { ObservedOutcome = value }).Build()).Outcome);
        }

        Assert.IsNull(StageAndGet(EventSpec.Decision().Build()).Outcome, "an event without an outcome stores null");
        Assert.IsNull(StageAndGet(EventSpec.Decision().Build()).ParentEventId);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheRecordColumn_IsTheCanonicalRecordExactly_ForRandomAndMaximalEvents()
    {
        TestEnv.RequireNonAsciiIdentifiers(); // the random and maximal events use non-ASCII identifiers
        foreach (Web3AuditEvent entry in RandomEvents.Generate(300, seed: 7).Append(MaximalEvents.Spec().Build()).Append(EventSpec.Smallest().Build()))
        {
            string record = StageAndGet(entry).Record;

            Assert.AreEqual(ReferenceEncoder.Encode(entry), record, "the record is what the independent reference encoder produces");
            Assert.AreEqual(entry.GetCanonicalEncodedSize(), Encoding.UTF8.GetByteCount(record));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheRecordColumn_KeepsNonAsciiTextExactly()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent entry = (EventSpec.Decision() with { Scope = "mandant\u00fc", EventId = "ereignis-\u6f22\u5b57", RequestReference = "ref:\u0434\u0430" }).Build();

        Web3AuditRecord row = StageAndGet(entry);

        Assert.AreEqual(ReferenceEncoder.Encode(entry), row.Record);
        Assert.AreEqual("mandant\u00fc", row.Scope);
        Assert.AreEqual("ereignis-\u6f22\u5b57", row.EventId);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheFingerprint_IsSixteenLowerCaseHexCharacters_AndEqualsTheEventsFingerprint()
    {
        TestEnv.RequireNonAsciiIdentifiers(); // the random and maximal events use non-ASCII identifiers
        int withLeadingZero = 0;
        foreach (Web3AuditEvent entry in RandomEvents.Generate(400, seed: 11))
        {
            string text = StageAndGet(entry).ContentFingerprint;

            Assert.IsTrue(Regex.IsMatch(text, "^[0-9a-f]{16}$"), text);
            Assert.AreEqual(entry.ContentFingerprint, ulong.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            Assert.AreEqual(Fnv.Hash64(Encoding.UTF8.GetBytes(StageAndGet(entry).Record)), entry.ContentFingerprint, "the fingerprint is FNV-1a over the record");
            if (text[0] == '0')
            {
                withLeadingZero++;
            }
        }

        Assert.IsGreaterThan(0, withLeadingZero, "the sample must include a fingerprint that needs zero padding, or the width is not tested");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EveryTextValueOfAValidEvent_FitsItsColumnLength()
    {
        TestEnv.RequireNonAsciiIdentifiers(); // the random and maximal events use non-ASCII identifiers
        // The widest valid event: every identifier at the 64-byte limit (so at most 64 characters).
        Web3AuditRecord row = StageAndGet(MaximalEvents.Spec().Build());
        StoreObjectIdentifier table = StoreObjectIdentifier.Table("web3_audit_events");
        IEntityType entity = Entity();

        foreach (IProperty property in entity.GetProperties().Where(p => p.ClrType == typeof(string) && p.GetMaxLength() is not null))
        {
            string? value = (string?)typeof(Web3AuditRecord).GetProperty(property.Name)!.GetValue(row);
            if (value is not null)
            {
                Assert.IsLessThanOrEqualTo(property.GetMaxLength()!.Value, value.Length, $"{property.GetColumnName(table)} is {value.Length} characters");
            }
        }
    }

    // ---- staging ----

    [TestMethod]
    [Timeout(60_000)]
    public void Staging_TracksOneAddedRow_AndSavesNothing()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        Web3AuditEvent entry = TestEvents.Numbered(1);

        context.StageWeb3Audit(entry);

        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry tracked = Assert.ContainsSingle(context.ChangeTracker.Entries());
        Assert.AreEqual(EntityState.Added, tracked.State);
        Assert.IsInstanceOfType<Web3AuditRecord>(tracked.Entity);
        Assert.AreEqual(0, file.RowCount(), "staging never saves");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Staging_ReturnsNothing_SoItCanNeverYieldAReceipt()
    {
        Assert.AreEqual(typeof(void), typeof(Web3AuditDbContextExtensions).GetMethod(nameof(Web3AuditDbContextExtensions.StageWeb3Audit))!.ReturnType);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheRowIsStoredWhenTheCallerSavesChanges()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);

        using (AuditTestContext context = file.NewFactory().CreateDbContext())
        {
            context.StageWeb3Audit(entry);
            context.SaveChanges();
        }

        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(file.Records(entry.Scope, entry.EventId)));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnOuterRollback_DiscardsStagedAuditRowsWithTheBusinessRows()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);

        using (AuditTestContext context = file.NewFactory().CreateDbContext())
        {
            using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = context.Database.BeginTransaction();
            context.Set<BusinessRow>().Add(new BusinessRow { Id = 1, Name = "order" });
            context.StageWeb3Audit(entry);
            context.SaveChanges();
            transaction.Rollback();
        }

        Assert.AreEqual(0, file.RowCount(), "the rollback discards the audit row: staged evidence is not committed evidence");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ACommittedOuterTransaction_StoresTheAuditRowWithTheBusinessRow()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);

        using (AuditTestContext context = file.NewFactory().CreateDbContext())
        {
            using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = context.Database.BeginTransaction();
            context.Set<BusinessRow>().Add(new BusinessRow { Id = 1, Name = "order" });
            context.StageWeb3Audit(entry);
            context.SaveChanges();
            transaction.Commit();
        }

        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Staging_HasNoPerEventLimit_ThatBelongsToAWriter()
    {
        TestEnv.RequireNonAsciiIdentifiers(); // the random and maximal events use non-ASCII identifiers
        using SqliteFile file = new SqliteFile().CreateSchema();
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        Web3AuditEvent big = MaximalEvents.Spec().Build();
        Assert.IsGreaterThan(OutcomeBattery.RecommendedMaxEventBytes, big.GetCanonicalEncodedSize(), "the event is larger than the limit a small writer would impose");

        context.StageWeb3Audit(big);
        context.SaveChanges();

        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void StagingTheSameKeyTwiceOnOneContext_Throws_AndAnotherScopeIsAnotherKey()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        context.StageWeb3Audit(TestEvents.Numbered(1));

        Assert.ThrowsExactly<InvalidOperationException>(() => context.StageWeb3Audit(TestEvents.Numbered(1)));

        using AuditTestContext other = file.NewFactory().CreateDbContext();
        other.StageWeb3Audit(TestEvents.Numbered(1));
        other.StageWeb3Audit(TestEvents.Numbered(1, scope: "tenant-b"));
        other.SaveChanges();
        Assert.AreEqual(2, file.RowCount(), "the key is the scope and the event ID together");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Staging_RejectsNullArguments_AndAContextWithoutTheMapping()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        using UnmappedContext unmapped = new(new DbContextOptionsBuilder<UnmappedContext>().UseSqlite("Data Source=unused.db").Options);

        Assert.ThrowsExactly<ArgumentNullException>(() => Web3AuditDbContextExtensions.StageWeb3Audit(null!, TestEvents.Numbered(1)));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.StageWeb3Audit(null!));
        Assert.ThrowsExactly<InvalidOperationException>(() => unmapped.StageWeb3Audit(TestEvents.Numbered(1)));
    }

    private static Web3AuditRecord StageAndGet(Web3AuditEvent entry)
    {
        using AuditTestContext context = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite("Data Source=unused.db").Options);
        context.StageWeb3Audit(entry);
        return (Web3AuditRecord)Assert.ContainsSingle(context.ChangeTracker.Entries()).Entity;
    }
}
