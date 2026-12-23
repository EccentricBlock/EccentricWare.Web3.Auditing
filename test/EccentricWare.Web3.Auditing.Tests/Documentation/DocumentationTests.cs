using System.Text.RegularExpressions;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// Keeps the tracked documentation honest: every C# block is a tested sample, every relative link resolves, and no
/// document carries a local path. It reads the working tree, so it only runs where the repository layout exists.
/// </summary>
[TestClass]
public sealed partial class DocumentationTests
{
    private static readonly string Root = FindRoot();

    [GeneratedRegex(@"#region sample:(?<name>\S+)\r?\n(?<body>.*?)#endregion", RegexOptions.Singleline)]
    private static partial Regex SampleRegion();

    [GeneratedRegex(@"```csharp\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex CSharpBlock();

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
                string[] lines = block.Groups["body"].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                Match marker = Regex.Match(lines[0], @"^// sample: (?<name>\S+)$");
                Assert.IsTrue(marker.Success, $"{Relative(file)}: a csharp block must start with '// sample: <name>'. It starts with: {lines[0]}");
                string name = marker.Groups["name"].Value;
                Assert.IsTrue(samples.TryGetValue(name, out string? expected), $"{Relative(file)}: no sample region named {name}");

                string actual = Normalise(lines.Skip(1));
                Assert.AreEqual(expected, actual, $"{Relative(file)}: block '{name}' differs from DocSamples.cs. Edit the sample first, then copy it.");
                used.Add(name);
            }
        }

        foreach (string name in samples.Keys)
        {
            Assert.Contains(name, used, $"sample '{name}' is not used in any document");
        }
    }

    [TestMethod]
    public void EveryRelativeLink_ResolvesToAFileAndAHeading()
    {
        foreach (string file in DocumentFiles())
        {
            string text = StripCode(File.ReadAllText(file));
            foreach (Match link in MarkdownLink().Matches(text))
            {
                string target = link.Groups["target"].Value;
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
                Assert.IsFalse(resolved.Contains("/deps/", StringComparison.Ordinal) || resolved.Contains("/docs/specs", StringComparison.Ordinal) || resolved.Contains("/scratchpad/", StringComparison.Ordinal), $"{Relative(file)}: link '{target}' points at a git-ignored local folder");

                if (anchor is { Length: > 0 } && resolved.EndsWith(".md", StringComparison.Ordinal))
                {
                    HashSet<string> slugs = Headings(resolved);
                    Assert.Contains(anchor, slugs, $"{Relative(file)}: link '{target}' has no matching heading");
                }
            }
        }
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
            "docs/event-reference.md",
            "docs/encoded-size-model.md",
            "docs/memory-writer.md",
            "docs/privacy-and-data-handling.md",
            "docs/errors-and-outcomes.md",
            "docs/durable-evidence.md",
            "docs/deferred-and-compatibility.md",
            "docs/performance.md",
            "docs/agents/architecture-and-invariants.md",
            "docs/agents/testing-and-measurement.md",
            "docs/agents/change-checklist.md",
            "docs/agents/decision-log.md",
        ];

        foreach (string relative in expected)
        {
            Assert.IsTrue(File.Exists(Path.Combine(Root, relative)), $"missing {relative}");
        }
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
            samples.Add(region.Groups["name"].Value, Normalise(region.Groups["body"].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')));
        }

        Assert.IsNotEmpty(samples);
        return samples;
    }

    // Drops blank edges and a leading using block, removes common indentation and trailing spaces.
    private static string Normalise(IEnumerable<string> lines)
    {
        List<string> list = [.. lines.Select(l => l.TrimEnd())];
        while (list.Count > 0 && (list[0].Length == 0 || list[0].StartsWith("using ", StringComparison.Ordinal)))
        {
            list.RemoveAt(0);
        }

        while (list.Count > 0 && list[^1].Length == 0)
        {
            list.RemoveAt(list.Count - 1);
        }

        int indent = list.Where(l => l.Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join('\n', list.Select(l => l.Length == 0 ? l : l[indent..]));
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
