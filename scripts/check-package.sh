#!/usr/bin/env bash
# Checks the packed EccentricWare.Web3.Auditing files before they are used or published.
#
# Usage: scripts/check-package.sh <directory> <expected-version>
#
# <directory> is the output folder of `dotnet pack` and <expected-version> is the Version in Directory.Build.props
# (`dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version`). Exits 0 and prints "Package OK" when
#   - the directory holds exactly one .nupkg and one .snupkg, named EccentricWare.Web3.Auditing.<expected-version>;
#   - both nuspec files carry that id and version;
#   - the nuspec has one dependency group (net10.0) with exactly Microsoft.EntityFrameworkCore,
#     Microsoft.EntityFrameworkCore.Relational and Microsoft.Extensions.Logging.Abstractions, each at 10.0.15 (the approved pins;
#     BuildInputTests holds the same facts in the sources);
#   - the .nupkg holds nothing but the library, its XML documentation, LICENSE, README.md and package metadata, and its
#     LICENSE and README.md are the repository's LICENSE and src/EccentricWare.Web3.Auditing/README.md, byte for byte; the
#     .snupkg holds nothing but the pdb and package metadata;
#   - the .nupkg nuspec declares the licence expression GPL-3.0-only and has no packageTypes element.
# Any other result prints what differs to stderr and exits 1. Needs bash, unzip, sed, grep, wc, diff and cmp.
set -euo pipefail

die() {
  echo "check-package: $*" >&2
  exit 1
}

(($# == 2)) || die "usage: scripts/check-package.sh <directory> <expected-version>"
directory="$1"
version="$2"
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
id="EccentricWare.Web3.Auditing"
ef_version="10.0.15"
logging_version="10.0.15"

# Strict SemVer 2.0.0 without build metadata (NuGet drops "+metadata" from the package version and file name).
semver='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(\.(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*)?$'
[[ "$version" =~ $semver ]] || die "the expected version '$version' is not a SemVer version"
[[ -d "$directory" ]] || die "$directory is not a directory"

# Exactly one of each file, named for the expected version.
shopt -s nullglob
nupkgs=("$directory"/*.nupkg)
snupkgs=("$directory"/*.snupkg)
shopt -u nullglob
((${#nupkgs[@]} == 1)) || die "expected exactly one .nupkg in $directory, found ${#nupkgs[@]}"
((${#snupkgs[@]} == 1)) || die "expected exactly one .snupkg in $directory, found ${#snupkgs[@]}"
nupkg="${nupkgs[0]}"
snupkg="${snupkgs[0]}"
[[ "$(basename "$nupkg")" == "$id.$version.nupkg" ]] || die "$(basename "$nupkg") is not $id.$version.nupkg"
[[ "$(basename "$snupkg")" == "$id.$version.snupkg" ]] || die "$(basename "$snupkg") is not $id.$version.snupkg"

# The entry names of a package, sorted, with the generated name of the package-properties part replaced.
entries() {
  unzip -Z1 "$1" |
    sed 's#^package/services/metadata/core-properties/[0-9a-f]\{32\}\.psmdcp$#package/services/metadata/core-properties/<generated>.psmdcp#' |
    LC_ALL=C sort
}

# Fails with a diff when the entries of a package are not exactly the expected ones.
check_entries() {
  local file="$1" expected="$2"
  diff <(printf '%s\n' "$expected" | LC_ALL=C sort) <(entries "$file") >&2 ||
    die "$(basename "$file") does not hold exactly the expected files (< expected, > found)"
}

check_entries "$nupkg" "[Content_Types].xml
_rels/.rels
package/services/metadata/core-properties/<generated>.psmdcp
$id.nuspec
lib/net10.0/$id.dll
lib/net10.0/$id.xml
LICENSE
README.md"
check_entries "$snupkg" "[Content_Types].xml
_rels/.rels
package/services/metadata/core-properties/<generated>.psmdcp
$id.nuspec
lib/net10.0/$id.pdb"

# The packed LICENSE and README.md are the repository's files.
unzip -p "$nupkg" LICENSE | cmp -s - "$repo_root/LICENSE" || die "the LICENSE in $(basename "$nupkg") differs from the repository's LICENSE"
unzip -p "$nupkg" README.md | cmp -s - "$repo_root/src/$id/README.md" || die "the README.md in $(basename "$nupkg") differs from src/$id/README.md"

# Both nuspec files name the package and the expected version.
for package in "$nupkg" "$snupkg"; do
  nuspec="$(unzip -p "$package" "$id.nuspec")"
  [[ "$(sed -n 's:.*<id>\([^<]*\)</id>.*:\1:p' <<<"$nuspec")" == "$id" ]] || die "$(basename "$package"): the nuspec id is not $id"
  [[ "$(sed -n 's:.*<version>\([^<]*\)</version>.*:\1:p' <<<"$nuspec")" == "$version" ]] || die "$(basename "$package"): the nuspec version is not $version"
done

# The .nupkg declares the licence expression and is an ordinary library package (a symbols package carries a packageTypes element, the .nupkg must not).
nuspec="$(unzip -p "$nupkg" "$id.nuspec")"
grep -qF '<license type="expression">GPL-3.0-only</license>' <<<"$nuspec" || die "the nuspec does not declare <license type=\"expression\">GPL-3.0-only</license>"
if grep -q '<packageTypes' <<<"$nuspec"; then
  die "the nuspec must not have a packageTypes element"
fi

# The dependency group of the .nupkg: one group for net10.0 and exactly the three approved packages. Every <dependency> tag
# must be one the sed expression reads (id first, then version), so a tag in another shape cannot slip past it.
# The counts are compared as numbers, because some wc pad them with spaces. Occurrences are counted, not lines: two
# tags on one line, or a tag broken after its name, are still counted. "|| true" lets a
# count of none reach the message below (grep then fails, and pipefail would end the script without one).
groups="$(grep -oE '<group([[:space:]/>]|$)' <<<"$nuspec" | wc -l || true)"
tags="$(grep -oE '<dependency([[:space:]/>]|$)' <<<"$nuspec" | wc -l || true)"
if ((groups != 1)) || ! grep -q '<group targetFramework="net10.0">' <<<"$nuspec"; then
  die "the nuspec must have exactly one dependency group, for net10.0"
fi
found="$(sed -n 's:.*<dependency id="\([^"]*\)" version="\([^"]*\)".*:\1 \2:p' <<<"$nuspec" | LC_ALL=C sort)"
expected="Microsoft.EntityFrameworkCore $ef_version
Microsoft.EntityFrameworkCore.Relational $ef_version
Microsoft.Extensions.Logging.Abstractions $logging_version"
((tags == 3)) && [[ "$found" == "$expected" ]] || die "the nuspec dependencies are not exactly Microsoft.EntityFrameworkCore and Microsoft.EntityFrameworkCore.Relational at $ef_version and Microsoft.Extensions.Logging.Abstractions at $logging_version; found:
$found"

echo "Package OK: $(basename "$nupkg") and $(basename "$snupkg") (version $version, dependencies exactly the two EF Core packages at $ef_version and Microsoft.Extensions.Logging.Abstractions at $logging_version)"
