using System.Xml.Linq;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>
/// Cheap automated checks of invariants that are otherwise held only by review: the single version input, no tag-derived input, package
/// validation against the published baseline, no project reference outside this repository and nothing under the git-ignored local folders as a build input. The workflows
/// are checked in <c>WorkflowTests</c>. They read the working tree and need the repository layout.
/// </summary>
[TestClass]
public sealed partial class BuildInputTests
{
    private static readonly string Root = FindRoot();

    private const string ExpectedVersion = "0.2.0";

    // The version on nuget.org whose public API every packed package is compared with.
    private const string PublishedBaseline = "0.1.0";

    // Version inputs other than the single <Version> element. VersionPrefix and VersionSuffix would change the effective version.
    private static readonly string[] ForbiddenElements =
        ["VersionPrefix", "VersionSuffix", "AssemblyVersion", "FileVersion", "InformationalVersion", "AssemblyInformationalVersion", "PackageValidationBaselinePath", "PackageValidationBaselineName"];

    private static readonly string[] RequiredValidationSettings =
        ["EnablePackageValidation", "PackageValidationBaselineVersion", "ApiCompatEnableRuleCannotChangeParameterName"];

    // Properties and items that skip the comparison with the baseline or suppress its findings.
    private static readonly string[] ForbiddenValidationElements =
    [
        "DisablePackageBaselineValidation", "RunApiCompat", "PackageValidationBaselineFrameworkToIgnore",
        "ApiCompatSuppressionFile", "ApiCompatSuppressionOutputFile", "CompatibilitySuppressionFilePath",
        "ApiCompatGenerateSuppressionFile", "GenerateCompatibilitySuppressionFile",
    ];

    [System.Text.RegularExpressions.GeneratedRegex(@"\bCP\d", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ApiCompatCode();

    [TestMethod]
    public void TheVersion_IsSetInExactlyOnePlace_DirectoryBuildProps_To020()
    {
        List<(string File, string Value)> versions = [];
        foreach (string file in BuildFiles())
        {
            foreach (XElement element in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "Version"))
            {
                versions.Add((Relative(file).Replace('\\', '/'), element.Value.Trim()));
            }
        }

        Assert.HasCount(1, versions, "exactly one <Version> element may exist across all build files: " + string.Join(", ", versions));
        Assert.AreEqual("Directory.Build.props", versions[0].File);
        Assert.AreEqual(ExpectedVersion, versions[0].Value);
    }

    [TestMethod]
    public void NoBuildFile_SetsAnotherVersionInputOrAReleaseInput()
    {
        foreach (string file in BuildFiles())
        {
            foreach (XElement element in XDocument.Load(file).Descendants())
            {
                string name = element.Name.LocalName;
                if (name == "PackageVersion" && element.Attribute("Include") is not null)
                {
                    continue; // a central package pin (<PackageVersion Include="..." Version="..."/>) is a dependency version, not a release input
                }

                Assert.DoesNotContain(name, ForbiddenElements, $"{Relative(file)} sets <{name}>");
                Assert.AreNotEqual("PackageVersion", name, $"{Relative(file)} sets a <PackageVersion> property: the package version is the single <Version>");
                Assert.IsFalse(name.StartsWith("MinVer", StringComparison.Ordinal) || name.StartsWith("GitVersion", StringComparison.Ordinal) || name.StartsWith("Nerdbank", StringComparison.Ordinal), $"{Relative(file)} uses a tag-derived version input: <{name}>");
            }
        }

        // Package references that supply a version at build time are also inputs.
        foreach (string file in BuildFiles())
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("MinVer", text, $"{Relative(file)} mentions MinVer");
            Assert.DoesNotContain("Nerdbank.GitVersioning", text, $"{Relative(file)} mentions Nerdbank.GitVersioning");
        }
    }

    [TestMethod]
    public void PackageValidation_ComparesEveryPackWithThePublishedBaseline_SetOnceInTheShippingProjectWithNoCondition()
    {
        // `dotnet pack` then fails when a public member that the baseline holds is missing. A second setting, or a condition, could
        // switch that off where it matters.
        List<(string File, string Name, string Value, bool Conditional)> settings = [];
        foreach (string file in BuildFiles())
        {
            foreach (XElement element in XDocument.Load(file).Descendants().Where(e => RequiredValidationSettings.Contains(e.Name.LocalName, StringComparer.OrdinalIgnoreCase)))
            {
                settings.Add((Relative(file).Replace('\\', '/'), element.Name.LocalName, element.Value.Trim(), element.AncestorsAndSelf().Any(e => e.Attribute("Condition") is not null)));
            }
        }

        const string project = "src/EccentricWare.Web3.Auditing/EccentricWare.Web3.Auditing.csproj";
        CollectionAssert.AreEquivalent(
            new[]
            {
                (project, "EnablePackageValidation", "true", false), (project, "PackageValidationBaselineVersion", PublishedBaseline, false),
                (project, "ApiCompatEnableRuleCannotChangeParameterName", "true", false),
            },
            settings);
    }

    [TestMethod]
    public void NoBuildFile_SwitchesPackageValidationOff_OrSuppressesWhatItFinds()
    {
        // Each of these lets a pack succeed although a member of the baseline is gone (the SDK's ApiCompat targets read them).
        foreach (string file in BuildFiles())
        {
            foreach (XElement element in XDocument.Load(file).Descendants())
            {
                string name = element.Name.LocalName;
                Assert.DoesNotContain(name, ForbiddenValidationElements, StringComparer.OrdinalIgnoreCase, $"{Relative(file)} sets <{name}>");
                if (name.Equals("NoWarn", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.DoesNotMatchRegex(ApiCompatCode(), element.Value, $"{Relative(file)} silences a package validation code");
                }

                string? attribute = element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("NoWarn", StringComparison.OrdinalIgnoreCase))?.Value;
                Assert.DoesNotMatchRegex(ApiCompatCode(), attribute ?? string.Empty, $"{Relative(file)} silences a package validation code");
            }
        }

        // The SDK picks up a suppression file beside the project by its name, and MSBuild takes properties from a response file.
        string[] found = [.. new[] { "CompatibilitySuppressions.xml", "*.rsp" }
            .SelectMany(pattern => Directory.EnumerateFiles(Root, pattern, new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            .Select(file => Relative(file).Replace('\\', '/'))
            .Where(file => !file.Contains("bin/", StringComparison.Ordinal) && !file.Contains("obj/", StringComparison.Ordinal) && !file.StartsWith("deps/", StringComparison.Ordinal) && !file.StartsWith("scratchpad/", StringComparison.Ordinal))];
        Assert.IsEmpty(found, "a suppression or response file can switch package validation off: " + string.Join(", ", found));
    }

    [TestMethod]
    public void CentralPackagePins_AreTheOnlyPackageVersionElements_AndTheyAreTheApprovedOnes()
    {
        // A <PackageVersion> without Include is the package's own version, which is a release input. With Include it is a pin.
        string props = Path.Combine(Root, "Directory.Packages.props");
        string[] pins = [.. XDocument.Load(props).Descendants().Where(e => e.Name.LocalName == "PackageVersion").Select(e => $"{e.Attribute("Include")!.Value} {e.Attribute("Version")!.Value}")];

        // Runtime (shipping): the two EF Core packages and the logging abstractions, the approved set. Tests and benchmarks only:
        // the Sqlite and PostgreSQL providers and the PostgreSQL container module. Tests only: the EF Core design package. Nothing else.
        CollectionAssert.AreEquivalent(
            new[]
            {
                "Microsoft.CodeAnalysis.PublicApiAnalyzers 5.6.0", "MSTest 4.0.1", "BenchmarkDotNet 0.15.8",
                "Microsoft.EntityFrameworkCore 10.0.15", "Microsoft.EntityFrameworkCore.Relational 10.0.15", "Microsoft.EntityFrameworkCore.Sqlite 10.0.15",
                "Microsoft.Extensions.Logging.Abstractions 10.0.15",
                "Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4", "Testcontainers.PostgreSql 4.17.0",
                "Microsoft.EntityFrameworkCore.Design 10.0.15",
            },
            pins);
    }

    [TestMethod]
    public void ThePackageLicence_IsGpl3Only_AsAnExpression_AndTheLicenceFileIsShippedInThePackage()
    {
        // The maintainer chose GPL-3.0-only. A package cannot declare both an expression and a licence file, so the LICENSE file is
        // packed at the package root without PackageLicenseFile.
        string licence = File.ReadAllText(Path.Combine(Root, "LICENSE"));
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", licence);
        Assert.Contains("Version 3, 29 June 2007", licence);
        Assert.DoesNotContain("Apache License", licence);

        XDocument project = XDocument.Load(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        string?[] expressions = [.. project.Descendants().Where(e => e.Name.LocalName == "PackageLicenseExpression").Select(e => e.Value)];
        CollectionAssert.AreEqual(new string?[] { "GPL-3.0-only" }, expressions);
        Assert.IsFalse(project.Descendants().Any(e => e.Name.LocalName == "PackageLicenseFile"), "a package cannot declare both an expression and a licence file");

        // The maintainer named the holder. The LICENSE file has no holder line and is not edited; the holder is the Copyright property.
        string?[] copyrights = [.. project.Descendants().Where(e => e.Name.LocalName == "Copyright").Select(e => e.Value)];
        Assert.HasCount(1, copyrights);
        Assert.Contains("EccentricBlock", copyrights[0]!);
        Assert.Contains("2026", copyrights[0]!);

        // Both READMEs state the same licence and holder as the project file, so the prose cannot drift from the metadata.
        foreach (string readme in new[] { Path.Combine(Root, "README.md"), Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "README.md") })
        {
            string text = File.ReadAllText(readme);
            Assert.Contains("GPL-3.0-only", text, $"{Relative(readme)} must state the licence");
            Assert.Contains(copyrights[0]!, text, $"{Relative(readme)} must state the copyright holder exactly as the project file does");
        }

        bool packed = project.Descendants()
            .Where(e => e.Name.LocalName == "None" && e.Attribute("Include")?.Value.Replace('\\', '/') == "../../LICENSE")
            .Any(e => string.Equals(e.Attribute("Pack")?.Value, "true", StringComparison.OrdinalIgnoreCase) && e.Attribute("PackagePath")?.Value == "\\");
        Assert.IsTrue(packed, "the LICENSE file must be packed at the package root");
    }

    [TestMethod]
    public void NoBuildFile_ReferencesTheLocalDepsFolderOrAnotherRepository()
    {
        foreach (string file in BuildFiles())
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("deps/", text, $"{Relative(file)} mentions deps/");
            Assert.DoesNotContain("deps\\", text, $"{Relative(file)} mentions deps\\");
            Assert.DoesNotContain("docs/specs", text, $"{Relative(file)} mentions docs/specs");

            foreach (XElement reference in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                string include = reference.Attribute("Include")!.Value.Replace('\\', '/');
                string resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, include));
                Assert.StartsWith(Root, resolved, $"{Relative(file)} references a project outside this repository: {include}");
                Assert.IsTrue(File.Exists(resolved), $"{Relative(file)}: referenced project {include} does not exist");
                string relative = Path.GetRelativePath(Root, resolved).Replace('\\', '/');
                Assert.IsTrue(relative.StartsWith("src/", StringComparison.Ordinal), $"{Relative(file)} references {relative}; only the package project under src/ may be referenced");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ThePostgresProviderAndTestcontainers_AreTestAndBenchmarkDependenciesOnly()
    {
        List<(string Project, string Package)> references = [];
        foreach (string file in BuildFiles())
        {
            foreach (XElement reference in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "PackageReference"))
            {
                string name = reference.Attribute("Include")!.Value;
                if (name.StartsWith("Npgsql", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Testcontainers", StringComparison.OrdinalIgnoreCase))
                {
                    references.Add((Relative(file).Replace('\\', '/'), name));
                }
            }
        }

        Assert.IsNotEmpty(references, "the test project references the PostgreSQL provider");
        foreach ((string project, string package) in references)
        {
            Assert.IsTrue(
                project.StartsWith("test/", StringComparison.Ordinal) || project.StartsWith("bench/", StringComparison.Ordinal),
                $"{project} references {package}; only the test and benchmark projects may");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfCoreDesignPackage_IsATestDependencyOnly()
    {
        string[] references =
        [
            .. BuildFiles()
                .Where(file => XDocument.Load(file).Descendants().Any(e => e.Name.LocalName == "PackageReference" && e.Attribute("Include")?.Value == "Microsoft.EntityFrameworkCore.Design"))
                .Select(file => Relative(file).Replace('\\', '/')),
        ];

        CollectionAssert.AreEqual(new[] { "test/EccentricWare.Web3.Auditing.Tests/EccentricWare.Web3.Auditing.Tests.csproj" }, references);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheShippingProject_HasExactlyTheThreeApprovedRuntimeDependencies_AndThePrivateAnalyser()
    {
        XDocument doc = XDocument.Load(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        List<XElement> references = [.. doc.Descendants().Where(e => e.Name.LocalName == "PackageReference")];

        CollectionAssert.AreEquivalent(
            new[] { "Microsoft.CodeAnalysis.PublicApiAnalyzers", "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational", "Microsoft.Extensions.Logging.Abstractions" },
            references.Select(r => r.Attribute("Include")!.Value).ToArray());
        foreach (XElement reference in references)
        {
            string name = reference.Attribute("Include")!.Value;
            Assert.IsNull(reference.Attribute("Version"), $"{name}: the version is a central pin");
            if (name == "Microsoft.CodeAnalysis.PublicApiAnalyzers")
            {
                Assert.AreEqual("all", reference.Attribute("PrivateAssets")!.Value);
            }
            else
            {
                // A runtime dependency flows to the nuspec only when nothing hides it from consumers.
                Assert.IsNull(reference.Attribute("PrivateAssets"), $"{name} must flow to consumers");
                Assert.IsNull(reference.Attribute("ExcludeAssets"), $"{name} must flow to consumers");
                Assert.IsNull(reference.Attribute("IncludeAssets"), $"{name} must flow to consumers");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ThePackageDescription_LeadsWithTheJsonlWriter_ThenEfCore_ThenMemory_AndNamesTheRuntimeDependencies()
    {
        XDocument doc = XDocument.Load(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        string description = Assert.ContainsSingle(doc.Descendants().Where(e => e.Name.LocalName == "Description").Select(e => e.Value));

        Assert.DoesNotContain("No runtime package dependencies", description);

        // Whole package ids, so that naming only the Relational package does not also count as naming EF Core.
        string[] named = [.. System.Text.RegularExpressions.Regex.Matches(description, @"Microsoft(?:\.[A-Za-z]+)+").Select(m => m.Value)];
        CollectionAssert.AreEquivalent(new[] { "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational", "Microsoft.Extensions.Logging.Abstractions" }, named);

        // The maintainer decided that JSONL is the default writer, so the description names it first, the EF Core writer second and the
        // memory writer last.
        int jsonl = description.IndexOf("JSONL file writer", StringComparison.Ordinal);
        int ef = description.IndexOf("EF Core writer", StringComparison.Ordinal);
        int memory = description.IndexOf("in-memory writer", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, jsonl, "the description names the JSONL writer");
        Assert.IsGreaterThan(jsonl, ef, "the EF Core writer comes after the JSONL writer");
        Assert.IsGreaterThan(ef, memory, "the memory writer comes last");
        Assert.Contains("the default", description[jsonl..ef]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheResolvedPackageGraph_GivesTheNuspecExactlyTheThreeApprovedPackages_AsMinimumVersionsWithNoUpperBound()
    {
        // The nuspec dependency group is the project's direct package references minus those hidden from consumers (PrivateAssets=all,
        // which covers the analyser and the implicit ILLink task). NuGet records exactly that in the restore's assets file, so this
        // reads it instead of running a pack. A scratch `dotnet pack` was inspected by hand and showed the same three entries, each with
        // version="10.0.15" (a minimum, no upper bound) and exclude="Build,Analyzers".
        string assets = Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "obj", "project.assets.json");
        Assert.IsTrue(File.Exists(assets), "the restore's assets file is missing; build the solution first");
        using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(assets));
        System.Text.Json.JsonElement.ObjectEnumerator direct = json.RootElement.GetProperty("project").GetProperty("frameworks").GetProperty("net10.0").GetProperty("dependencies").EnumerateObject();

        List<(string Id, string Range)> flowing = [];
        foreach (System.Text.Json.JsonProperty dependency in direct)
        {
            bool hidden = dependency.Value.TryGetProperty("suppressParent", out System.Text.Json.JsonElement suppress) && suppress.GetString() == "All";
            if (!hidden)
            {
                flowing.Add((dependency.Name, dependency.Value.GetProperty("version").GetString()!));
            }
        }

        CollectionAssert.AreEquivalent(
            new[] { ("Microsoft.EntityFrameworkCore", "[10.0.15, )"), ("Microsoft.EntityFrameworkCore.Relational", "[10.0.15, )"), ("Microsoft.Extensions.Logging.Abstractions", "[10.0.15, )") },
            flowing.OrderBy(f => f.Id, StringComparer.Ordinal).ToArray(),
            "a minimum version, written [x, ), has no upper bound");
    }

    [TestMethod]
    public void TheResolvedPackageGraph_ContainsNoProviderAndNoDesignTimePackage_ForTheShippingProject()
    {
        string assets = Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "obj", "project.assets.json");
        Assert.IsTrue(File.Exists(assets), "the restore's assets file is missing; build the solution first");
        using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(assets));
        string[] libraries = [.. json.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name)];

        Assert.IsNotEmpty(libraries.Where(l => l.StartsWith("Microsoft.EntityFrameworkCore/", StringComparison.Ordinal)).ToArray());
        string[] forbidden = ["Sqlite", "SQLitePCLRaw", "Npgsql", "Testcontainers", "SqlClient", "InMemory", "EntityFrameworkCore.Design", "EntityFrameworkCore.Tools"];
        Assert.IsEmpty(libraries.Where(l => forbidden.Any(f => l.Contains(f, StringComparison.OrdinalIgnoreCase))).ToArray(), "the shipping project resolves a provider or a design-time package");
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

    // The build inputs of this repository: project files, props, targets and the solution, outside bin and obj.
    private static List<string> BuildFiles()
    {
        List<string> files = [];
        foreach (string pattern in new[] { "*.csproj", "*.props", "*.targets", "*.slnx" })
        {
            foreach (string file in Directory.EnumerateFiles(Root, pattern, SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal) || relative.StartsWith("deps/", StringComparison.Ordinal) || relative.StartsWith("artifacts/", StringComparison.Ordinal))
                {
                    continue;
                }

                files.Add(file);
            }
        }

        Assert.IsNotEmpty(files);
        return files;
    }
}
