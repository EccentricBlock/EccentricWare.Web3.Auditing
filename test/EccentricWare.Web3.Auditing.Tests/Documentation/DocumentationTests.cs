using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// Keeps the tracked documentation honest. It checks, exactly:
/// <list type="bullet">
/// <item>every <c>csharp</c> fence is preceded by <c>&lt;!-- sample: name --&gt;</c> and matches the compiled region in DocSamples.cs, allowing only a using, namespace and class wrapper;</item>
/// <item>every region in DocSamples.cs is used by some document;</item>
/// <item>every relative link resolves to a file and, where it names one, a heading; absolute links to this repository's <c>blob/main</c> paths resolve to a local file;</item>
/// <item>the limits tables match the constants in code, and the largest valid event matches the documented size;</item>
/// <item>the constructor signature block matches the reflected constructor;</item>
/// <item>every <c>json</c> fence parses and, where it declares <c>&lt;!-- json-size: N --&gt;</c>, has that many UTF-8 bytes (without the final newline);</item>
/// <item>every page under docs/ is linked from docs/README.md;</item>
/// <item>no document carries a local path or an attribution line.</item>
/// </list>
/// Prose claims outside these checks are not verified by tests. It reads the working tree, so it only runs where the layout exists.
/// </summary>
[TestClass]
public sealed partial class DocumentationTests
{
    private const string RepoBlobPrefix = "https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/";

    private static readonly string Root = FindRoot();

    [GeneratedRegex(@"#region sample:(?<name>\S+)\r?\n(?<body>.*?)#endregion", RegexOptions.Singleline)]
    private static partial Regex SampleRegion();

    [GeneratedRegex(@"(?:<!-- sample: (?<name>\S+) -->\r?\n)?```csharp\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex CSharpBlock();

    [GeneratedRegex(@"(?:<!-- json-size: (?<size>\d+) -->\r?\n)?```json\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex JsonBlock();

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\((?<target>[^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<title>.+?)\s*#*\s*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [TestMethod]
    public void EveryCSharpBlock_IsACompiledSample_AndEverySampleIsUsed()
    {
        Dictionary<string, string> samples = LoadSamples();
        HashSet<string> used = [];

        foreach (string file in DocumentFiles())
        {
            foreach (Match block in CSharpBlock().Matches(File.ReadAllText(file)))
            {
                Assert.IsTrue(block.Groups["name"].Success, $"{Relative(file)}: a csharp fence must be preceded by '<!-- sample: <name> -->' on the line before it");
                string name = block.Groups["name"].Value;
                Assert.IsTrue(samples.TryGetValue(name, out string? expected), $"{Relative(file)}: no sample region named {name}");

                string actual = NormaliseDocBlock(block.Groups["body"].Value, expected!);
                Assert.AreEqual(expected, actual, $"{Relative(file)}: block '{name}' differs from DocSamples.cs (only using, namespace and class wrapper lines may be added). Edit the sample first, then copy it.");
                used.Add(name);
            }
        }

        foreach (string name in samples.Keys)
        {
            Assert.Contains(name, used, $"sample '{name}' is not used in any document");
        }
    }

    [TestMethod]
    public void NoDocument_RendersASampleMarkerInsideACodeBlock()
    {
        foreach (string file in DocumentFiles())
        {
            foreach (Match block in CSharpBlock().Matches(File.ReadAllText(file)))
            {
                Assert.DoesNotContain("// sample:", block.Groups["body"].Value, $"{Relative(file)} shows a sample marker in code; markers belong in an HTML comment before the fence");
            }
        }
    }

    [TestMethod]
    public void EveryRelativeLink_ResolvesToAFileAndAHeading_AndRepoUrlsToALocalFile()
    {
        foreach (string file in DocumentFiles())
        {
            string text = StripCode(File.ReadAllText(file));
            foreach (Match link in MarkdownLink().Matches(text))
            {
                string target = link.Groups["target"].Value;
                if (target.StartsWith(RepoBlobPrefix, StringComparison.Ordinal))
                {
                    string local = target[RepoBlobPrefix.Length..];
                    int hashInUrl = local.IndexOf('#', StringComparison.Ordinal);
                    string localPath = hashInUrl >= 0 ? local[..hashInUrl] : local;
                    Assert.IsTrue(File.Exists(Path.Combine(Root, localPath)) || Directory.Exists(Path.Combine(Root, localPath)), $"{Relative(file)}: repository link '{target}' has no local counterpart");
                    continue;
                }

                if (target.StartsWith("http://", StringComparison.Ordinal) || target.StartsWith("https://", StringComparison.Ordinal) || target.StartsWith("mailto:", StringComparison.Ordinal))
                {
                    continue;
                }

                string path = target;
                string? anchor = null;
                int hash = target.IndexOf('#', StringComparison.Ordinal);
                if (hash >= 0)
                {
                    path = target[..hash];
                    anchor = target[(hash + 1)..];
                }

                string resolved = path.Length == 0 ? file : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, path));
                Assert.IsTrue(File.Exists(resolved) || Directory.Exists(resolved), $"{Relative(file)}: link '{target}' does not resolve");

                // Test the repository-relative path, not the absolute one, so a checkout under a folder called deps or scratchpad still works.
                string repoRelative = Path.GetRelativePath(Root, resolved).Replace('\\', '/');
                Assert.IsFalse(
                    repoRelative.StartsWith("deps/", StringComparison.Ordinal) || repoRelative.StartsWith("docs/specs", StringComparison.Ordinal) || repoRelative.StartsWith("scratchpad/", StringComparison.Ordinal),
                    $"{Relative(file)}: link '{target}' points at a git-ignored local folder");

                if (anchor is { Length: > 0 } && resolved.EndsWith(".md", StringComparison.Ordinal))
                {
                    Assert.Contains(anchor, Headings(resolved), $"{Relative(file)}: link '{target}' has no matching heading");
                }
            }
        }
    }

    [TestMethod]
    public void EveryPageUnderDocs_IsLinkedFromTheDocsIndex()
    {
        string index = Path.Combine(Root, "docs", "README.md");
        string indexText = File.ReadAllText(index);
        HashSet<string> linked = [];
        foreach (Match link in MarkdownLink().Matches(StripCode(indexText)))
        {
            string target = link.Groups["target"].Value;
            int hash = target.IndexOf('#', StringComparison.Ordinal);
            string path = hash >= 0 ? target[..hash] : target;
            if (path.EndsWith(".md", StringComparison.Ordinal) && !path.StartsWith("http", StringComparison.Ordinal))
            {
                linked.Add(Path.GetRelativePath(Root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(index)!, path))).Replace('\\', '/'));
            }
        }

        foreach (string file in DocumentFiles().Where(f => Relative(f).Replace('\\', '/').StartsWith("docs/", StringComparison.Ordinal)))
        {
            string relative = Relative(file).Replace('\\', '/');
            if (relative == "docs/README.md" || relative.StartsWith("docs/performance-data/", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.Contains(relative, linked, $"{relative} is not linked from docs/README.md");
        }
    }

    [TestMethod]
    public void TheLimitsTables_MatchTheConstantsInCode()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        int rowsChecked = 0;
        foreach (string relative in new[] { "docs/event-reference.md", "docs/memory-writer.md", "docs/jsonl-writer.md", "docs/ef-writer.md", "src/EccentricWare.Web3.Auditing/README.md" })
        {
            string[] lines = File.ReadAllLines(Path.Combine(Root, relative));
            int header = Array.FindIndex(lines, l => l.TrimStart().StartsWith("| Limit | Value | Constant |", StringComparison.Ordinal));
            Assert.IsGreaterThanOrEqualTo(0, header, $"{relative} has no '| Limit | Value | Constant |' table");

            for (int i = header + 2; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++)
            {
                string[] cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                Assert.HasCount(3, cells, $"{relative}: malformed row {lines[i]}");
                long documented = long.Parse(Regex.Match(cells[1], @"^[\d,]+").Value.Replace(",", string.Empty, StringComparison.Ordinal), System.Globalization.CultureInfo.InvariantCulture);
                string constant = cells[2].Trim('`');
                long actual = constant == "largest valid event" ? MaximalEvents.DecisionSize() : ReadConstant(constant);

                Assert.AreEqual(documented, actual, $"{relative}: '{cells[0]}' documents {documented} but {constant} is {actual}");
                rowsChecked++;
            }
        }

        Assert.IsGreaterThanOrEqualTo(25, rowsChecked);
    }

    [TestMethod]
    public void TheMultibyteSizeTable_MatchesTheCode()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string[] lines = File.ReadAllLines(Path.Combine(Root, "docs", "encoded-size-model.md"));
        int header = Array.FindIndex(lines, l => l.TrimStart().StartsWith("| Scope | Characters | UTF-8 bytes | Event size |", StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(0, header, "the multibyte table is missing");

        int rows = 0;
        for (int i = header + 2; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++)
        {
            string[] cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            string scope = Regex.Match(cells[0], "`([^`]+)`").Groups[1].Value;
            int characters = int.Parse(Regex.Match(cells[1], @"^\d+").Value, System.Globalization.CultureInfo.InvariantCulture);
            int bytes = int.Parse(cells[2], System.Globalization.CultureInfo.InvariantCulture);
            int size = int.Parse(cells[3], System.Globalization.CultureInfo.InvariantCulture);

            Assert.AreEqual(characters, scope.EnumerateRunes().Count(), $"characters of {scope}");
            Assert.AreEqual(bytes, System.Text.Encoding.UTF8.GetByteCount(scope), $"UTF-8 bytes of {scope}");
            Assert.AreEqual(size, (EventSpec.Smallest() with { Scope = scope }).Build().GetCanonicalEncodedSize(), $"event size with scope {scope}");
            rows++;
        }

        Assert.AreEqual(4, rows);
    }

    [TestMethod]
    public void TheDocumentedKnownAnswerFingerprintAndSizes_MatchTheCode()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "encoded-size-model.md"));
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision, "tenant-a", "security", "evt-1", "op-1", 0, "att-1",
            DateTimeOffset.FromUnixTimeMilliseconds(1798021815123),
            disposition: AuditDisposition.Allow, comparison: AuditComparison.Match, findingCodes: ["TX-01"]);

        Assert.Contains($"`0x{decision.ContentFingerprint:x16}`", page, "the documented known-answer fingerprint");
        Assert.Contains($"the {decision.GetCanonicalEncodedSize()}-byte decision record", page, "the documented decision size");
        Assert.Contains($"{EventSpec.Smallest().Build().GetCanonicalEncodedSize()} bytes (the minimum per-event limit", page, "the documented smallest size");
        Assert.Contains($"`\"a\"` (`0x{Fnv.Hash64("a"u8):x16}`)", page, "the published FNV vector for a");
        Assert.Contains($"`\"foobar\"` (`0x{Fnv.Hash64("foobar"u8):x16}`)", page, "the published FNV vector for foobar");
    }

    [TestMethod]
    public void ThePackageReadme_StatesTheMinimumPerEventLimitInProse()
    {
        // The one limit the README also states in a sentence (the rest are in the table that the limits test checks).
        string readme = File.ReadAllText(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "README.md"));
        Assert.Contains($"below {MemoryAuditWriterOptions.MinimumEventBytes} bytes", readme);
    }

    [TestMethod]
    public void TheDurabilityTable_ListsExactlyTheEnumValues_AndOnlyDurableMayCommit()
    {
        List<string[]> rows = TableRows("docs/durable-evidence.md", "| Level | Value | Meaning | May return COMMITTED |");

        (string Name, int Value)[] documented = [.. rows.Select(r => (r[0].Trim('`'), int.Parse(r[1], System.Globalization.CultureInfo.InvariantCulture)))];
        (string Name, int Value)[] actual = [.. Enum.GetValues<AuditWriterDurability>().Select(v => (v.ToString(), (int)v))];
        CollectionAssert.AreEqual(actual, documented, "the durability table must list every AuditWriterDurability value, in order, with its number");

        string[] mayCommit = [.. rows.Where(r => r[3].StartsWith("Yes", StringComparison.Ordinal)).Select(r => r[0].Trim('`'))];
        CollectionAssert.AreEqual(new[] { nameof(AuditWriterDurability.Durable) }, mayCommit, "only Durable may return COMMITTED (only-durable-writers-commit)");
    }

    [TestMethod]
    public void TheCoherenceMatrix_MatchesTheReceiptConstructor()
    {
        List<string[]> rows = TableRows("docs/errors-and-outcomes.md", "| Status | Allowed reasons |");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        CollectionAssert.AreEquivalent(
            Enum.GetValues<AuditReceiptStatus>().Select(v => v.ToString().ToUpperInvariant()).ToArray(),
            rows.Select(r => r[0]).ToArray(),
            "the matrix must have one row per status");
        foreach (string[] row in rows)
        {
            AuditReceiptStatus status = Enum.Parse<AuditReceiptStatus>(row[0], ignoreCase: true);
            HashSet<AuditReceiptReason> allowed = [.. row[1].Split(',').Select(r => Enum.Parse<AuditReceiptReason>(r.Trim().Trim('`')))];

            foreach (AuditReceiptReason reason in Enum.GetValues<AuditReceiptReason>())
            {
                bool accepted;
                try
                {
                    _ = new AuditReceipt(status, reason, "w", entry);
                    accepted = true;
                }
                catch (ArgumentException)
                {
                    accepted = false;
                }

                Assert.AreEqual(allowed.Contains(reason), accepted, $"docs/errors-and-outcomes.md: {status}/{reason}: the documented matrix differs from the AuditReceipt constructor");
            }
        }
    }

    [TestMethod]
    public void TheJsonlSettingsTable_ListsEveryOptionWithItsTypeAndDefault()
    {
        List<string[]> rows = TableRows("docs/jsonl-writer.md", "| Setting | Type | Default | Rule |");
        PropertyInfo[] properties = [.. typeof(JsonlAuditWriterOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)];
        JsonlAuditWriterOptions defaults = new() { DirectoryPath = "x" };

        CollectionAssert.AreEquivalent(
            properties.Select(p => p.Name).ToArray(),
            rows.Select(r => r[0].Trim('`')).ToArray(),
            "the settings table must list exactly the public settings");
        foreach (string[] row in rows)
        {
            PropertyInfo property = typeof(JsonlAuditWriterOptions).GetProperty(row[0].Trim('`'))!;
            NullabilityState nullability = new NullabilityInfoContext().Create(property).ReadState;
            string typeName = (property.PropertyType == typeof(string) ? "string" : property.PropertyType == typeof(int) ? "int" : property.PropertyType == typeof(long) ? "long" : property.PropertyType.Name)
                + (nullability == NullabilityState.Nullable ? "?" : string.Empty);
            Assert.AreEqual(typeName, row[1].Trim('`'), $"the documented type of {property.Name}");

            object? actual = property.GetValue(defaults);
            string cell = row[2];
            if (cell == "required")
            {
                Assert.HasCount(1, property.GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: false), $"{property.Name} is documented as required");
            }
            else if (cell == "`null`")
            {
                Assert.IsNull(actual, $"{property.Name} defaults to null");
            }
            else
            {
                string constantName = Regex.Match(cell, @"`(?<name>Default\w+)`").Groups["name"].Value;
                long constant = Convert.ToInt64(typeof(JsonlAuditWriterOptions).GetField(constantName, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture);
                object expected = actual is TimeSpan ? TimeSpan.FromDays(constant) : Convert.ChangeType(constant, property.PropertyType, System.Globalization.CultureInfo.InvariantCulture);
                Assert.AreEqual(expected, actual, $"{property.Name} defaults to {constantName}");
                Assert.AreEqual(actual is TimeSpan, cell.EndsWith("days", StringComparison.Ordinal), $"{property.Name}: only the age is documented in days");
            }
        }
    }

    [TestMethod]
    public void TheJsonlStatisticsTable_ListsEveryStatistic()
    {
        List<string[]> rows = TableRows("docs/jsonl-writer.md", "| Property | Meaning |");

        string[] documented = [.. rows.SelectMany(r => r[0].Split(',').Select(n => n.Trim().Trim('`')))];
        string[] actual = [.. typeof(JsonlAuditWriterStatistics).GetProperties().Select(p => p.Name)];
        CollectionAssert.AreEquivalent(actual, documented, "the statistics table must list every public statistic exactly once");
    }

    [TestMethod]
    public void TheJsonlReceiptTable_ListsOnlyCoherentPairs_NeverCommitted_AndEveryReasonTheWriterCanReturn()
    {
        List<string[]> rows = TableRows("docs/jsonl-writer.md", "| Status | Reason | Stored by this append? | When |");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        List<(AuditReceiptStatus, AuditReceiptReason)> pairs = [];

        foreach (string[] row in rows)
        {
            AuditReceiptStatus status = Enum.Parse<AuditReceiptStatus>(row[0], ignoreCase: true);
            AuditReceiptReason reason = Enum.Parse<AuditReceiptReason>(row[1].Trim('`'));
            Assert.AreNotEqual(AuditReceiptStatus.Committed, status, "the JSONL writer never returns COMMITTED");
            _ = new AuditReceipt(status, reason, "w", entry); // throws for an incoherent pair
            pairs.Add((status, reason));
        }

        CollectionAssert.AreEquivalent(
            new[]
            {
                (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry),
                (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict),
                (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge), (AuditReceiptStatus.Failed, AuditReceiptReason.Saturated),
                (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (AuditReceiptStatus.Unknown, AuditReceiptReason.None),
            },
            pairs,
            "the table lists each outcome the writer can return, and no other");
    }

    // The data rows of the first markdown table in a page whose header line starts with headerPrefix, split into trimmed cells.
    private static List<string[]> TableRows(string relative, string headerPrefix)
    {
        string[] lines = File.ReadAllLines(Path.Combine(Root, relative));
        int header = Array.FindIndex(lines, l => l.TrimStart().StartsWith(headerPrefix, StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(0, header, $"{relative} has no '{headerPrefix}' table");

        List<string[]> rows = [];
        for (int i = header + 2; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++)
        {
            rows.Add([.. lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim())]);
        }

        Assert.IsNotEmpty(rows, $"{relative}: the table under '{headerPrefix}' has no rows");
        return rows;
    }

    [TestMethod]
    public void TheConstructorSignatureBlock_MatchesTheReflectedConstructor()
    {
        string text = File.ReadAllText(Path.Combine(Root, "docs", "event-reference.md"));
        Match block = Regex.Match(text, @"```text\r?\n(?<body>public Web3AuditEvent\(.*?\))\r?\n```", RegexOptions.Singleline);
        Assert.IsTrue(block.Success, "docs/event-reference.md has no ```text block starting 'public Web3AuditEvent('");

        string[] documented = block.Groups["body"].Value
            .Split('\n')
            .Skip(1)
            .Select(l => l.Trim().TrimEnd(',', ')'))
            .Where(l => l.Length > 0)
            .ToArray();

        ConstructorInfo ctor = typeof(Web3AuditEvent).GetConstructors().Single();
        NullabilityInfoContext nullability = new();
        string[] actual = ctor.GetParameters().Select(p =>
        {
            string type = CSharpName(p.ParameterType) + (nullability.Create(p).WriteState == NullabilityState.Nullable && !p.ParameterType.IsValueType ? "?" : string.Empty);
            string defaultValue = p.HasDefaultValue ? " = " + DefaultText(p) : string.Empty;
            return $"{type} {p.Name}{defaultValue}";
        }).ToArray();

        CollectionAssert.AreEqual(documented, actual, "the documented constructor block differs from the reflected constructor");
    }

    [TestMethod]
    public void EveryJsonBlock_Parses_AndMatchesItsDeclaredSize()
    {
        int blocks = 0;
        foreach (string file in DocumentFiles())
        {
            foreach (Match block in JsonBlock().Matches(File.ReadAllText(file)))
            {
                string json = block.Groups["body"].Value.TrimEnd('\r', '\n');
                using JsonDocument doc = JsonDocument.Parse(json);
                Assert.AreEqual(JsonValueKind.Object, doc.RootElement.ValueKind);
                if (block.Groups["size"].Success)
                {
                    Assert.AreEqual(int.Parse(block.Groups["size"].Value, System.Globalization.CultureInfo.InvariantCulture), System.Text.Encoding.UTF8.GetByteCount(json), $"{Relative(file)}: the json block does not have its declared size");
                }

                blocks++;
            }
        }

        Assert.IsGreaterThanOrEqualTo(1, blocks);
    }

    [TestMethod]
    public void Documents_ContainNoLocalPathsOrAttribution()
    {
        string[] forbidden = ["/home/", "/Users/", @"C:\", "Co-Authored-By", "Generated with", "Claude"];
        foreach (string file in DocumentFiles())
        {
            string text = File.ReadAllText(file);
            foreach (string needle in forbidden)
            {
                Assert.DoesNotContain(needle, text, $"{Relative(file)} contains '{needle}'");
            }
        }
    }

    [TestMethod]
    public void EveryRawDataFile_ThePerformancePageNames_ExistsInThePerformanceDataFolder()
    {
        // The figures on the performance page are copied by hand, but the raw files they come from must exist, so a renamed or deleted
        // file cannot leave the page pointing at nothing. A name with a star is a pattern and must match at least one file.
        string page = File.ReadAllText(Path.Combine(Root, "docs", "performance.md"));
        string data = Path.Combine(Root, "docs", "performance-data");
        List<string> names = [.. Regex.Matches(page, @"`(?<name>[A-Za-z0-9_][A-Za-z0-9_\-*.]*\.(?:txt|csv|\*))`").Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal)];

        foreach (string name in names)
        {
            Assert.IsNotEmpty(Directory.GetFiles(data, name), $"docs/performance.md names '{name}' but nothing in docs/performance-data matches it");
        }

        Assert.IsGreaterThanOrEqualTo(10, names.Count, "the page should name the raw files of every measurement");
        Assert.Contains("writers-environment.txt", names);
        Assert.Contains("jsonl-rotation-scenario-run1.txt", names);
    }

    [TestMethod]
    public void TheExpectedDocumentationSet_Exists()
    {
        string[] expected =
        [
            "README.md",
            "agent-start-here.md",
            "src/EccentricWare.Web3.Auditing/README.md",
            "docs/README.md",
            "docs/getting-started.md",
            "docs/concepts.md",
            "docs/glossary-and-context.md",
            "docs/event-reference.md",
            "docs/encoded-size-model.md",
            "docs/memory-writer.md",
            "docs/jsonl-writer.md",
            "docs/ef-writer.md",
            "docs/implementing-a-writer.md",
            "docs/privacy-and-data-handling.md",
            "docs/errors-and-outcomes.md",
            "docs/troubleshooting.md",
            "docs/durable-evidence.md",
            "docs/deferred-and-compatibility.md",
            "docs/compatibility-and-versioning.md",
            "docs/performance.md",
            "docs/agents/architecture-and-invariants.md",
            "docs/agents/testing-and-measurement.md",
            "docs/agents/change-checklist.md",
            "docs/agents/decision-log.md",
            "docs/agents/roadmap.md",
        ];

        foreach (string relative in expected)
        {
            Assert.IsTrue(File.Exists(Path.Combine(Root, relative)), $"missing {relative}");
        }
    }

    [TestMethod]
    public void TheRoadmap_Exists_IsLinkedFromTheEntryDocumentAndTheDecisionLog_AndKeepsItemR1()
    {
        string roadmap = Path.Combine(Root, "docs", "agents", "roadmap.md");
        Assert.IsTrue(File.Exists(roadmap), "docs/agents/roadmap.md is the single place for planned work and must exist");

        foreach (string linker in new[] { Path.Combine(Root, "agent-start-here.md"), Path.Combine(Root, "docs", "agents", "decision-log.md") })
        {
            bool linked = MarkdownLink().Matches(StripCode(File.ReadAllText(linker))).Any(m =>
            {
                string target = m.Groups["target"].Value;
                int hash = target.IndexOf('#', StringComparison.Ordinal);
                string path = hash >= 0 ? target[..hash] : target;
                return path.Length > 0 && Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linker)!, path)) == roadmap;
            });
            Assert.IsTrue(linked, $"{Relative(linker)} must link to docs/agents/roadmap.md");
        }

        string text = File.ReadAllText(roadmap);
        Assert.IsTrue(Regex.IsMatch(text, @"^#{2,3} R-1: IAuditWriter capability members", RegexOptions.Multiline), "the roadmap must keep the R-1 heading (IAuditWriter capability members)");
        Assert.Contains("default interface members", text);
    }

    private static long ReadConstant(string qualified)
    {
        string[] parts = qualified.Split('.');
        Type type = typeof(Web3AuditEvent).Assembly.GetType("EccentricWare.Web3.Auditing." + parts[0])
            ?? typeof(Web3AuditEvent).Assembly.GetType("EccentricWare.Web3.Auditing.EntityFrameworkCore." + parts[0])
            ?? throw new InvalidOperationException($"unknown type {parts[0]}");
        FieldInfo field = type.GetField(parts[1], BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"unknown constant {qualified}");
        return Convert.ToInt64(field.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string CSharpName(Type type)
    {
        if (type == typeof(string))
        {
            return "string";
        }

        if (type == typeof(int))
        {
            return "int";
        }

        if (type == typeof(bool))
        {
            return "bool";
        }

        if (type.IsGenericType)
        {
            return type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)] + "<" + string.Join(", ", type.GetGenericArguments().Select(CSharpName)) + ">";
        }

        return type.Name;
    }

    private static string DefaultText(ParameterInfo p)
    {
        object? value = p.DefaultValue;
        if (value is null || value is DBNull)
        {
            return p.ParameterType.IsValueType ? "default" : "null";
        }

        if (value is bool b)
        {
            return b ? "true" : "false";
        }

        return p.ParameterType.IsEnum ? $"{p.ParameterType.Name}.{Enum.GetName(p.ParameterType, value)}" : value.ToString()!;
    }

    private static string FindRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EccentricWare.Web3.Auditing.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }

    private static string Relative(string file) => Path.GetRelativePath(Root, file);

    // Tracked documents only. docs/specs is git-ignored and local-only, so it is never checked.
    private static List<string> DocumentFiles()
    {
        List<string> files = [Path.Combine(Root, "README.md"), Path.Combine(Root, "agent-start-here.md"), Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "README.md")];
        string docs = Path.Combine(Root, "docs");
        foreach (string file in Directory.EnumerateFiles(docs, "*.md", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(docs, file).Replace('\\', '/');
            if (!relative.StartsWith("specs/", StringComparison.Ordinal))
            {
                files.Add(file);
            }
        }

        return files;
    }

    private static Dictionary<string, string> LoadSamples()
    {
        string source = File.ReadAllText(Path.Combine(Root, "test", "EccentricWare.Web3.Auditing.Tests", "Documentation", "DocSamples.cs"));
        Dictionary<string, string> samples = [];
        foreach (Match region in SampleRegion().Matches(source))
        {
            samples.Add(region.Groups["name"].Value, Dedent(TrimBlankEdges(region.Groups["body"].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))));
        }

        Assert.IsNotEmpty(samples);
        return samples;
    }

    // A documentation block is the sample, optionally wrapped: using lines first, then namespace and class lines with their
    // braces, and closing braces last. The sample itself must appear unchanged in between.
    private static string NormaliseDocBlock(string body, string expected)
    {
        List<string> lines = TrimBlankEdges(body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'));
        string[] expectedLines = expected.Split('\n');
        string first = expectedLines[0].Trim();
        int start = lines.FindIndex(l => l.Trim() == first);
        Assert.IsGreaterThanOrEqualTo(0, start, $"the block does not contain the sample's first line: {first}");
        int end = start + expectedLines.Length;
        Assert.IsLessThanOrEqualTo(lines.Count, end, "the block is shorter than the sample");

        for (int i = 0; i < start; i++)
        {
            string t = lines[i].Trim();
            Assert.IsTrue(
                t.Length == 0 || t.StartsWith("using ", StringComparison.Ordinal) || t.StartsWith("namespace ", StringComparison.Ordinal) || t == "{"
                    || Regex.IsMatch(t, @"^(public|internal) (static )?(sealed )?class \w+"),
                $"unexpected wrapper line before the sample: {t}");
        }

        for (int i = end; i < lines.Count; i++)
        {
            Assert.IsTrue(lines[i].Trim() is "}" or "", $"unexpected wrapper line after the sample: {lines[i].Trim()}");
        }

        return Dedent(lines.GetRange(start, expectedLines.Length));
    }

    private static List<string> TrimBlankEdges(IEnumerable<string> lines)
    {
        List<string> list = [.. lines.Select(l => l.TrimEnd())];
        while (list.Count > 0 && list[0].Length == 0)
        {
            list.RemoveAt(0);
        }

        while (list.Count > 0 && list[^1].Length == 0)
        {
            list.RemoveAt(list.Count - 1);
        }

        return list;
    }

    // Removes the indentation of the first line from every line, so a sample indented inside a class compares equal.
    private static string Dedent(List<string> lines)
    {
        int indent = lines[0].Length - lines[0].TrimStart().Length;
        return string.Join('\n', lines.Select(l => l.Length >= indent && l[..indent].Trim().Length == 0 ? l[indent..] : l.TrimStart()));
    }

    private static string StripCode(string markdown)
    {
        string noFences = Regex.Replace(markdown, @"```.*?```", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(noFences, @"`[^`\n]*`", string.Empty);
    }

    private static HashSet<string> Headings(string file)
    {
        HashSet<string> slugs = [];
        string text = Regex.Replace(File.ReadAllText(file), @"```.*?```", string.Empty, RegexOptions.Singleline);
        foreach (Match heading in Heading().Matches(text))
        {
            string title = Regex.Replace(heading.Groups["title"].Value, @"\[([^\]]*)\]\([^)]*\)", "$1");
            title = title.Replace("`", string.Empty, StringComparison.Ordinal).Replace("*", string.Empty, StringComparison.Ordinal);
            string slug = new([.. title.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')]);
            slugs.Add(slug.Replace(' ', '-'));
        }

        return slugs;
    }
}
