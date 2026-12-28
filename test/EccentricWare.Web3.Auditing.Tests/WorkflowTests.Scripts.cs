using System.Globalization;

namespace EccentricWare.Web3.Auditing.Tests;

// The expected text of every run: script, and the behaviour of two scripts in release.yml, which are security checks that text rules cannot judge: the step that resolves the version
// (the tag must equal the props Version) and the step that checks the release commit. Each test takes the run: block of the real step,
// runs it under `bash -eo pipefail` as GitHub's bash shell does, and asserts exit codes, outputs and files. The version step runs with
// a fake dotnet that prints a chosen props version; the guard step runs in a scratch git repository. Tag texts that look like shell
// commands must neither run nor be accepted. Where bash (or git) is missing these tests skip on a developer machine and fail on GitHub Actions.
public sealed partial class WorkflowTests
{
    private const string VersionStepId = "id: version";

    // ---- Every run: script of the two workflows, as ScriptProblems compares them. A change to a script is made here too, on purpose. ----

    private const string InstallFolderScript = "echo \"DOTNET_INSTALL_DIR=$RUNNER_TEMP/dotnet\" >> \"$GITHUB_ENV\"";

    private const string SdkBandScript = """
        |
        dotnet --list-sdks
        sdk="$(dotnet --version)"
        echo "SDK $sdk from $(command -v dotnet), DOTNET_ROOT=$DOTNET_ROOT"
        [[ "$sdk" == 10.0.1* ]]
        [[ "$(command -v dotnet)" == "$DOTNET_INSTALL_DIR/dotnet" ]]
        [[ "$DOTNET_ROOT" == "$DOTNET_INSTALL_DIR" ]]
        """;

    private const string RestoreScript = "dotnet restore EccentricWare.Web3.Auditing.slnx";

    private const string BuildScript = "dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore";

    private const string VulnerableScript = """
        |
        dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive | tee "$RUNNER_TEMP/vulnerable.log"
        if grep -q "has the following vulnerable packages" "$RUNNER_TEMP/vulnerable.log"; then
          echo "A project resolves a vulnerable package (see above)." >&2
          exit 1
        fi
        """;

    private const string ReleaseGuardScript = """
        |
        if [[ "$(git rev-parse HEAD)" != "$GITHUB_SHA" ]]; then
          echo "The checked-out commit is not the release commit $GITHUB_SHA (was the tag moved?)." >&2
          exit 1
        fi
        if ! git merge-base --is-ancestor "$GITHUB_SHA" origin/main; then
          echo "Commit $GITHUB_SHA is not reachable from origin/main. Merge it first, then publish the release." >&2
          exit 1
        fi
        """;

    private const string VersionScript = """
        |
        semver='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(\.(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*)?$'
        props_version="$(dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version)"
        if [[ ! "$props_version" =~ $semver ]]; then
          printf 'The Version in Directory.Build.props is not a SemVer version: %s\n' "$props_version" >&2
          exit 1
        fi
        echo "package-version=$props_version" >> "$GITHUB_OUTPUT"

        if [[ "$GITHUB_EVENT_NAME" != release ]]; then
          printf 'Not a release event: the gates run for version %s and publishing is skipped.\n' "$props_version"
          echo "release-version=" >> "$GITHUB_OUTPUT"
          exit 0
        fi
        tag_version="${TAG_NAME#v}"
        if [[ ! "$tag_version" =~ $semver ]]; then
          printf 'The release tag %s is not a SemVer version (v1.2.3 or 1.2.3).\n' "$TAG_NAME" >&2
          exit 1
        fi
        if [[ "$tag_version" != "$props_version" ]]; then
          printf 'The release tag %s does not equal the Version in Directory.Build.props (%s). Nothing is published.\n' "$TAG_NAME" "$props_version" >&2
          exit 1
        fi
        echo "release-version=$props_version" >> "$GITHUB_OUTPUT"
        """;

    private const string ReleaseTestScript = "dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m";

    private const string PackScript = "dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o artifacts/packages /p:RepositoryCommit=\"$GITHUB_SHA\"";

    private const string CheckPackageScript = "bash scripts/check-package.sh artifacts/packages \"$PACKAGE_VERSION\"";

    private const string RecordScript = """
        |
        cd artifacts/packages
        sha256sum -- *.nupkg *.snupkg > package-hashes.sha256
        cat package-hashes.sha256
        echo "sha256=$(sha256sum package-hashes.sha256 | cut -d' ' -f1)" >> "$GITHUB_OUTPUT"
        """;

    private const string CiTestScript = """
        >
        dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
        --logger "trx;LogFileName=test-results.trx" --results-directory TestResults
        """;

    private const string CiInvariantTestScript = """
        >
        dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
        --logger "trx;LogFileName=test-results-invariant.trx" --results-directory TestResults
        """;

    private const string CiPackAndCheckScript = """
        |
        dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o "$RUNNER_TEMP/packages" /p:RepositoryCommit="$GITHUB_SHA"
        version="$(dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version)"
        bash scripts/check-package.sh "$RUNNER_TEMP/packages" "$version"
        """;

    private const string HeavyTestScript = """
        >
        dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 17m
        --filter "TestCategory=PostgresHeavy"
        --logger "trx;LogFileName=test-results-postgres-heavy.trx" --results-directory TestResults
        """;

    private static string[] CiSetUpScripts => [InstallFolderScript, SdkBandScript, RestoreScript, BuildScript];

    private static string[] CiScripts => [.. CiSetUpScripts, CiTestScript, CiInvariantTestScript, VulnerableScript, CiPackAndCheckScript, .. CiSetUpScripts, HeavyTestScript];

    // The publish job's scripts are those of PublishSteps.
    private static string[] ReleaseScripts =>
        [ReleaseGuardScript, InstallFolderScript, SdkBandScript, VersionScript, RestoreScript, BuildScript, ReleaseTestScript, ReleaseTestScript, VulnerableScript, PackScript, CheckPackageScript, RecordScript, .. PublishSteps.SelectMany(Scripts)];

    // The step is found by one exact code line; its run: block is returned dedented, ready to run as a script.
    private static string StepScript(string marker)
    {
        string[] lines = Lines(Read("release.yml"));
        Step step = Steps(lines, JobRange(lines, "gates")).Single(s => s.Text.Split('\n').Any(l => l.Trim() == marker));
        string[] block = RunBlocks(lines[step.Start..step.End]).Single().Split('\n');
        int indent = block.Where(l => l.Trim().Length > 0).Min(Indent);
        return string.Join('\n', block.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart())) + "\n";
    }

    private static Task<(int Exit, string Output, string Error)> RunStep(string scriptPath, string directory, Dictionary<string, string> environment) =>
        TestProcess.RunAsync("bash", ["-eo", "pipefail", scriptPath], directory, environment);

    private static void RequireTools(params string[] tools) => TestProcess.Require(tools);

    [TestMethod]
    public void AMissingTool_FailsOnGitHubActions_AndSkipsElsewhere()
    {
        string[] missing = ["no-such-tool-for-the-workflow-tests"];
        Assert.ThrowsExactly<AssertFailedException>(() => TestProcess.RequireOnPath("true", missing));
        Assert.ThrowsExactly<AssertInconclusiveException>(() => TestProcess.RequireOnPath(null, missing));
        Assert.ThrowsExactly<AssertInconclusiveException>(() => TestProcess.RequireOnPath("false", missing));
        if (!OperatingSystem.IsWindows())
        {
            TestProcess.RequireOnPath("true", ["sh"]);
        }
    }

    [TestMethod]
    [DataRow("release", "v0.1.0", "0.1.0", 0, "package-version=0.1.0|release-version=0.1.0", "")]
    [DataRow("release", "0.1.0", "0.1.0", 0, "package-version=0.1.0|release-version=0.1.0", "")]
    [DataRow("workflow_dispatch", "", "0.1.0", 0, "package-version=0.1.0|release-version=", "Not a release event")]
    [DataRow("release", "v0.1.1", "0.1.0", 1, null, "does not equal the Version in Directory.Build.props (0.1.0)")]
    [DataRow("release", "0.1.0-rc.1", "0.1.0", 1, null, "does not equal the Version in Directory.Build.props (0.1.0)")]
    [DataRow("release", "v0.1", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "vv0.1.0", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "V0.1.0", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v01.1.0", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v0.1.0+build", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", " v0.1.0", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v0.1.0\n", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v0.1.0$(touch PWNED)", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v0.1.0;touch PWNED", "0.1.0", 1, null, "is not a SemVer version")]
    [DataRow("release", "v0.1.0", "0.1.0+meta", 1, "", "The Version in Directory.Build.props is not a SemVer version: 0.1.0+meta")]
    [DataRow("workflow_dispatch", "", "0.1.0+meta", 1, "", "The Version in Directory.Build.props is not a SemVer version: 0.1.0+meta")]
    public async Task TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText(string eventName, string tag, string propsVersion, int expectedExit, string? expectedOutputs, string expectedMessage)
    {
        RequireTools("bash");
        using TempDirectory area = new();
        string bin = Directory.CreateDirectory(area.Combine("bin")).FullName;
        string work = Directory.CreateDirectory(area.Combine("work")).FullName;
        string dotnet = Path.Combine(bin, "dotnet");
        File.WriteAllText(dotnet, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$(dirname \"$0\")/calls.log\"\nprintf '%s\\n' '" + propsVersion + "'\n");
        UnixModes.Set(dotnet, UnixModes.OwnerAll);
        string script = area.Combine("step.sh");
        File.WriteAllText(script, StepScript(VersionStepId));
        string output = area.Combine("github-output");
        File.WriteAllText(output, string.Empty);

        (int exit, string standardOutput, string standardError) = await RunStep(script, work, new()
        {
            ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["GITHUB_OUTPUT"] = output,
            ["GITHUB_EVENT_NAME"] = eventName,
            ["TAG_NAME"] = tag,
        });

        string[] outputs = [.. File.ReadAllLines(output)];
        Assert.AreEqual(expectedExit, exit, $"tag '{tag}' event {eventName}: {standardError}");
        Assert.Contains(expectedMessage, expectedExit == 0 ? standardOutput : standardError);
        Assert.IsFalse(File.Exists(Path.Combine(work, "PWNED")), "the tag text was run as a command");
        Assert.Contains("msbuild src/EccentricWare.Web3.Auditing -getProperty:Version", File.ReadAllText(Path.Combine(bin, "calls.log")), "the step must read the version from the project with msbuild");
        if (expectedOutputs is null)
        {
            // A refused tag may leave package-version behind, but never a release-version: that output is what the publish job needs.
            Assert.IsFalse(outputs.Any(l => l.StartsWith("release-version=", StringComparison.Ordinal)), "a refused tag wrote release-version: " + string.Join(" | ", outputs));
        }
        else
        {
            Assert.AreEqual(expectedOutputs, string.Join('|', outputs));
        }
    }

    [TestMethod]
    [DataRow("TheTipOfMain", 0, "")]
    [DataRow("AnOlderCommitOnMain", 0, "")]
    [DataRow("ACommitThatIsNotOnMain", 1, "is not reachable from origin/main")]
    [DataRow("TheTagMovedToAnUnmergedCommit", 1, "is not the release commit")]
    [DataRow("TheTagMovedToAnOlderCommit", 1, "is not the release commit")]
    [DataRow("NoOriginMain", 1, "is not reachable from origin/main")]
    public async Task TheMainGuardStep_AcceptsOnlyTheCheckedOutReleaseCommitThatIsOnMain(string scenario, int expectedExit, string expectedMessage)
    {
        RequireTools("bash", "git");
        using TempDirectory area = new();
        string repository = Directory.CreateDirectory(area.Combine("repository")).FullName;
        string script = area.Combine("step.sh");
        File.WriteAllText(script, StepScript(GuardStepName));

        // A (older, on main), B (tip of main, origin/main), C (on a branch only).
        await Git(repository, "init", "-q", "-b", "main");
        await Git(repository, "commit", "-q", "--allow-empty", "-m", "a");
        await Git(repository, "commit", "-q", "--allow-empty", "-m", "b");
        if (scenario != "NoOriginMain")
        {
            await Git(repository, "update-ref", "refs/remotes/origin/main", "HEAD");
        }

        await Git(repository, "checkout", "-q", "-b", "feature");
        await Git(repository, "commit", "-q", "--allow-empty", "-m", "c");
        string a = await Git(repository, "rev-parse", "main~1");
        string b = await Git(repository, "rev-parse", "main");
        string c = await Git(repository, "rev-parse", "feature");

        // The commit the checkout produced, and the commit the release event named.
        (string checkedOut, string eventSha) = scenario switch
        {
            "TheTipOfMain" or "NoOriginMain" => (b, b),
            "AnOlderCommitOnMain" => (a, a),
            "ACommitThatIsNotOnMain" => (c, c),
            "TheTagMovedToAnUnmergedCommit" => (c, b),
            "TheTagMovedToAnOlderCommit" => (a, b),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "no such scenario"),
        };
        await Git(repository, "checkout", "-q", "--detach", checkedOut);

        Dictionary<string, string> environment = GitEnvironment();
        environment["GITHUB_SHA"] = eventSha;
        (int exit, _, string error) = await RunStep(script, repository, environment);

        Assert.AreEqual(expectedExit, exit, $"{scenario}: {error}");
        Assert.Contains(expectedMessage, error);
    }

    private static Dictionary<string, string> GitEnvironment() => new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_SYSTEM"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_AUTHOR_NAME"] = "test",
        ["GIT_AUTHOR_EMAIL"] = "test@example.invalid",
        ["GIT_COMMITTER_NAME"] = "test",
        ["GIT_COMMITTER_EMAIL"] = "test@example.invalid",
    };

    // Runs git in the scratch repository and returns its trimmed standard output.
    private static async Task<string> Git(string repository, params string[] arguments)
    {
        (int exit, string output, string error) = await TestProcess.RunAsync("git", arguments, repository, GitEnvironment());
        Assert.AreEqual(0, exit, string.Create(CultureInfo.InvariantCulture, $"git {string.Join(' ', arguments)} failed: {error}"));
        return output.Trim();
    }
}
