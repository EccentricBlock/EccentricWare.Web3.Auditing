using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>
/// Runs <c>scripts/check-package.sh</c>, the package assertions that ci.yml and release.yml both make, against small packages built
/// here: one shaped like the real one, and one broken in each way the script guards against. The real package is checked by the
/// workflows themselves. The script needs bash and unzip, so the tests skip where they are missing (Windows).
/// </summary>
[TestClass]
public sealed class CheckPackageScriptTests
{
    private const string Id = "EccentricWare.Web3.Auditing";
    private static readonly string Script = Path.Combine(BuildInputPaths.Root, "scripts", "check-package.sh");

    private sealed class Spec
    {
        public string FileVersion { get; set; } = "0.1.0";

        public string NuspecVersion { get; set; } = "0.1.0";

        public List<string> Dependencies { get; } = ["Microsoft.EntityFrameworkCore 10.0.15", "Microsoft.EntityFrameworkCore.Relational 10.0.15", "Microsoft.Extensions.Logging.Abstractions 10.0.15"];

        // A further dependency tag written as given, for a shape that NuGet does not write.
        public string? ExtraDependencyTag { get; set; }

        // Tags written on the line of the first one of their kind, before it.
        public string BeforeTheFirstDependency { get; set; } = string.Empty;

        public string BeforeTheGroup { get; set; } = string.Empty;

        public List<string> NupkgEntries { get; } = [$"lib/net10.0/{Id}.dll", $"lib/net10.0/{Id}.xml", "README.md"];

        public byte[] License { get; set; } = File.ReadAllBytes(Path.Combine(BuildInputPaths.Root, "LICENSE"));

        public byte[] Readme { get; set; } = File.ReadAllBytes(Path.Combine(BuildInputPaths.Root, "src", Id, "README.md"));

        public string LicenseExpression { get; set; } = "GPL-3.0-only";

        public bool PackageTypes { get; set; }

        public string NupkgNuspecId { get; set; } = Id;

        public string? SnupkgNuspecVersion { get; set; }

        public int Nupkgs { get; set; } = 1;

        public bool Snupkg { get; set; } = true;

        public string? SnupkgFileVersion { get; set; }

        public List<string> SnupkgEntries { get; } = [$"lib/net10.0/{Id}.pdb"];

        public bool AddSecondGroup { get; set; }

        public bool NoGroup { get; set; }
    }

    [TestMethod]
    public async Task ARealisticPackage_Passes()
    {
        RequireBash();
        using TempDirectory directory = new();
        Write(directory.Path, new Spec());

        (int exit, string output, string error) = await Run(directory.Path, "0.1.0");

        Assert.AreEqual(0, exit, error);
        Assert.Contains("Package OK", output);
    }

    // BSD and macOS wc pad a count with spaces; the script must compare numbers, not text.
    [TestMethod]
    public async Task ARealisticPackage_Passes_WhereWcPadsItsCount()
    {
        RequireBash();
        using TempDirectory directory = new();
        using TempDirectory tools = new();
        Write(directory.Path, new Spec());
        string wc = tools.Combine("wc");
        File.WriteAllText(wc, "#!/bin/sh\nprintf '       %s\\n' \"$(PATH=/usr/bin:/bin wc \"$@\")\"\n");
        UnixModes.Set(wc, UnixModes.OwnerAll);

        (int exit, _, string error) = await TestProcess.RunAsync("bash", [Script, directory.Path, "0.1.0"], tools.Path, new Dictionary<string, string>
        {
            ["PATH"] = tools.Path + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        });

        Assert.AreEqual(0, exit, error);
    }

    [TestMethod]
    [DataRow("FileNamedForAnotherVersion", "is not EccentricWare.Web3.Auditing.0.1.0.nupkg")]
    [DataRow("NuspecVersionDiffers", "the nuspec version is not 0.1.0")]
    [DataRow("EfCoreAboveThePin", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("FourthDependency", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("RelationalMissing", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("LoggingAbstractionsMissing", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("LoggingAbstractionsAboveThePin", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("AnotherPackageInPlaceOfLoggingAbstractions", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("DependencyTagInAnotherShape", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("DependencyTagOnTheSameLine", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("DependencyTagBrokenAfterItsName", "not exactly Microsoft.EntityFrameworkCore")]
    [DataRow("TwoDependencyGroups", "exactly one dependency group")]
    [DataRow("SecondGroupOnTheSameLine", "exactly one dependency group")]
    [DataRow("NoDependencyGroup", "exactly one dependency group")]
    [DataRow("ExtraLibrary", "does not hold exactly the expected files")]
    [DataRow("SymbolsInsideThePackage", "does not hold exactly the expected files")]
    [DataRow("LicenceMissing", "does not hold exactly the expected files")]
    [DataRow("LicenceDiffers", "differs from the repository's LICENSE")]
    [DataRow("ReadmeDiffers", "differs from src/EccentricWare.Web3.Auditing/README.md")]
    [DataRow("LicenceExpressionDiffers", "does not declare <license type=\"expression\">GPL-3.0-only</license>")]
    [DataRow("LicenceExpressionIsOrLater", "does not declare <license type=\"expression\">GPL-3.0-only</license>")]
    [DataRow("PackageTypesPresent", "must not have a packageTypes element")]
    [DataRow("NuspecIdDiffers", "EccentricWare.Web3.Auditing.0.1.0.nupkg: the nuspec id is not EccentricWare.Web3.Auditing")]
    [DataRow("SnupkgNuspecVersionDiffers", "EccentricWare.Web3.Auditing.0.1.0.snupkg: the nuspec version is not 0.1.0")]
    [DataRow("TwoPackages", "exactly one .nupkg")]
    [DataRow("SymbolPackageMissing", "exactly one .snupkg")]
    [DataRow("SymbolPackageNamedForAnotherVersion", "is not EccentricWare.Web3.Auditing.0.1.0.snupkg")]
    [DataRow("ExtraFileInTheSymbolPackage", "EccentricWare.Web3.Auditing.0.1.0.snupkg does not hold exactly the expected files")]
    public async Task APackageThatBreaksARule_IsRefused(string defect, string expectedMessage)
    {
        RequireBash();
        using TempDirectory directory = new();
        Spec spec = new();
        switch (defect)
        {
            case "FileNamedForAnotherVersion": spec.FileVersion = "0.1.1"; break;
            case "NuspecVersionDiffers": spec.NuspecVersion = "0.1.1"; break;
            case "EfCoreAboveThePin": spec.Dependencies[0] = "Microsoft.EntityFrameworkCore 10.0.16"; break;
            case "FourthDependency": spec.Dependencies.Add("Newtonsoft.Json 13.0.3"); break;
            case "RelationalMissing": spec.Dependencies.RemoveAt(1); break;
            case "LoggingAbstractionsMissing": spec.Dependencies.RemoveAt(2); break;
            case "LoggingAbstractionsAboveThePin": spec.Dependencies[2] = "Microsoft.Extensions.Logging.Abstractions 10.0.16"; break;
            case "AnotherPackageInPlaceOfLoggingAbstractions": spec.Dependencies[2] = "Newtonsoft.Json 10.0.15"; break;
            case "DependencyTagInAnotherShape": spec.ExtraDependencyTag = "<dependency version=\"13.0.3\" id=\"Newtonsoft.Json\" />"; break;
            case "DependencyTagOnTheSameLine": spec.BeforeTheFirstDependency = "<dependency id=\"Newtonsoft.Json\" version=\"13.0.3\" />"; break;
            case "DependencyTagBrokenAfterItsName": spec.ExtraDependencyTag = "<dependency\n          id=\"Newtonsoft.Json\" version=\"13.0.3\" />"; break;
            case "TwoDependencyGroups": spec.AddSecondGroup = true; break;
            case "SecondGroupOnTheSameLine": spec.BeforeTheGroup = "<group targetFramework=\"net8.0\"></group>"; break;
            case "NoDependencyGroup": spec.NoGroup = true; break;
            case "ExtraLibrary": spec.NupkgEntries.Add("lib/net10.0/Extra.dll"); break;
            case "SymbolsInsideThePackage": spec.NupkgEntries.Add($"lib/net10.0/{Id}.pdb"); break;
            case "LicenceMissing": spec.License = []; break;
            case "LicenceDiffers": spec.License = Encoding.UTF8.GetBytes("another licence"); break;
            case "ReadmeDiffers": spec.Readme = Encoding.UTF8.GetBytes("another readme"); break;
            case "LicenceExpressionDiffers": spec.LicenseExpression = "MIT"; break;
            case "LicenceExpressionIsOrLater": spec.LicenseExpression = "GPL-3.0-or-later"; break;
            case "PackageTypesPresent": spec.PackageTypes = true; break;
            case "NuspecIdDiffers": spec.NupkgNuspecId = "Other.Package"; break;
            case "SnupkgNuspecVersionDiffers": spec.SnupkgNuspecVersion = "0.1.1"; break;
            case "TwoPackages": spec.Nupkgs = 2; break;
            case "SymbolPackageMissing": spec.Snupkg = false; break;
            case "SymbolPackageNamedForAnotherVersion": spec.SnupkgFileVersion = "0.1.1"; break;
            case "ExtraFileInTheSymbolPackage": spec.SnupkgEntries.Add("lib/net10.0/Extra.pdb"); break;
            default: Assert.Fail("no such defect " + defect); break;
        }

        Write(directory.Path, spec);

        (int exit, _, string error) = await Run(directory.Path, "0.1.0");

        Assert.AreEqual(1, exit, "the script must refuse: " + defect);
        Assert.Contains(expectedMessage, error);
    }

    [TestMethod]
    [DataRow("v0.1.0")]
    [DataRow("0.1")]
    [DataRow("")]
    public async Task AnExpectedVersionThatIsNotSemVer_IsRefused(string version)
    {
        RequireBash();
        using TempDirectory directory = new();
        Write(directory.Path, new Spec());

        (int exit, _, string error) = await Run(directory.Path, version);

        Assert.AreEqual(1, exit);
        Assert.Contains("is not a SemVer version", error);
    }

    [TestMethod]
    public async Task ADirectoryThatDoesNotExist_IsRefused()
    {
        RequireBash();
        using TempDirectory directory = new();

        (int exit, _, string error) = await Run(directory.Combine("missing"), "0.1.0");

        Assert.AreEqual(1, exit);
        Assert.Contains("is not a directory", error);
    }

    private static void RequireBash() => TestProcess.Require("bash", "unzip");

    private static Task<(int Exit, string Output, string Error)> Run(string directory, string version) =>
        TestProcess.RunAsync("bash", [Script, directory, version]);

    // Writes the files of a package the way NuGet lays them out, with the nuspec NuGet writes (one dependency tag per line).
    private static void Write(string directory, Spec spec)
    {
        for (int i = 0; i < spec.Nupkgs; i++)
        {
            string name = i == 0 ? $"{Id}.{spec.FileVersion}.nupkg" : $"{Id}.{spec.FileVersion}-second.nupkg";
            List<string> entries = [.. spec.NupkgEntries];
            if (spec.License.Length > 0)
            {
                entries.Add("LICENSE");
            }

            Zip(Path.Combine(directory, name), spec, entries, symbols: false);
        }

        if (spec.Snupkg)
        {
            Zip(Path.Combine(directory, $"{Id}.{spec.SnupkgFileVersion ?? spec.FileVersion}.snupkg"), spec, spec.SnupkgEntries, symbols: true);
        }
    }

    private static void Zip(string path, Spec spec, List<string> entries, bool symbols)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(zip, "[Content_Types].xml", Encoding.UTF8.GetBytes("<Types />"));
        Add(zip, "_rels/.rels", Encoding.UTF8.GetBytes("<Relationships />"));
        Add(zip, $"package/services/metadata/core-properties/{Guid.NewGuid():N}.psmdcp", Encoding.UTF8.GetBytes("<coreProperties />"));
        Add(zip, $"{Id}.nuspec", Encoding.UTF8.GetBytes(Nuspec(spec, symbols)));
        foreach (string entry in entries)
        {
            Add(zip, entry, entry switch
            {
                "LICENSE" => spec.License,
                "README.md" => spec.Readme,
                _ => Encoding.UTF8.GetBytes("content of " + entry),
            });
        }
    }

    private static void Add(ZipArchive zip, string name, byte[] content)
    {
        using Stream stream = zip.CreateEntry(name).Open();
        stream.Write(content);
    }

    // The nuspec NuGet writes: the .nupkg one carries the licence expression, the .snupkg one the SymbolsPackage type.
    private static string Nuspec(Spec spec, bool symbols)
    {
        StringBuilder builder = new();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        builder.AppendLine("<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\">");
        builder.AppendLine("  <metadata>");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    <id>{(symbols ? Id : spec.NupkgNuspecId)}</id>");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    <version>{(symbols ? spec.SnupkgNuspecVersion ?? spec.NuspecVersion : spec.NuspecVersion)}</version>");
        if (symbols)
        {
            builder.AppendLine("    <packageTypes>");
            builder.AppendLine("      <packageType name=\"SymbolsPackage\" />");
            builder.AppendLine("    </packageTypes>");
        }
        else
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"    <license type=\"expression\">{spec.LicenseExpression}</license>");
            if (spec.PackageTypes)
            {
                builder.AppendLine("    <packageTypes>");
                builder.AppendLine("      <packageType name=\"Template\" />");
                builder.AppendLine("    </packageTypes>");
            }
        }

        builder.AppendLine("    <dependencies>");
        for (int group = 0; group < (spec.NoGroup ? 0 : spec.AddSecondGroup ? 2 : 1); group++)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"      {spec.BeforeTheGroup}<group targetFramework=\"{(group == 0 ? "net10.0" : "net8.0")}\">");
            string before = spec.BeforeTheFirstDependency;
            foreach (string dependency in spec.Dependencies)
            {
                string[] parts = dependency.Split(' ');
                builder.AppendLine(CultureInfo.InvariantCulture, $"        {before}<dependency id=\"{parts[0]}\" version=\"{parts[1]}\" exclude=\"Build,Analyzers\" />");
                before = string.Empty;
            }

            if (spec.ExtraDependencyTag is not null)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"        {spec.ExtraDependencyTag}");
            }

            builder.AppendLine("      </group>");
        }

        builder.AppendLine("    </dependencies>");
        builder.AppendLine("  </metadata>");
        builder.AppendLine("</package>");
        return builder.ToString();
    }
}
