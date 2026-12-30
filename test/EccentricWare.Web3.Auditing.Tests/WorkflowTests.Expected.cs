namespace EccentricWare.Web3.Auditing.Tests;

// Every code line of the two workflows (see CodeLines): a change to a workflow is made here too, on purpose, and reviewed as such.
public sealed partial class WorkflowTests
{
    private const string CiWorkflow = """
        name: CI
        on:
          push:
            branches: [main]
          pull_request:
          workflow_dispatch:
        permissions:
          contents: read
        concurrency:
          group: ci-${{ github.event_name }}-${{ github.event_name == 'pull_request' && github.ref || github.run_id }}
          cancel-in-progress: ${{ github.event_name == 'pull_request' }}
        defaults:
          run:
            shell: bash
        env:
          DOTNET_NOLOGO: "true"
          DOTNET_CLI_TELEMETRY_OPTOUT: "true"
        jobs:
          build-test-pack:
            name: Build, test and pack
            runs-on: ubuntu-24.04
            timeout-minutes: 30
            steps:
              - uses: actions/checkout@<pin>
                with:
                  persist-credentials: false
              - name: Use a private .NET install folder
                run: echo "DOTNET_INSTALL_DIR=$RUNNER_TEMP/dotnet" >> "$GITHUB_ENV"
              - uses: actions/setup-dotnet@<pin>
                with:
                  dotnet-version: 10.0.1xx
              - name: Check SDK band
                run: |
                  dotnet --list-sdks
                  sdk="$(dotnet --version)"
                  echo "SDK $sdk from $(command -v dotnet), DOTNET_ROOT=$DOTNET_ROOT"
                  [[ "$sdk" == 10.0.1* ]]
                  [[ "$(command -v dotnet)" == "$DOTNET_INSTALL_DIR/dotnet" ]]
                  [[ "$DOTNET_ROOT" == "$DOTNET_INSTALL_DIR" ]]
              - name: Restore
                run: dotnet restore EccentricWare.Web3.Auditing.slnx
              - name: Build
                run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore
              - name: Test
                run: >
                  dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
                  --logger "trx;LogFileName=test-results.trx" --results-directory TestResults
              - name: Test with invariant globalization
                env:
                  DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: "1"
                run: >
                  dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
                  --logger "trx;LogFileName=test-results-invariant.trx" --results-directory TestResults
              - name: Check for vulnerable packages
                run: |
                  dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive | tee "$RUNNER_TEMP/vulnerable.log"
                  if grep -q "has the following vulnerable packages" "$RUNNER_TEMP/vulnerable.log"; then
                    echo "A project resolves a vulnerable package (see above)." >&2
                    exit 1
                  fi
              - name: Pack and check the package
                run: |
                  dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o "$RUNNER_TEMP/packages" /p:RepositoryCommit="$GITHUB_SHA"
                  version="$(dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version)"
                  bash scripts/check-package.sh "$RUNNER_TEMP/packages" "$version" "$GITHUB_SHA"
              - name: Upload test results
                if: always()
                uses: actions/upload-artifact@<pin>
                with:
                  name: test-results
                  path: TestResults/
                  if-no-files-found: warn
                  retention-days: 14
          postgres-heavy:
            name: Large PostgreSQL tests
            runs-on: ubuntu-24.04
            timeout-minutes: 20
            steps:
              - uses: actions/checkout@<pin>
                with:
                  persist-credentials: false
              - name: Use a private .NET install folder
                run: echo "DOTNET_INSTALL_DIR=$RUNNER_TEMP/dotnet" >> "$GITHUB_ENV"
              - uses: actions/setup-dotnet@<pin>
                with:
                  dotnet-version: 10.0.1xx
              - name: Check SDK band
                run: |
                  dotnet --list-sdks
                  sdk="$(dotnet --version)"
                  echo "SDK $sdk from $(command -v dotnet), DOTNET_ROOT=$DOTNET_ROOT"
                  [[ "$sdk" == 10.0.1* ]]
                  [[ "$(command -v dotnet)" == "$DOTNET_INSTALL_DIR/dotnet" ]]
                  [[ "$DOTNET_ROOT" == "$DOTNET_INSTALL_DIR" ]]
              - name: Restore
                run: dotnet restore EccentricWare.Web3.Auditing.slnx
              - name: Build
                run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore
              - name: Test the large PostgreSQL tier
                env:
                  AUDITING_PG_HEAVY: "1"
                run: >
                  dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 17m
                  --filter "TestCategory=PostgresHeavy"
                  --logger "trx;LogFileName=test-results-postgres-heavy.trx" --results-directory TestResults
                  -- RunConfiguration.TreatNoTestsAsError=true MSTest.MapInconclusiveToFailed=true
              - name: Upload test results
                if: always()
                uses: actions/upload-artifact@<pin>
                with:
                  name: test-results-postgres-heavy
                  path: TestResults/
                  if-no-files-found: warn
                  retention-days: 14
        """;

    private const string ReleaseWorkflow = """
        name: Release
        on:
          release:
            types: [published]
          workflow_dispatch:
        permissions:
          contents: read
        defaults:
          run:
            shell: bash
        env:
          DOTNET_NOLOGO: "true"
          DOTNET_CLI_TELEMETRY_OPTOUT: "true"
        jobs:
          package:
            name: Build and check the package
            runs-on: ubuntu-24.04
            timeout-minutes: 15
            outputs:
              version: ${{ steps.version.outputs.release-version }}
              package-record-sha256: ${{ steps.record.outputs.sha256 }}
            steps:
              - uses: actions/checkout@<pin>
                with:
                  fetch-depth: 0
                  persist-credentials: false
              - name: Check the release commit is on main
                if: github.event_name == 'release'
                run: |
                  if [[ "$(git rev-parse HEAD)" != "$GITHUB_SHA" ]]; then
                    echo "The checked-out commit is not the release commit $GITHUB_SHA (was the tag moved?)." >&2
                    exit 1
                  fi
                  if ! git merge-base --is-ancestor "$GITHUB_SHA" origin/main; then
                    echo "Commit $GITHUB_SHA is not reachable from origin/main. Merge it first, then publish the release." >&2
                    exit 1
                  fi
              - name: Use a private .NET install folder
                run: echo "DOTNET_INSTALL_DIR=$RUNNER_TEMP/dotnet" >> "$GITHUB_ENV"
              - uses: actions/setup-dotnet@<pin>
                with:
                  dotnet-version: 10.0.1xx
              - name: Check SDK band
                run: |
                  dotnet --list-sdks
                  sdk="$(dotnet --version)"
                  echo "SDK $sdk from $(command -v dotnet), DOTNET_ROOT=$DOTNET_ROOT"
                  [[ "$sdk" == 10.0.1* ]]
                  [[ "$(command -v dotnet)" == "$DOTNET_INSTALL_DIR/dotnet" ]]
                  [[ "$DOTNET_ROOT" == "$DOTNET_INSTALL_DIR" ]]
              - name: Resolve version (the tag must equal the Version in Directory.Build.props)
                id: version
                env:
                  TAG_NAME: ${{ github.event.release.tag_name }}
                run: |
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
                  if [[ "$TAG_NAME" != "v$tag_version" || ! "$tag_version" =~ $semver ]]; then
                    printf 'The release tag %s is not a SemVer version with a leading v (v1.2.3).\n' "$TAG_NAME" >&2
                    exit 1
                  fi
                  if [[ "$tag_version" != "$props_version" ]]; then
                    printf 'The release tag %s does not equal the Version in Directory.Build.props (%s). Nothing is published.\n' "$TAG_NAME" "$props_version" >&2
                    exit 1
                  fi
                  echo "release-version=$props_version" >> "$GITHUB_OUTPUT"
              - name: Restore the library
                run: dotnet restore src/EccentricWare.Web3.Auditing
              - name: Build the library
                run: dotnet build src/EccentricWare.Web3.Auditing -c Release --no-restore
              - name: Pack
                run: dotnet pack src/EccentricWare.Web3.Auditing -c Release --no-build -o artifacts/packages /p:RepositoryCommit="$GITHUB_SHA"
              - name: Check the package
                env:
                  PACKAGE_VERSION: ${{ steps.version.outputs.package-version }}
                run: bash scripts/check-package.sh artifacts/packages "$PACKAGE_VERSION" "$GITHUB_SHA"
              - name: Record the package hashes
                id: record
                run: |
                  cd artifacts/packages
                  sha256sum -- *.nupkg *.snupkg > package-hashes.sha256
                  cat package-hashes.sha256
                  echo "sha256=$(sha256sum package-hashes.sha256 | cut -d' ' -f1)" >> "$GITHUB_OUTPUT"
              - uses: actions/upload-artifact@<pin>
                with:
                  name: packages
                  path: |
                    artifacts/packages/*.nupkg
                    artifacts/packages/*.snupkg
                    artifacts/packages/package-hashes.sha256
                  if-no-files-found: error
          gates:
            name: Release gates
            runs-on: ubuntu-24.04
            timeout-minutes: 45
            steps:
              - uses: actions/checkout@<pin>
                with:
                  persist-credentials: false
              - name: Check the tested commit is the release commit
                if: github.event_name == 'release'
                run: |
                  if [[ "$(git rev-parse HEAD)" != "$GITHUB_SHA" ]]; then
                    echo "The checked-out commit is not the release commit $GITHUB_SHA (was the tag moved?)." >&2
                    exit 1
                  fi
              - name: Use a private .NET install folder
                run: echo "DOTNET_INSTALL_DIR=$RUNNER_TEMP/dotnet" >> "$GITHUB_ENV"
              - uses: actions/setup-dotnet@<pin>
                with:
                  dotnet-version: 10.0.1xx
              - name: Check SDK band
                run: |
                  dotnet --list-sdks
                  sdk="$(dotnet --version)"
                  echo "SDK $sdk from $(command -v dotnet), DOTNET_ROOT=$DOTNET_ROOT"
                  [[ "$sdk" == 10.0.1* ]]
                  [[ "$(command -v dotnet)" == "$DOTNET_INSTALL_DIR/dotnet" ]]
                  [[ "$DOTNET_ROOT" == "$DOTNET_INSTALL_DIR" ]]
              - name: Restore
                run: dotnet restore EccentricWare.Web3.Auditing.slnx
              - name: Build
                run: dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-restore
              - name: Test
                run: dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
              - name: Test with invariant globalization
                env:
                  DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: "1"
                run: dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 10m
              - name: Test the large PostgreSQL tier
                env:
                  AUDITING_PG_HEAVY: "1"
                run: >
                  dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build --blame-hang-timeout 17m
                  --filter "TestCategory=PostgresHeavy"
                  -- RunConfiguration.TreatNoTestsAsError=true MSTest.MapInconclusiveToFailed=true
              - name: Check for vulnerable packages
                run: |
                  dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive | tee "$RUNNER_TEMP/vulnerable.log"
                  if grep -q "has the following vulnerable packages" "$RUNNER_TEMP/vulnerable.log"; then
                    echo "A project resolves a vulnerable package (see above)." >&2
                    exit 1
                  fi
          publish:
            name: Publish to nuget.org
            needs: [package, gates]
            if: github.event_name == 'release' && needs.package.outputs.version != ''
            runs-on: ubuntu-24.04
            timeout-minutes: 15
            environment: production
            permissions:
              contents: read
              id-token: write
            concurrency:
              group: nuget-publish
              cancel-in-progress: false
            steps:
              - uses: actions/download-artifact@<pin>
                with:
                  name: packages
                  path: packages
              - name: Verify the package record (no secret in this step)
                env:
                  RECORD_SHA256: ${{ needs.package.outputs.package-record-sha256 }}
                  VERSION: ${{ needs.package.outputs.version }}
                run: |
                  cd packages
                  [[ -n "$RECORD_SHA256" && -n "$VERSION" ]]
                  expected="$(printf '%s\n' "EccentricWare.Web3.Auditing.$VERSION.nupkg" "EccentricWare.Web3.Auditing.$VERSION.snupkg" package-hashes.sha256 | LC_ALL=C sort)"
                  [[ "$(find . -mindepth 1 -printf '%f\n' | LC_ALL=C sort)" == "$expected" ]]
                  echo "$RECORD_SHA256  package-hashes.sha256" | sha256sum --check --strict
                  sha256sum --check --strict package-hashes.sha256
                  [[ "$(wc -l < package-hashes.sha256)" == 2 ]]
              - name: Show the dotnet CLI
                run: dotnet --version
              - name: NuGet login (OIDC to a temporary API key)
                id: login
                uses: NuGet/login@<pin>
                with:
                  user: ${{ secrets.NUGET_USER }}
              - name: Push the package
                env:
                  NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}
                  VERSION: ${{ needs.package.outputs.version }}
                run: >
                  dotnet nuget push "packages/EccentricWare.Web3.Auditing.$VERSION.nupkg" --no-symbols
                  --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
              - name: Push the symbols
                env:
                  NUGET_API_KEY: ${{ steps.login.outputs.NUGET_API_KEY }}
                  VERSION: ${{ needs.package.outputs.version }}
                run: >
                  dotnet nuget push "packages/EccentricWare.Web3.Auditing.$VERSION.snupkg"
                  --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
        """;
}
