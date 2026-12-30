using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

// Checks of claims that pages make about names, behaviour and tables, as opposed to the structural checks in DocumentationTests.
// Each one derives the expected value from code (a test source, a constant, a constructor or a run), never from another page.
public sealed partial class DocumentationTests
{
    [GeneratedRegex(@"`(?<token>[^`\r\n]+)`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Word();

    // Comments and string literals, which must not keep a stale name alive: a test that spells the old name in a message or a data row
    // would otherwise make the name look current.
    [GeneratedRegex(@"//[^\r\n]*|/\*.*?\*/|@""(?:[^""]|"""")*""|""(?:[^""\\\r\n]|\\.)*""", RegexOptions.Singleline)]
    private static partial Regex CommentOrString();

    // Every word of the code of every C# source in src, test and bench: a documented name must be one of these.
    private static HashSet<string> SourceWords()
    {
        HashSet<string> words = new(StringComparer.Ordinal);
        foreach (string folder in new[] { "src", "test", "bench" })
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match word in Word().Matches(CommentOrString().Replace(File.ReadAllText(file), " ")))
                {
                    words.Add(word.Value);
                }
            }
        }

        // MSBuild property names (PackageValidationBaselineVersion) that the pages also name live in the build files.
        foreach (string file in Directory.EnumerateFiles(Root, "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".props", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".targets", StringComparison.Ordinal)))
        {
            string relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
            if (!relative.Contains("/obj/", StringComparison.Ordinal) && !relative.Contains("/bin/", StringComparison.Ordinal) && !relative.StartsWith("deps/", StringComparison.Ordinal) && !relative.StartsWith("docs/specs", StringComparison.Ordinal) && !relative.StartsWith("scratchpad/", StringComparison.Ordinal))
            {
                foreach (Match word in Word().Matches(File.ReadAllText(file)))
                {
                    words.Add(word.Value);
                }
            }
        }

        return words;
    }

    // A name may be stale on purpose in a statement of its rename: "`Old` became `New`", "formerly `Old`" or "renamed from `Old`". The new
    // name in such a statement is still checked.
    private static bool IsRenameStatement(string text, Match span) =>
        text[..span.Index].EndsWith("formerly ", StringComparison.Ordinal)
        || text[..span.Index].EndsWith("renamed from ", StringComparison.Ordinal)
        || text[(span.Index + span.Length)..].StartsWith(" became ", StringComparison.Ordinal);

    // A backticked token that looks like a test method name: it starts with a capital, has a lower-case letter, uses only letters,
    // digits and underscores, and either contains an underscore or is long (25 characters or more, which no type or member name
    // of the package is without also being a word in the sources). A trailing "..." makes it a prefix: "Name_..." means a test whose
    // name starts with "Name_".
    private static IEnumerable<(string Token, string Core, bool Prefix)> TestNameCandidates(string markdown)
    {
        string prose = Regex.Replace(markdown, @"```.*?```", string.Empty, RegexOptions.Singleline);
        foreach (Match span in CodeSpan().Matches(prose))
        {
            string token = span.Groups["token"].Value;
            bool prefix = token.EndsWith("...", StringComparison.Ordinal);
            string core = prefix ? token[..^3] : token;
            if (Regex.IsMatch(core, "^[A-Z][A-Za-z0-9_]*$") && Regex.IsMatch(core, "[a-z]") && (core.Contains('_', StringComparison.Ordinal) || core.Length >= 25) && !IsRenameStatement(prose, span))
            {
                yield return (token, core, prefix);
            }
        }
    }

    [TestMethod]
    public void EveryTestNameTheDocsMention_ExistsInTheTestSources()
    {
        HashSet<string> words = SourceWords();
        int checkedNames = 0;
        List<string> stale = [];
        foreach (string file in DocumentFiles())
        {
            foreach ((string token, string core, bool prefix) in TestNameCandidates(File.ReadAllText(file)))
            {
                bool found = prefix ? words.Any(w => w.StartsWith(core, StringComparison.Ordinal)) : words.Contains(core);
                if (!found)
                {
                    stale.Add($"{Relative(file)} names '{token}'");
                }

                checkedNames++;
            }
        }

        Assert.IsEmpty(stale, "these pages name a test that no test, type or member in src, test or bench has: " + string.Join("; ", stale));
        Assert.IsGreaterThanOrEqualTo(100, checkedNames, "the scan should find the test names of the invariants, the mutation tables and the index");
    }

    [TestMethod]
    [DataRow("`TheDurabilityTable_ListsExactlyTheEnumValues_AndOnlyDurableMayCommit`", true, true)]
    [DataRow("`TheDurabilityTable_MatchesTheEnum...`", true, false)]
    [DataRow("`TheCoherenceMatrix_...`", true, true)]
    [DataRow("`TheCoherenceMatrix...`", false, false)]
    [DataRow("`NoColumnUsesAProviderSpecificType_...`", true, false)]
    [DataRow("`TheSqliteProviderIsATestDependencyOnly`", true, false)]
    [DataRow("`TheSqliteProviderIsATestAndBenchmarkDependencyOnly`", true, true)]
    [DataRow("`PRIOR_ALLOWANCE_MISSING` and `IsCommittedFor` and `api_key` and `Web3AuditEvent.MaxCodeLength`", false, false)]
    [DataRow("`TheSqliteProviderIsATestDependencyOnly` became `TheSqliteProviderIsATestAndBenchmarkDependencyOnly`.", true, true)]
    [DataRow("It was formerly `TheDurabilityTable_MatchesTheEnum`, and `TheSqliteProviderIsATestDependencyOnly` now fails.", true, false)]
    public void TheTestNameScanner_FlagsAStaleName_AndSparesCodesAndOrdinaryIdentifiers(string markdown, bool isCandidate, bool exists)
    {
        // The two names that exist are the real tests; every other candidate must be reported as missing.
        HashSet<string> words = ["TheDurabilityTable_ListsExactlyTheEnumValues_AndOnlyDurableMayCommit", "TheCoherenceMatrix_MatchesTheReceiptConstructor", "TheSqliteProviderIsATestAndBenchmarkDependencyOnly", "NoColumnUsesAProviderSpecificTypeAConversionOrAProviderAnnotation"];
        List<(string Token, string Core, bool Prefix)> candidates = [.. TestNameCandidates(markdown)];

        Assert.AreEqual(isCandidate, candidates.Count > 0, "candidate");
        foreach ((_, string core, bool prefix) in candidates)
        {
            bool found = prefix ? words.Any(w => w.StartsWith(core, StringComparison.Ordinal)) : words.Contains(core);
            Assert.AreEqual(exists, found, core);
        }
    }

    [TestMethod]
    public void ThePackageReadmesPublicTypeList_NamesExactlyTheExportedTypes()
    {
        string readme = File.ReadAllText(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "README.md"));
        Match list = Regex.Match(readme, @"^Public types: (?<list>.*)$", RegexOptions.Multiline);
        Assert.IsTrue(list.Success, "the package README no longer has a line starting 'Public types:'");

        // The one backticked name in the line that is not a type is the EF namespace.
        string[] documented = [.. CodeSpan().Matches(list.Groups["list"].Value)
            .Select(m => m.Groups["token"].Value)
            .Where(t => t != typeof(EntityFrameworkCore.AuditRow).Namespace)
            .Select(t => t.Split('<')[0])];
        string[] exported = [.. typeof(Web3AuditEvent).Assembly.GetExportedTypes().Select(t => t.Name.Split('`')[0])];

        CollectionAssert.AreEquivalent(exported, documented);
    }

    [TestMethod]
    public void ThePrivacyPagesFreeDataCounts_AreTheOnesTheConstructorAndTheConstantsGive()
    {
        // Every string parameter of the constructor is an identifier, and the evidence references are identifiers too.
        int identifiers = typeof(Web3AuditEvent).GetConstructors().Single().GetParameters().Count(p => p.ParameterType == typeof(string))
            + Web3AuditEvent.MaxEvidenceReferences;
        string page = File.ReadAllText(Path.Combine(Root, "docs", "privacy-and-data-handling.md"));

        Assert.Contains($"up to {identifiers} identifiers and references of up to {Web3AuditEvent.MaxIdentifierUtf8Bytes} UTF-8 bytes each", page);
        Assert.Contains($"up to {2 * Web3AuditEvent.MaxCodesPerList} codes of up to {Web3AuditEvent.MaxCodeLength} characters each", page);
    }

    [TestMethod]
    public void TheCredentialMarkersThePrivacyPageLists_AreTheMarkersInCode_AndEachIsRejectedInAnIdentifierButNotACode()
    {
        // The marker list in code is private, so read it by reflection: a renamed field fails this test loudly, which is the point.
        string[] inCode = (string[])typeof(Web3AuditEvent).Assembly.GetType("EccentricWare.Web3.Auditing.AuditFieldRules")!
            .GetField("SensitiveMarkers", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        string page = File.ReadAllText(Path.Combine(Root, "docs", "privacy-and-data-handling.md"));
        Match sentence = Regex.Match(page, @"Case-insensitive substrings are rejected: (?<list>[^\r\n]*?)\. Codes are exempt");
        Assert.IsTrue(sentence.Success, "docs/privacy-and-data-handling.md no longer has the sentence 'Case-insensitive substrings are rejected: ... Codes are exempt'");
        string[] documented = [.. CodeSpan().Matches(sentence.Groups["list"].Value).Select(m => m.Groups["token"].Value)];

        CollectionAssert.AreEquivalent(inCode, documented, "the privacy page must list exactly the credential markers the code rejects");
        foreach (string marker in documented)
        {
            foreach (string value in new[] { marker, marker.ToUpperInvariant(), "x" + marker + "-1" })
            {
                foreach (string field in EventSpec.AllIdentifierFields)
                {
                    Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, value).Build(), $"{field} = {value}");
                }

                Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [value] }).Build(), $"evidence reference {value}");
            }

            Assert.AreEqual(marker, (EventSpec.Decision() with { FindingCodes = [marker] }).Build().FindingCodes[0], "codes are not checked for markers");
        }

        Assert.HasCount(15, documented);
    }

    [TestMethod]
    public void TheBlankLookingLetters_TheEventReferenceNamesAsAKnownLimit_AreStillAccepted()
    {
        // A known limit, pinned so that fixing it (a guard in AuditFieldRules) also forces the page to change: the allowlist asks
        // Rune.IsLetterOrDigit, which is true for these four letters (category Lo) although each renders as nothing.
        TestEnv.RequireNonAsciiIdentifiers();
        string page = File.ReadAllText(Path.Combine(Root, "docs", "event-reference.md"));

        foreach (int codePoint in new[] { 0x3164, 0xFFA0, 0x115F, 0x1160 })
        {
            string letter = char.ConvertFromUtf32(codePoint);
            Assert.AreEqual(letter, EventSpec.Decision().WithField("scope", letter).Build().Scope, $"U+{codePoint:X4} alone is accepted as a scope");
            Assert.AreEqual("a" + letter + "b", EventSpec.Decision().WithField("producer", "a" + letter + "b").Build().Producer, $"U+{codePoint:X4} inside an identifier is accepted");
            Assert.Contains($"U+{codePoint:X4}", page, $"docs/event-reference.md must name U+{codePoint:X4} as a letter that renders blank and is accepted");
        }

        // The page says the other blank-looking characters are rejected: a Braille blank, a Khmer vowel inherent and a Mongolian vowel separator.
        foreach (int codePoint in new[] { 0x2800, 0x17B4, 0x180E })
        {
            string blank = "a" + char.ConvertFromUtf32(codePoint) + "b";
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", blank).Build(), $"U+{codePoint:X4}");
            Assert.Contains($"U+{codePoint:X4}", page, $"docs/event-reference.md names U+{codePoint:X4} as rejected");
        }
    }

    [TestMethod]
    public void IsCommittedFor_ChecksItsArgumentsOnlyForACommittedReceipt_AsTheErrorsPageSays()
    {
        Web3AuditEvent entry = TestEvents.Numbered(1);
        foreach (AuditReceiptStatus status in Enum.GetValues<AuditReceiptStatus>())
        {
            AuditReceipt receipt = new(status, AuditReceiptReason.None, "w", entry);

            Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo(null!, entry));
            Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo("w", null!));
            if (status == AuditReceiptStatus.Committed)
            {
                Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsCommittedFor(null!, entry));
                Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsCommittedFor("w", null!));
            }
            else
            {
                Assert.IsFalse(receipt.IsCommittedFor(null!, null!), status.ToString());
            }
        }

        Assert.Contains(
            "`IsCommittedFor` does so only when the status is COMMITTED",
            File.ReadAllText(Path.Combine(Root, "docs", "errors-and-outcomes.md")));
    }

    [TestMethod]
    public void TheEventReferenceFieldsTable_NamesEveryValueOfEachEnumProperty()
    {
        List<string[]> rows = TableRows("docs/event-reference.md", "| Property | Type | Rule |");
        int enums = 0;
        foreach (PropertyInfo property in typeof(Web3AuditEvent).GetProperties().Where(p => p.PropertyType.IsEnum))
        {
            string[] row = rows.Single(r => r[0] == $"`{property.Name}`");
            foreach (string value in Enum.GetNames(property.PropertyType))
            {
                Assert.Contains($"`{value}`", row[2], $"the row of {property.Name}");
            }

            enums++;
        }

        Assert.AreEqual(5, enums, "kind, disposition, comparison, observed outcome and expectation link");
    }

    [TestMethod]
    public void TheStoredColumn_OfEveryReceiptTable_AgreesWithTheStatusAndReason()
    {
        // The "Stored by this append?" column is a function of the status and reason, so it is checked against them. The "When" and
        // "What the caller should do" columns are prose and are not checked.
        int rowsChecked = 0;
        foreach (string file in DocumentFiles())
        {
            string[] lines = File.ReadAllLines(file);
            for (int header = 0; header < lines.Length; header++)
            {
                if (!lines[header].TrimStart().StartsWith("| Status | Reason | Stored by this append? |", StringComparison.Ordinal))
                {
                    continue;
                }

                for (int i = header + 2; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++)
                {
                    string[] cells = [.. lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim())];
                    AuditReceiptStatus status = Enum.Parse<AuditReceiptStatus>(cells[0], ignoreCase: true);
                    AuditReceiptReason reason = Enum.Parse<AuditReceiptReason>(cells[1].Trim('`'));
                    string stored = cells[2];

                    bool agrees = status switch
                    {
                        AuditReceiptStatus.Failed => stored == "No",
                        AuditReceiptStatus.Unknown => stored == "Maybe",
                        _ when reason == AuditReceiptReason.DuplicateRetry => stored.Contains("already", StringComparison.OrdinalIgnoreCase),
                        _ => stored == "Yes",
                    };
                    Assert.IsTrue(agrees, $"{Relative(file)}:{i + 1}: {status}/{reason} says it stored '{stored}'");
                    rowsChecked++;
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(25, rowsChecked, "the JSONL page, the EF page and the memory writer table in the errors page");
    }
}
