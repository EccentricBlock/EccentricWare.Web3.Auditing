using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

// The checks of docs/ef-writer.md: the tables that restate the EF Core model, the options and the receipts are compared with code,
// so a host that writes migrations from the page gets the schema the tests pin. Prose is not checked.
public sealed partial class DocumentationTests
{
    private static IEntityType AuditEntity()
    {
        using AuditTestContext context = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite("Data Source=unused.db").Options);
        return context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Web3AuditRecord))!;
    }

    [TestMethod]
    public void TheEfSchemaTable_ListsExactlyTheModelsColumns_WithTheirTypesNullabilityAndLengths()
    {
        List<string[]> rows = TableRows("docs/ef-writer.md", "| Column | Property | Type | Nullable | Length |");
        IEntityType entity = AuditEntity();
        StoreObjectIdentifier table = StoreObjectIdentifier.Table("web3_audit_events");

        CollectionAssert.AreEquivalent(
            entity.GetProperties().Select(p => p.Name).ToArray(),
            rows.Select(r => r[1].Trim('`')).ToArray(),
            "the schema table must list exactly the mapped properties");
        foreach (string[] row in rows)
        {
            IProperty property = entity.FindProperty(row[1].Trim('`'))!;
            Assert.AreEqual(property.GetColumnName(table), row[0].Trim('`'), $"the column of {property.Name}");

            Type clr = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            string typeName = clr == typeof(string) ? "string" : clr == typeof(int) ? "int" : clr == typeof(long) ? "long" : clr == typeof(bool) ? "bool" : clr.Name;
            Assert.AreEqual(typeName, row[2].Trim('`'), $"the type of {property.Name}");
            Assert.AreEqual(property.IsNullable ? "yes" : "no", row[3], $"the nullability of {property.Name}");

            string expectedLength = property.GetMaxLength() is int length
                ? length.ToString(CultureInfo.InvariantCulture) + ((property.IsFixedLength(table) ?? false) ? " (fixed)" : string.Empty)
                : property.ClrType == typeof(string) ? "unbounded" : "n/a";
            Assert.AreEqual(expectedLength, row[4], $"the length of {property.Name}");
        }
    }

    [TestMethod]
    public void TheEfPage_NamesTheTableTheKeyAndTheIndex_ExactlyAsTheModelHasThem()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "ef-writer.md"));
        IEntityType entity = AuditEntity();
        StoreObjectIdentifier table = StoreObjectIdentifier.Table("web3_audit_events");
        IKey key = entity.FindPrimaryKey()!;
        IIndex[] indexes = [.. entity.GetIndexes()];
        string KeyColumns(IReadOnlyList<IProperty> properties) => "(" + string.Join(", ", properties.Select(p => "`" + p.GetColumnName(table) + "`")) + ")";

        Assert.Contains($"`{entity.GetTableName()}`", page);
        Assert.Contains($"**Primary key** `{key.GetName()}`: {KeyColumns(key.Properties)}", page);
        Assert.HasCount(2, indexes);
        foreach (IIndex index in indexes)
        {
            Assert.Contains($"**Secondary index** `{index.GetDatabaseName()}`: {KeyColumns(index.Properties)}", page);
        }
    }

    // The newest provider on nuget.org can be for a later .NET, so the page gives the version that the tests run.
    [TestMethod]
    public void TheSqliteProviderVersionTheEfPageGives_IsTheOneTheTestsUse()
    {
        string pinned = Regex.Match(
            File.ReadAllText(Path.Combine(Root, "Directory.Packages.props")),
            "Include=\"Microsoft\\.EntityFrameworkCore\\.Sqlite\" Version=\"(?<version>[^\"]+)\"").Groups["version"].Value;

        Assert.AreNotEqual(string.Empty, pinned);
        Assert.Contains($"dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version {pinned}\n", File.ReadAllText(Path.Combine(Root, "docs", "ef-writer.md")).ReplaceLineEndings("\n"));
    }

    // The two sets of figures on the performance page are recomputed from the raw files: bytes a row above the primary key alone.
    [TestMethod]
    [DataRow("read-path-index-cost.txt", "457 B and 274 B")]
    [DataRow("read-path-index-cost-long-ids.txt", "704 B of WAL and 393 B of index a row")]
    public void TheIndexWriteCosts_ThePerformancePageStates_AreTheOnesInTheRawFiles(string file, string stated)
    {
        string raw = File.ReadAllText(Path.Combine(Root, "docs", "performance-data", file));
        double Median(string set, string field)
        {
            double[] values = [.. Regex.Matches(raw, $@"set={set} .*?{field}=(\d+)").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Order()];
            Assert.HasCount(3, values, $"{file}: three rounds of {set}");
            return values[1];
        }

        long wal = (long)Math.Round((Median("schema", "wal_bytes") - Median("pk_only", "wal_bytes")) / 500_000);
        long index = (long)Math.Round((Median("schema", "index_bytes") - Median("pk_only", "index_bytes")) / 500_000);
        string page = File.ReadAllText(Path.Combine(Root, "docs", "performance.md"));

        Assert.Contains(stated, page);
        CollectionAssert.AreEqual(
            new[] { wal, index },
            Regex.Matches(stated, @"\d+(?= B)").Select(m => long.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray());
    }

    [TestMethod]
    public void TheEfSettingsTable_ListsEveryOptionWithItsTypeAndDefault()
    {
        List<string[]> rows = TableRows("docs/ef-writer.md", "| Setting | Type | Default | Rule |");
        PropertyInfo[] properties = [.. typeof(EfAuditWriterOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)];
        EfAuditWriterOptions defaults = new();

        CollectionAssert.AreEquivalent(
            properties.Select(p => p.Name).ToArray(),
            rows.Select(r => r[0].Trim('`')).ToArray(),
            "the settings table must list exactly the public settings");
        foreach (string[] row in rows)
        {
            PropertyInfo property = typeof(EfAuditWriterOptions).GetProperty(row[0].Trim('`'))!;
            NullabilityState nullability = new NullabilityInfoContext().Create(property).ReadState;
            string typeName = (property.PropertyType == typeof(string) ? "string" : property.PropertyType == typeof(int) ? "int" : property.PropertyType == typeof(bool) ? "bool" : property.PropertyType.Name)
                + (nullability == NullabilityState.Nullable ? "?" : string.Empty);
            Assert.AreEqual(typeName, row[1].Trim('`'), $"the documented type of {property.Name}");

            object? actual = property.GetValue(defaults);
            string cell = row[2];
            if (cell == "`null`")
            {
                Assert.IsNull(actual, $"{property.Name} defaults to null");
            }
            else if (cell == "`false`")
            {
                Assert.IsFalse((bool)actual!, $"{property.Name} defaults to false");
            }
            else
            {
                string constantName = Regex.Match(cell, @"`(?<name>Default\w+)`").Groups["name"].Value;
                long constant = Convert.ToInt64(typeof(EfAuditWriterOptions).GetField(constantName, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue(), CultureInfo.InvariantCulture);
                object expected = actual is TimeSpan ? TimeSpan.FromSeconds(constant) : Convert.ChangeType(constant, property.PropertyType, CultureInfo.InvariantCulture);
                Assert.AreEqual(expected, actual, $"{property.Name} defaults to {constantName}");
                Assert.AreEqual(actual is TimeSpan, cell.EndsWith("seconds", StringComparison.Ordinal), $"{property.Name}: only the timeouts are documented in seconds");
            }
        }
    }

    [TestMethod]
    public void TheEfReceiptTable_ListsOnlyCoherentPairs_AndEveryPairTheWriterCanReturn_AndCommittedOnlyWithVerifiedDurability()
    {
        List<string[]> rows = TableRows("docs/ef-writer.md", "| Status | Reason | Stored by this append? | When |");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        List<(AuditReceiptStatus, AuditReceiptReason)> pairs = [];

        foreach (string[] row in rows)
        {
            AuditReceiptStatus status = Enum.Parse<AuditReceiptStatus>(row[0], ignoreCase: true);
            AuditReceiptReason reason = Enum.Parse<AuditReceiptReason>(row[1].Trim('`'));
            _ = new AuditReceipt(status, reason, "w", entry); // throws for an incoherent pair
            pairs.Add((status, reason));
            if (status == AuditReceiptStatus.Committed)
            {
                Assert.Contains("durability is verified", row[3], "a COMMITTED row must say that durability is verified");
            }
        }

        CollectionAssert.AreEquivalent(
            new[]
            {
                (AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry),
                (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry),
                (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict),
                (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge), (AuditReceiptStatus.Failed, AuditReceiptReason.Saturated),
                (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (AuditReceiptStatus.Unknown, AuditReceiptReason.None),
            },
            pairs,
            "the table lists each outcome the writer can return, and no other");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfPage_ListsTheThreeRuntimePackages_AndTheRoadmapItemsItLinksTo()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "ef-writer.md"));
        string roadmap = File.ReadAllText(Path.Combine(Root, "docs", "agents", "roadmap.md"));

        int start = page.IndexOf("## Dependencies and Native AOT", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, "the page must have its dependencies section");
        int end = page.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        string dependencies = end < 0 ? page[start..] : page[start..end];
        foreach (string package in new[] { "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational", "Microsoft.Extensions.Logging.Abstractions" })
        {
            Assert.Contains($"`{package}`", dependencies);
        }

        Assert.Contains("minimum versions (10.0.15) with no upper bound", page);
        foreach (string item in new[] { "R-15", "R-16", "R-17", "R-18", "R-19", "R-20" })
        {
            Assert.Contains($"- **{item} ", roadmap, $"the roadmap must define {item}");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheMigrationsPage_ShowsEveryMigrationSample_AndLinksBothScripts()
    {
        // That each block is the compiled region is EveryCSharpBlock's check; this one is that the page shows them all.
        string page = File.ReadAllText(Path.Combine(Root, "docs", "migrations.md"));
        string source = File.ReadAllText(Path.Combine(Root, "test", "EccentricWare.Web3.Auditing.Tests", "Documentation", "EfMigrationSample.cs"));

        string[] regions = [.. SampleRegion().Matches(source).Select(m => m.Groups["name"].Value)];
        string[] shown = [.. Regex.Matches(page, @"<!-- migration-sample: (?<name>\S+) -->").Select(m => m.Groups["name"].Value)];

        CollectionAssert.AreEqual(new[] { "ef-migration", "ef-migration-schema" }, regions);
        CollectionAssert.AreEqual(regions, shown);
        foreach (string script in new[] { AuditSqlScripts.SqlitePath, AuditSqlScripts.PostgresPath })
        {
            Assert.Contains($"]({script["docs/".Length..]})", page, "the page links the script");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfDurabilityTable_NamesExactlyTheSettingsTheWriterTreatsAsDurableOnPostgreSql()
    {
        List<string[]> rows = TableRows("docs/ef-writer.md", "| Provider | A successful save is COMMITTED when | Otherwise |");
        CollectionAssert.AreEqual(new[] { "SQLite", "PostgreSQL with `StrictDurabilityCheck`", "PostgreSQL by default, and any other provider" }, rows.Select(r => r[0]).ToArray());
        string committed = rows[1][1];
        string otherwise = rows[1][2];

        Assert.Contains("in the transaction that saves", committed);
        foreach (string value in new[] { "on", "local", "remote_write", "remote_apply", "off" })
        {
            bool durable = PostgresSave.IsDurable(value, "on", "on");
            Assert.AreEqual(durable, committed.Contains($"`{value}`", StringComparison.Ordinal), $"synchronous_commit '{value}' in the COMMITTED column");
        }

        foreach (string setting in new[] { "synchronous_commit", "fsync", "full_page_writes" })
        {
            Assert.Contains($"`{setting}`", committed);
            Assert.Contains($"`{setting}`", otherwise);
        }

        Assert.IsFalse(PostgresSave.IsDurable("on", "off", "on") || PostgresSave.IsDurable("on", "on", "off"), "each of the two must be on");
        Assert.Contains("`AssertDurableCommit` is ignored", otherwise);
        Assert.Contains("`AssertDurableCommit` is `true`", rows[2][1], "without the option only the host's assertion commits");
    }

    [TestMethod]
    public void TheEfDurabilityTable_NamesExactlyTheJournalModesTheWriterTreatsAsCrashSafe()
    {
        List<string[]> rows = TableRows("docs/ef-writer.md", "| Provider | A successful save is COMMITTED when | Otherwise |");
        string[] sqlite = Assert.ContainsSingle(rows.Where(r => r[0] == "SQLite").ToArray());
        string committed = sqlite[1];
        string otherwise = sqlite[2];

        Assert.Contains("`PRAGMA journal_mode`", committed);
        Assert.Contains("`PRAGMA synchronous` is 2 (`FULL`) or 3 (`EXTRA`)", committed);
        Assert.Contains("and in `delete` mode only 3", committed);
        Assert.Contains("`synchronous` of `FULL` with a `delete` journal", otherwise);
        Assert.Contains("the audit table is in that main database", committed);
        Assert.Contains("only in an attached database", otherwise);
        Assert.Contains("`TEMP` table or view of the same name", otherwise);
        foreach (string mode in new[] { "delete", "truncate", "persist", "wal", "memory", "off" })
        {
            bool safe = EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(mode);
            Assert.AreEqual(safe, committed.Contains($"`{mode}`", StringComparison.Ordinal), $"'{mode}' in the COMMITTED column");
            if (!safe)
            {
                Assert.Contains($"`{mode}`", otherwise, $"'{mode}' must be listed as ACCEPTED");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheReadStatusTable_ListsEveryStatusAReadCanReturn()
    {
        string[] documented = [.. TableRows("docs/reads.md", "| Status | Meaning |").Select(r => r[0].Trim('`'))];

        CollectionAssert.AreEqual(
            Enum.GetNames<AuditReadStatus>().Where(n => n != nameof(AuditReadStatus.Unspecified)).ToArray(), documented);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheReadSettingsTable_ListsEveryOptionWithItsDefaultAndBounds()
    {
        List<string[]> rows = TableRows("docs/reads.md", "| Setting | Type | Default | Rule |");
        PropertyInfo[] properties = typeof(EfAuditReaderOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        EfAuditReaderOptions defaults = new();

        CollectionAssert.AreEquivalent(properties.Select(p => p.Name).ToArray(), rows.Select(r => r[0].Trim('`')).ToArray());
        foreach (string[] row in rows)
        {
            PropertyInfo property = typeof(EfAuditReaderOptions).GetProperty(row[0].Trim('`'))!;
            bool nullable = new NullabilityInfoContext().Create(property).ReadState == NullabilityState.Nullable;
            Assert.AreEqual((property.PropertyType == typeof(int) ? "int" : property.PropertyType.Name) + (nullable ? "?" : string.Empty), row[1].Trim('`'), property.Name);
            object? value = property.GetValue(defaults);
            if (row[2] == "`null`")
            {
                Assert.IsNull(value, property.Name);
                continue;
            }

            string constant = row[2].Trim('`').Split(' ')[0].Trim('`');
            long documented = ReadConstant("EfAuditReaderOptions." + constant);
            Assert.AreEqual(value is TimeSpan time ? (long)time.TotalSeconds : (int)value!, documented, property.Name);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheReadsPage_NamesEveryQueryTheReaderHas_AndNoOther()
    {
        string[] documented = [.. TableRows("docs/reads.md", "| Query | Rows | Validated events | Order |").SelectMany(r => new[] { r[1].Trim('`'), r[2].Trim('`') }).Order(StringComparer.Ordinal)];
        string[] actual = [.. typeof(EfAuditReader<>).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName).Select(m => m.Name).Order(StringComparer.Ordinal)];

        CollectionAssert.AreEqual(actual, documented);
    }

    [TestMethod]
    public void TheEfPage_DoesNotCallNormalDurable_AndDoesNotPromiseThatARetryAlwaysResolves()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "ef-writer.md"));

        Assert.DoesNotContain("below FULL or NORMAL", page, "NORMAL is not durable: it is below FULL");
        Assert.Contains("below FULL (OFF or NORMAL)", page);
        Assert.DoesNotContain("A retry after UNKNOWN is safe, and resolves on the next try", page);
        Assert.Contains("A host may act only on a COMMITTED receipt", page);
        Assert.DoesNotContain("confirmation query", page, "the writer does read PRAGMAs on every SQLite write");
        Assert.Contains("A missing audit table is UNKNOWN on every write", page);
        Assert.Contains("The `record` column must store Unicode", page.Replace("**Record column encoding.** The", "The", StringComparison.Ordinal));
    }

    // SQLite's four synchronous levels, with the number PRAGMA synchronous reports for each.
    private static readonly (string Name, int Number)[] SynchronousLevels = [("OFF", 0), ("NORMAL", 1), ("FULL", 2), ("EXTRA", 3)];

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheSynchronousLevelsThePagesName_AreExactlyTheOnesThatGiveCommitted_AndTheOthersGiveAccepted()
    {
        // Derive the truth by running the writer once per level on a SQLite file, then compare every statement of the pages with it.
        List<(string Name, int Number)> committed = [];
        List<(string Name, int Number)> accepted = [];
        foreach ((string name, int number) in SynchronousLevels)
        {
            using SqliteFile file = new SqliteFile().CreateSchema();
            EfAuditWriter<AuditTestContext> writer = new(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=" + name))), new EfAuditWriterOptions());

            AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(number + 1), CancellationToken.None);

            (receipt.Status == AuditReceiptStatus.Committed ? committed : accepted).Add((name, number));
            Assert.IsTrue(receipt.Status is AuditReceiptStatus.Committed or AuditReceiptStatus.Accepted, $"synchronous {name} gave {receipt.Status}");
        }

        string committedNumbered = string.Join(" or ", committed.Select(l => $"{l.Number} (`{l.Name}`)"));
        string acceptedNumbered = string.Join(" or ", accepted.Select(l => $"{l.Number} (`{l.Name}`)"));
        int numberedStatements = 0;
        int namedStatements = 0;
        foreach (string file in DocumentFiles())
        {
            string text = File.ReadAllText(file);

            // "PRAGMA synchronous is 2 (`FULL`) or 3 (`EXTRA`)" and "of 0 (`OFF`) or 1 (`NORMAL`)": the numbered form, which must be
            // the committed pair or the accepted pair as the run found them.
            foreach (Match statement in Regex.Matches(text, @"\b\d \(`?[A-Z]+`?\)(?: or \d \(`?[A-Z]+`?\))+"))
            {
                string written = statement.Value.Replace("`", string.Empty, StringComparison.Ordinal);
                Assert.IsTrue(written == committedNumbered.Replace("`", string.Empty, StringComparison.Ordinal) || written == acceptedNumbered.Replace("`", string.Empty, StringComparison.Ordinal), $"{Relative(file)} says '{statement.Value}' but the levels that give COMMITTED are '{committedNumbered}' and those that give ACCEPTED are '{acceptedNumbered}'");
                numberedStatements++;
            }

            // "FULL or EXTRA" and "OFF or NORMAL": every pair of level names joined by "or" must be the committed pair or the accepted pair.
            foreach (Match pair in Regex.Matches(text, @"\b(?<a>OFF|NORMAL|FULL|EXTRA)\b`? or `?\b(?<b>OFF|NORMAL|FULL|EXTRA)\b"))
            {
                string[] names = [pair.Groups["a"].Value, pair.Groups["b"].Value];
                bool isCommittedPair = names.Order().SequenceEqual(committed.Select(l => l.Name).Order());
                bool isAcceptedPair = names.Order().SequenceEqual(accepted.Select(l => l.Name).Order());
                Assert.IsTrue(isCommittedPair || isAcceptedPair, $"{Relative(file)} pairs '{pair.Value}' but COMMITTED is given by {string.Join(" and ", committed.Select(l => l.Name))} and ACCEPTED by {string.Join(" and ", accepted.Select(l => l.Name))}");
                namedStatements++;
            }
        }

        CollectionAssert.AreEqual(new[] { ("FULL", 2), ("EXTRA", 3) }, committed, "only FULL and EXTRA give COMMITTED on a SQLite file");
        Assert.IsGreaterThanOrEqualTo(2, numberedStatements, "the EF page and the durable-evidence page state the numbered rule");
        Assert.IsGreaterThanOrEqualTo(4, namedStatements, "the pages state the named rule in several places");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextWithNoProvider_MakesWriteAsyncThrowInvalidOperationException_ThroughTheReturnedTask()
    {
        // The errors page says that a context that cannot build its model is an exception, not a receipt. A context with no database
        // provider is the case that needs no extra package: reading its transaction or model throws outside the writer's try block.
        // Kept beside EfAuditWriterFaultTests.AContextWithNoProviderConfigured_...: both reach the same throw, but this one pins what the
        // errors page quotes (the message names the provider, and the task never completes with a receipt) on a context with a mapped model,
        // and that one pins that no resolution read follows.
        EfAuditWriter<AuditTestContext> writer = new(new TestContextFactory(_ => { }), new EfAuditWriterOptions());

        Task<AuditReceipt> task = writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask();

        Assert.IsFalse(task.IsCompletedSuccessfully, "no receipt was produced");
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => task);
        Assert.Contains("provider", error.Message);
        Assert.AreEqual(0, writer.InFlightWrites, "the slot is returned even though the write threw");
    }
}
