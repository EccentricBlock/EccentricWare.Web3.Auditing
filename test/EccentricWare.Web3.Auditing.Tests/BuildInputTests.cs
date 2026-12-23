using System.Xml.Linq;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>
/// Cheap automated checks of invariants that are otherwise held only by review: no version or release input in any build file,
/// no project reference outside this repository, nothing under the git-ignored local folders as a build input, and no workflow
/// that publishes. They read the working tree and need the repository layout.
/// </summary>
[TestClass]
public sealed class BuildInputTests
{
    private static readonly string Root = FindRoot();

    private static readonly string[] ForbiddenElements =
        ["Version", "VersionPrefix", "VersionSuffix", "AssemblyVersion", "FileVersion", "PackageVersion", "PackageValidationBaselineVersion", "MinVerTagPrefix", "GitVersion"];

    [TestMethod]
    public void NoBuildFile_SetsAVersionOrAReleaseInput()
    {
        foreach (string file in BuildFiles())
        {
            XDocument doc = XDocument.Load(file);
            foreach (XElement element in doc.Descendants())
            {
                string name = element.Name.LocalName;
                if (name == "PackageVersion" && element.Attribute("Include") is not null)
                {
                    continue; // a central package pin (<PackageVersion Include="..." Version="..."/>) is a dependency version, not a release input
                }

                Assert.DoesNotContain(name, ForbiddenElements, $"{Relative(file)} sets <{name}>: the first release version is a human decision");
                Assert.IsFalse(name == "EnablePackageValidation" && string.Equals(element.Value, "true", StringComparison.OrdinalIgnoreCase), $"{Relative(file)} enables package validation without a baseline");
            }
        }
    }

    [TestMethod]
    public void CentralPackagePins_AreTheOnlyPackageVersionElements_AndTheyAreTheApprovedOnes()
    {
        // A <PackageVersion> without Include is the package's own version, which is a release input. With Include it is a pin.
        string props = Path.Combine(Root, "Directory.Packages.props");
        string[] pins = [.. XDocument.Load(props).Descendants().Where(e => e.Name.LocalName == "PackageVersion").Select(e => $"{e.Attribute("Include")!.Value} {e.Attribute("Version")!.Value}")];

        CollectionAssert.AreEquivalent(new[] { "Microsoft.CodeAnalysis.PublicApiAnalyzers 5.0.0", "MSTest 4.0.1", "BenchmarkDotNet 0.15.8" }, pins);
    }

    [TestMethod]
    public void ThePackageLicence_IsGpl3_DeclaredByTheLicenceFileAndShippedInThePackage()
    {
        // The maintainer chose the GNU General Public License, version 3. The LICENSE file does not say "only" or "or later", so
        // the package declares it by file and no SPDX expression is invented (the choice is an open decision in the decision log).
        string licence = File.ReadAllText(Path.Combine(Root, "LICENSE"));
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", licence);
        Assert.Contains("Version 3, 29 June 2007", licence);
        Assert.DoesNotContain("Apache License", licence);

        XDocument project = XDocument.Load(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        string?[] fileDeclarations = [.. project.Descendants().Where(e => e.Name.LocalName == "PackageLicenseFile").Select(e => e.Value)];
        CollectionAssert.AreEqual(new string?[] { "LICENSE" }, fileDeclarations);
        Assert.IsFalse(project.Descendants().Any(e => e.Name.LocalName == "PackageLicenseExpression"), "an SPDX expression must wait for the maintainer's choice between only and or-later");

        bool packed = project.Descendants()
            .Where(e => e.Name.LocalName == "None" && e.Attribute("Include")?.Value.Replace('\\', '/') == "../../LICENSE")
            .Any(e => string.Equals(e.Attribute("Pack")?.Value, "true", StringComparison.OrdinalIgnoreCase) && e.Attribute("PackagePath")?.Value == "\\");
        Assert.IsTrue(packed, "the LICENSE file must be packed so PackageLicenseFile resolves");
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
    public void TheShippingProject_HasNoRuntimePackageDependencyOtherThanThePrivateAnalyser()
    {
        XDocument doc = XDocument.Load(Path.Combine(Root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        List<XElement> references = [.. doc.Descendants().Where(e => e.Name.LocalName == "PackageReference")];

        Assert.HasCount(1, references);
        Assert.AreEqual("Microsoft.CodeAnalysis.PublicApiAnalyzers", references[0].Attribute("Include")!.Value);
        Assert.AreEqual("all", references[0].Attribute("PrivateAssets")!.Value);
    }

    [TestMethod]
    public void AnyWorkflow_DoesNotTriggerOnTagsOrPublish()
    {
        string workflows = Path.Combine(Root, ".github", "workflows");
        if (!Directory.Exists(workflows))
        {
            return; // none exist yet, which is the intended state for this increment
        }

        foreach (string file in Directory.EnumerateFiles(workflows))
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("tags:", text, $"{Relative(file)} triggers on tags");
            Assert.DoesNotContain("nuget push", text, StringComparison.OrdinalIgnoreCase, $"{Relative(file)} publishes");
            Assert.DoesNotContain("release", text, StringComparison.OrdinalIgnoreCase, $"{Relative(file)} mentions a release");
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
