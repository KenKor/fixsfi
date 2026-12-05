#!/usr/bin/env bash
# Runs FixSfi on copies of the fixtures in tests/ and checks the results.
# Usage: tests/run-fixture-test.sh  (after: dotnet build FixSfi.sln -c Release)
#
# The fixture .sfi files are stored as *.sfi.in, so running FixSfi on a checkout of
# this repository does not rewrite them; they are renamed to *.sfi in the copies.
set -uo pipefail

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'chmod -R u+rwx "$scratch" 2>/dev/null; rm -rf "$scratch"' EXIT

fail() { echo "FAIL: $1" >&2; exit 1; }

# prepare <fixture dir name> <copy name>: copies a fixture and prints the copy's real path.
prepare() {
  local dir="$scratch/$2"
  mkdir -p "$dir"
  cp -r "$repo_root/tests/$1/." "$dir/"
  for f in "$dir"/*.sfi.in; do mv "$f" "${f%.in}"; done
  (cd "$dir" && pwd -P)
}

# fixsfi <args...>: runs the tool; sets $out (stdout), $err (stderr) and $code.
fixsfi() {
  local err_file="$scratch/stderr"
  out="$(dotnet run --project "$repo_root/FixSfi/FixSfi.csproj" --no-build -c Release -- "$@" 2>"$err_file")"
  code=$?
  err="$(cat "$err_file")"
}

count() { compgen -G "$1" | wc -l; }

# --- 1. Normal run: rewrite, backup, case fix, removed entries, log file -------------
dir="$(prepare fixture main)"
fixsfi "$dir"
echo "$out"
[ "$code" -eq 0 ] || fail "exit code $code, expected 0 (stderr: $err)"

# The header lines keep their exact bytes (line 2 has a Latin-1 u-umlaut). gis_ace.ds
# belongs to another database and other.ds is not a numbered gis file: neither is listed.
printf 'SFI_ID_LINE\nDB_M\xfcller_123\n%s/gis.ds\n%s/gis-1.ds\n%s/gis-2.ds\n' "$dir" "$dir" "$dir" \
  > "$scratch/expected.sfi"
cmp -s "$dir/gis.sfi" "$scratch/expected.sfi" || fail "unexpected gis.sfi content: $(cat -v "$dir/gis.sfi")"

[ "$(count "$dir/gis.[0-9]*.sfi")" -eq 1 ] || fail "expected exactly one backup"
backup="$(compgen -G "$dir/gis.[0-9]*.sfi")"
cmp -s "$backup" "$repo_root/tests/fixture/gis.sfi.in" || fail "backup differs from the original"

grep -qF 'GIS-1.ds -> gis-1.ds' <<<"$out" || fail "case fix GIS-1.ds -> gis-1.ds not reported"

# The removed entries are the last lines of the log, after their header.
expected_tail="WARNING: 3 .ds entries were removed from .sfi files. The original .sfi files are kept as backups.
  $dir/gis.sfi: /vmds/other.ds (the file is here, but it is not gis.ds, gis-N.ds or gis_N.ds)
  $dir/gis.sfi: C:\\vmds\\missing.ds (the file is not in this folder)
  $dir/gis.sfi: /vmds/gis.ds (duplicate: gis.ds is already listed)"
[ "$(tail -n 4 <<<"$out")" = "$expected_tail" ] || fail "end-of-log list is wrong: $(tail -n 4 <<<"$out")"

[ "$(count "$dir/fixsfi.*.log")" -eq 1 ] || fail "expected exactly one log file"
log="$(compgen -G "$dir/fixsfi.*.log")"
[ "$(cat "$log")" = "$out" ] || fail "log file does not match the console output"

# --- 2. Second run changes nothing -----------------------------------------------------
cp "$dir/gis.sfi" "$scratch/after-first-run.sfi"
fixsfi "$dir"
[ "$code" -eq 0 ] || fail "second run: exit code $code"
grep -q 'changed=0, unchanged=1' <<<"$out" || fail "second run changed files: $out"
[ "$(count "$dir/gis.[0-9]*.sfi")" -eq 1 ] || fail "second run created a backup"
cmp -s "$dir/gis.sfi" "$scratch/after-first-run.sfi" || fail "second run changed gis.sfi"

# --- 3. --what-if refuses and changes nothing ------------------------------------------
dir="$(prepare fixture whatif)"
fixsfi "$dir" --what-if
[ "$code" -eq 2 ] || fail "--what-if: exit code $code, expected 2"
grep -q 'no longer supported' <<<"$err" || fail "--what-if: no warning on stderr"
cmp -s "$dir/gis.sfi" "$repo_root/tests/fixture/gis.sfi.in" || fail "--what-if changed gis.sfi"
[ "$(count "$dir/gis.[0-9]*.sfi")" -eq 0 ] || fail "--what-if created a backup"
[ "$(count "$dir/fixsfi.*.log")" -eq 0 ] || fail "--what-if wrote a log file"

# --- 4. An .sfi without any .ds file is not emptied -------------------------------------
dir="$(prepare fixture-empty empty)"
fixsfi "$dir"
[ "$code" -eq 1 ] || fail "empty result: exit code $code, expected 1"
grep -q 'would have no entries' <<<"$out" || fail "empty result: no error reported"
cmp -s "$dir/lonely.sfi" "$repo_root/tests/fixture-empty/lonely.sfi.in" || fail "empty result: lonely.sfi changed"
[ "$(count "$dir/lonely.[0-9]*.sfi")" -eq 0 ] || fail "empty result: backup created"

# --- 5. Unreadable folder and unreadable .sfi do not stop the run ------------------------
if [ "$(id -u)" -ne 0 ]; then
  dir="$(prepare fixture unreadable)"
  mkdir "$dir/locked" && chmod 000 "$dir/locked"
  cp "$repo_root/tests/fixture/gis.sfi.in" "$dir/zz.sfi" && echo data > "$dir/zz.ds" && chmod 000 "$dir/zz.sfi"
  fixsfi "$dir"
  [ "$code" -eq 1 ] || fail "unreadable: exit code $code, expected 1"
  grep -q 'could not read' <<<"$out" || fail "unreadable .sfi not reported"
  grep -q 'Summary: changed=1' <<<"$out" || fail "unreadable: gis.sfi not processed: $out"
else
  echo "Skipping unreadable-file checks (running as root)."
fi

echo "PASS"
