using System.Globalization;
using System.Reflection;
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
        IIndex index = Assert.ContainsSingle(entity.GetIndexes());
        string KeyColumns(IReadOnlyList<IProperty> properties) => "(" + string.Join(", ", properties.Select(p => "`" + p.GetColumnName(table) + "`")) + ")";

        Assert.Contains($"`{entity.GetTableName()}`", page);
        Assert.Contains($"**Primary key** `{key.GetName()}`: {KeyColumns(key.Properties)}", page);
        Assert.Contains($"**One secondary index** `{index.GetDatabaseName()}`: {KeyColumns(index.Properties)}", page);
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
                string constantName = System.Text.RegularExpressions.Regex.Match(cell, @"`(?<name>Default\w+)`").Groups["name"].Value;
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
    public void TheEfPage_ListsTheTwoRuntimePackages_AndTheRoadmapItemsItLinksTo()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "ef-writer.md"));
        string roadmap = File.ReadAllText(Path.Combine(Root, "docs", "agents", "roadmap.md"));

        Assert.Contains("`Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational`", page);
        Assert.Contains("minimum versions (10.0.15) with no upper bound", page);
        foreach (string item in new[] { "R-15", "R-16", "R-17", "R-18", "R-19", "R-20" })
        {
            Assert.Contains($"- **{item} ", roadmap, $"the roadmap must define {item}");
        }
    }
}
