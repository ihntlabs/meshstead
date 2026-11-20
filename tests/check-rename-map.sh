#!/usr/bin/env bash
# The proof of microVM plan T4c: the renames reached the tests only through tests/rename-map.sed. Every file under tests/ in
# <base>, passed through `sed -f tests/rename-map.sed`, must equal the same file in the working tree byte for byte, and no test
# file may be added or deleted, except the files named below. The default base is 0e3a329, origin/dev just before the renames
# (T4b merged), so the proof still holds after this is merged; a later base that already has the renames does not.
#
#   tests/check-rename-map.sh [base]
#
# Exit 0 when every file matches; otherwise each differing, added or deleted file is listed and the exit is 1.
set -euo pipefail
export LC_ALL=C

base=${1:-0e3a32957a321ce979176aac1e59893331ee9d06}
cd "$(git rev-parse --show-toplevel)"

# Edited by hand, and why. Nothing else under tests/ may differ from the script's output.
exceptions=(
    # The tooling of this proof itself (new files).
    tests/rename-map.sed
    tests/check-rename-map.sh
    # A global using of Meshstead.Sandbox.Containers: the container runner, placement and backend constants the renamed tests name
    # live there, and sed cannot add a using to only the files that need one.
    tests/Meshstead.Sandbox.Tests/Meshstead.Sandbox.Tests.csproj
)

is_exception() {
    local f
    for f in "${exceptions[@]}"; do [[ $1 == "$f" ]] && return 0; done
    return 1
}

git rev-parse --verify --quiet "$base^{commit}" >/dev/null || { echo "no such commit: $base" >&2; exit 2; }
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

git ls-tree -r --name-only "$base" -- tests | sort >"$tmp/before"
git ls-files -- tests | sort >"$tmp/after"

failed=0 checked=0
while IFS= read -r f; do
    is_exception "$f" && continue
    if ! grep -qxF -- "$f" "$tmp/after"; then echo "deleted: $f"; failed=1; continue; fi
    if [[ ! -f $f ]]; then echo "deleted (not on disk): $f"; failed=1; continue; fi
    git show "$base:$f" | sed -f tests/rename-map.sed >"$tmp/expected"
    if ! cmp -s "$tmp/expected" "$f"; then
        echo "differs from the script's output: $f"
        diff -u --label "$base:$f | sed -f tests/rename-map.sed" --label "$f" "$tmp/expected" "$f" | head -20 || true
        failed=1
    fi
    checked=$((checked + 1))
done <"$tmp/before"

while IFS= read -r f; do
    is_exception "$f" && continue
    grep -qxF -- "$f" "$tmp/before" || { echo "added: $f"; failed=1; }
done <"$tmp/after"

for f in "${exceptions[@]}"; do
    git ls-tree --name-only "$base" -- "$f" | grep -q . && ! cmp -s <(git show "$base:$f" | sed -f tests/rename-map.sed) "$f" \
        && echo "named exception, edited by hand: $f"
done

if [[ $failed -ne 0 ]]; then echo "FAIL: the tests are not origin's tests through the rename map" >&2; exit 1; fi
echo "OK: $checked files under tests/ are $base's through tests/rename-map.sed, byte for byte (exceptions: ${#exceptions[@]})"
