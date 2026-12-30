#!/usr/bin/env bash
# Checks the packed EccentricWare.Web3.Auditing files before they are used or published.
#
# Usage: scripts/check-package.sh <directory> <expected-version> <expected-commit>
#
# <directory> is the output folder of `dotnet pack` and <expected-version> is the Version in Directory.Build.props
# (`dotnet msbuild src/EccentricWare.Web3.Auditing -getProperty:Version`), <expected-commit> the 40-character hash of the
# commit that was packed. Exits 0 and prints "Package OK" when
#   - the directory holds exactly one .nupkg and one .snupkg, named EccentricWare.Web3.Auditing.<expected-version>;
#   - both nuspec files carry that id and version;
#   - the nuspec has one dependency group (net10.0) with exactly Microsoft.EntityFrameworkCore,
#     Microsoft.EntityFrameworkCore.Relational and Microsoft.Extensions.Logging.Abstractions, each at 10.0.15 (the approved pins;
#     BuildInputTests holds the same facts in the sources), each excluding only Build and Analyzers;
#   - the .nupkg holds nothing but the library, its XML documentation, LICENSE, README.md and package metadata, and its
#     LICENSE and README.md are the repository's LICENSE and src/EccentricWare.Web3.Auditing/README.md, byte for byte; the
#     .snupkg holds nothing but the pdb and package metadata;
#   - the .nupkg nuspec declares the licence expression GPL-3.0-only, names this repository and <expected-commit>, and has no
#     packageTypes element;
#   - the XML documentation documents types of the library;
#   - the DLL's informational version is <expected-version>+<expected-commit>;
#   - the pdb is the DLL's: the DLL's debug directory holds its id and its SHA-256 checksum.
# Any other result prints what differs to stderr and exits 1. Needs bash, unzip, sed, grep, sort, wc, diff, cmp, od, tr,
# cut, head, tail, basename, dirname, mktemp, rm and sha256sum, on a little-endian machine.
set -euo pipefail

die() {
  echo "check-package: $*" >&2
  exit 1
}

(($# == 3)) || die "usage: scripts/check-package.sh <directory> <expected-version> <expected-commit>"
directory="$1"
version="$2"
commit="$3"
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
id="EccentricWare.Web3.Auditing"
ef_version="10.0.15"
logging_version="10.0.15"

# Strict SemVer 2.0.0 without build metadata (NuGet drops "+metadata" from the package version and file name).
semver='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(\.(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*)?$'
[[ "$version" =~ $semver ]] || die "the expected version '$version' is not a SemVer version"
[[ "$commit" =~ ^[0-9a-f]{40}$ ]] || die "the expected commit '$commit' is not a 40-character commit hash"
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
# A pack on a checked-out branch names the branch too; a release packs a detached commit and names none.
repository="$(sed '/<repository /s/ branch="[^"]*"//' <<<"$nuspec")"
grep -qF "<repository type=\"git\" url=\"https://github.com/EccentricBlock/$id\" commit=\"$commit\" />" <<<"$repository" ||
  die "the nuspec does not name the repository https://github.com/EccentricBlock/$id at commit $commit"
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
# An exclude of Compile or Runtime would leave a consumer without the dependency, so the attribute is part of the shape.
found="$(sed -n 's:.*<dependency id="\([^"]*\)" version="\([^"]*\)" exclude="Build,Analyzers" />.*:\1 \2:p' <<<"$nuspec" | LC_ALL=C sort)"
expected="Microsoft.EntityFrameworkCore $ef_version
Microsoft.EntityFrameworkCore.Relational $ef_version
Microsoft.Extensions.Logging.Abstractions $logging_version"
((tags == 3)) && [[ "$found" == "$expected" ]] || die "the nuspec dependencies are not exactly Microsoft.EntityFrameworkCore and Microsoft.EntityFrameworkCore.Relational at $ef_version and Microsoft.Extensions.Logging.Abstractions at $logging_version, each with exclude=\"Build,Analyzers\"; found:
$found"

# What was built. The XML documentation is read whole first: grep -q would close the pipe on unzip.
xml="$(unzip -p "$nupkg" "lib/net10.0/$id.xml")"
grep -qF "<member name=\"T:$id." <<<"$xml" || die "the XML documentation documents no type of $id"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
unzip -p "$nupkg" "lib/net10.0/$id.dll" >"$work/dll"
unzip -p "$snupkg" "lib/net10.0/$id.pdb" >"$work/pdb"
od -An -v -tx1 "$work/dll" | tr -d ' \n' >"$work/dll.hex"
dll_holds() { grep -qF -- "$1" "$work/dll.hex"; }

# The AssemblyInformationalVersion attribute as the assembly stores it: a prolog, the length, the text and no named argument.
informational="$version+$commit"
dll_holds "0100$(printf '%02x' "${#informational}")$(printf '%s' "$informational" | od -An -v -tx1 | tr -d ' \n')0000" ||
  die "the DLL's informational version is not $informational"

# A portable PDB starts with the metadata signature BSJB, a version string whose length is at byte 12, and the stream headers,
# the first of them #Pdb. That stream starts with the 20-byte PDB id. The DLL's debug directory holds "RSDS" and the first
# 16 bytes of the id, and "SHA256", a zero byte and the checksum of the PDB with the id zeroed.
pdb_bytes() { od -An -v -tx1 -j "$1" -N "$2" "$work/pdb" | tr -d ' \n'; }
pdb_number() { od -An -v -tu4 -j "$1" -N 4 "$work/pdb" | tr -d ' \n'; }
[[ "$(pdb_bytes 0 4)" == 42534a42 ]] || die "the pdb is not a portable PDB"
header=$((16 + $(pdb_number 12) + 4))
[[ "$(pdb_bytes $((header + 8)) 4)" == 23506462 ]] || die "the pdb is not a portable PDB"
offset="$(pdb_number "$header")"
dll_holds "52534453$(pdb_bytes "$offset" 16)" || die "the pdb is not the DLL's: the DLL does not hold its id"
checksum="$({ head -c "$offset" "$work/pdb" && head -c 20 /dev/zero && tail -c +$((offset + 21)) "$work/pdb"; } | sha256sum | cut -d' ' -f1)"
dll_holds "53484132353600$checksum" || die "the pdb is not the DLL's: the DLL holds another checksum"

echo "Package OK: $(basename "$nupkg") and $(basename "$snupkg") (version $version, dependencies exactly the two EF Core packages at $ef_version and Microsoft.Extensions.Logging.Abstractions at $logging_version)"
