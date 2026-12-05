#!/usr/bin/env bash
# Runs FixSfi on a copy of tests/fixture and checks the result.
# Usage: tests/run-fixture-test.sh  (after: dotnet build FixSfi.sln -c Release)
set -euo pipefail

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
work_dir="$(mktemp -d)"
trap 'rm -rf "$work_dir"' EXIT

cp -r "$repo_root/tests/fixture/." "$work_dir/"
work_dir="$(cd "$work_dir" && pwd -P)"

set +e
output="$(dotnet run --project "$repo_root/FixSfi/FixSfi.csproj" --no-build -c Release -- "$work_dir")"
exit_code=$?
set -e
echo "$output"

fail() { echo "FAIL: $1" >&2; exit 1; }

[ "$exit_code" -eq 0 ] || fail "exit code $exit_code, expected 0"

expected="SFI_ID_LINE
DB_CODE_123
$work_dir/gis.ds
$work_dir/gis-1.ds
$work_dir/gis-2.ds"
[ "$(cat "$work_dir/gis.sfi")" = "$expected" ] || fail "unexpected gis.sfi content: $(cat "$work_dir/gis.sfi")"

backups=("$work_dir"/gis.[0-9]*.sfi)
[ -f "${backups[0]}" ] || fail "no backup file created"
cmp -s "${backups[0]}" "$repo_root/tests/fixture/gis.sfi" || fail "backup differs from the original"

grep -q '\[CASE FIXED\].*' <<<"$output" || fail "no case fix reported"
grep -q 'GIS-1.ds -> gis-1.ds' <<<"$output" || fail "case fix GIS-1.ds -> gis-1.ds not reported"
grep -q 'other.ds (the file is here, but its name does not match gis\*.ds)' <<<"$output" \
  || fail "removal of other.ds not reported"
grep -q 'missing.ds (the file is not in this folder)' <<<"$output" || fail "removal of missing.ds not reported"
tail -n 3 <<<"$output" | grep -q '^WARNING: 2 .ds entries were removed' || fail "removed entries not listed at the end"

# A second run must change nothing.
second="$(dotnet run --project "$repo_root/FixSfi/FixSfi.csproj" --no-build -c Release -- "$work_dir")"
grep -q 'changed=0, unchanged=1' <<<"$second" || fail "second run changed files: $second"

# --what-if must refuse and change nothing.
set +e
dotnet run --project "$repo_root/FixSfi/FixSfi.csproj" --no-build -c Release -- "$work_dir" --what-if >/dev/null 2>&1
[ $? -eq 2 ] || fail "--what-if did not exit with 2"
set -e

echo "PASS"
