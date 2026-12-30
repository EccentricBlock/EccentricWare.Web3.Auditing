using System.Reflection;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>The logging page against the code: its event table, its settings and its receipts.</summary>
public sealed partial class DocumentationTests
{
    private const string LoggingPage = "docs/logging.md";

    // The package's samples assume implicit usings, which do not bring in the logging types.
    [TestMethod]
    [DataRow("log-mirror")]
    [DataRow("log-warnings")]
    public void TheLoggingSamples_StateTheUsingsTheyNeed(string sample)
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "logging.md")).ReplaceLineEndings("\n");

        Assert.Contains($"<!-- sample: {sample} -->\n```csharp\nusing EccentricWare.Web3.Auditing;\nusing Microsoft.Extensions.Logging;\n", page);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheMirrorEventTable_ListsEveryLevelsIdNameLevelCategoryAndExactlyTheFieldsItEmits()
    {
        List<string[]> rows = TableRows(LoggingPage, "| Event ID | Name | Level | Category | Content | Fields |");

        Assert.HasCount(Enum.GetValues<LogMirrorContent>().Length, rows, "one row per content level");
        foreach (LogMirrorContent content in Enum.GetValues<LogMirrorContent>())
        {
            CapturingLogger log = new();
            LogMirrorAuditWriter writer = new(new LogMirrorAuditWriterOptions { LoggerFactory = log, Content = content });
            _ = await writer.WriteAsync(TestEvents.Decision("evt-1"), CancellationToken.None);
            CapturedEntry emitted = Assert.ContainsSingle(log.Entries);

            string[] row = Assert.ContainsSingle(rows.Where(r => r[4].Trim('`') == content.ToString()));
            Assert.AreEqual(emitted.Id.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), row[0], content.ToString());
            Assert.AreEqual(emitted.Id.Name, row[1].Trim('`'), content.ToString());
            Assert.AreEqual(emitted.Level.ToString(), row[2].Trim('`'), content.ToString());
            Assert.AreEqual(emitted.Category, row[3].Trim('`'), content.ToString());
            CollectionAssert.AreEqual(emitted.Fields, row[5].Split(',').Select(f => f.Trim().Trim('`')).ToArray(), content.ToString());

            // The attribute is the source of the ID, name and level.
            LoggerMessageAttribute declared = Assert.ContainsSingle(LoggingContractTests.Messages().Where(m => m.Message.EventId == emitted.Id.Id)).Message;
            Assert.AreEqual(declared.EventName, row[1].Trim('`'));
            Assert.AreEqual(declared.Level.ToString(), row[2].Trim('`'));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheWarningTable_ListsEveryWarningMessageWithItsIdNameLevelAndFields()
    {
        List<string[]> rows = TableRows(LoggingPage, "| Event ID | Name | Level | Logged by | When | Fields |");
        (string Source, string LoggedBy)[] sources = [("JsonlWriterLog", "JSONL writer"), ("EfWriterLog", "EF Core writer"), ("EfReaderLog", "Reader")];
        var declared = LoggingContractTests.Messages()
            .Where(m => m.Source != typeof(LogMirrorAuditWriter))
            .OrderBy(m => m.Message.EventId)
            .Select(m => (
                Id: m.Message.EventId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Name: m.Message.EventName,
                Level: m.Message.Level.ToString(),
                LoggedBy: sources.Single(s => s.Source == m.Source.Name).LoggedBy,
                // The fields are the method's parameters after the logger, in the order of the template.
                Fields: string.Join(", ", m.Method.GetParameters().Skip(1).Select(p => char.ToUpperInvariant(p.Name![0]) + p.Name[1..]))))
            .ToList();

        CollectionAssert.AreEqual(
            declared,
            rows.Select(r => (Id: r[0], Name: (string?)r[1].Trim('`'), Level: r[2].Trim('`'), LoggedBy: r[3], Fields: r[5].Replace("`", string.Empty, StringComparison.Ordinal))).ToList());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheMirrorSettingsTable_ListsEveryOptionWithItsTypeAndDefault()
    {
        List<string[]> rows = TableRows(LoggingPage, "| Setting | Type | Default | Rule |");
        PropertyInfo[] properties = [.. typeof(LogMirrorAuditWriterOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)];
        LogMirrorAuditWriterOptions defaults = new() { LoggerFactory = new CapturingLogger() };

        CollectionAssert.AreEquivalent(properties.Select(p => p.Name).ToArray(), rows.Select(r => r[0].Trim('`')).ToArray());
        foreach (string[] row in rows)
        {
            PropertyInfo property = typeof(LogMirrorAuditWriterOptions).GetProperty(row[0].Trim('`'))!;
            bool nullable = new NullabilityInfoContext().Create(property).ReadState == NullabilityState.Nullable;
            string typeName = (property.PropertyType == typeof(string) ? "string" : property.PropertyType.Name) + (nullable ? "?" : string.Empty);
            Assert.AreEqual(typeName, row[1].Trim('`'), property.Name);
            if (row[2] == "required")
            {
                Assert.HasCount(1, property.GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: false), property.Name);
            }
            else
            {
                Assert.AreEqual(property.GetValue(defaults)?.ToString() ?? "null", row[2].Trim('`'), property.Name);
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheMirrorReceiptTable_ListsEveryOutcomeTheWriterReturns_AndWhetherItEmits()
    {
        List<string[]> rows = TableRows(LoggingPage, "| Status | Reason | Emitted by this write? | When |");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        List<(AuditReceiptStatus, AuditReceiptReason, string)> observed = [];

        // Each situation is run, and what the logger was handed is counted.
        foreach ((CapturingLogger log, CancellationToken token) in new[]
        {
            (new CapturingLogger(), new CancellationToken(true)),
            (new CapturingLogger { MinimumLevel = LogLevel.Warning }, CancellationToken.None),
            (new CapturingLogger { ThrowOnLog = new InvalidOperationException() }, CancellationToken.None),
            (new CapturingLogger(), CancellationToken.None),
        })
        {
            LogMirrorAuditWriter writer = new(new LogMirrorAuditWriterOptions { LoggerFactory = log });
            AuditReceipt receipt = await writer.WriteAsync(entry, token);
            string emitted = receipt.Status == AuditReceiptStatus.Unknown ? "Maybe" : log.Entries.Count == 0 ? "No" : "Yes";
            observed.Add((receipt.Status, receipt.Reason, emitted));
        }

        CollectionAssert.AreEqual(
            observed,
            rows.Select(r => (Enum.Parse<AuditReceiptStatus>(r[0], ignoreCase: true), Enum.Parse<AuditReceiptReason>(r[1].Trim('`')), r[2])).ToList(),
            "the table lists the outcomes in the order the writer decides them");
    }
}
