# FixSfi

`FixSfi` is a CLI tool that repairs **Smallworld VMDS Super File Index** (`.sfi`) files.

It scans for `.sfi` files, rebuilds the `.ds` path list from local files, and validates the resulting references.

## What Is An SFI File

A Smallworld VMDS Super File Index file is expected to contain:

1. Identifier line (file type marker)
2. Database identification code
3. One `.ds` file path per line

`FixSfi` preserves lines 1 and 2 and regenerates line 3+ from local files in the same directory.

## Behavior

- Recursively scans `*.sfi` from the target path.
- Skips backup `.sfi` files named:
  - `<name>.<digits>.sfi`
  - `<name>.<digits>_<digits>.sfi`
- For each active `.sfi`:
  - Finds local `<baseName>*.ds` files in the same directory (the base name is matched
    without regard to case, so Windows and Linux find the same files).
  - Writes absolute local paths to the `.sfi` in deterministic order:
    - `<baseName>.ds`
    - numbered suffixes (`-1`, `-2`, `_1`, `_2`, ...)
    - fallback lexical order
- Compares the file name of each `.ds` entry in the `.sfi` with the files in the same
  directory, case-sensitively. Only the file name is compared, because the listed paths
  usually come from another machine (often Linux).
  - A name that differs only in case (`GIS-1.ds` listed, `gis-1.ds` on disk) is corrected
    to the name on disk and reported as `[CASE FIXED]`.
  - An entry that will not be in the updated `.sfi` is never dropped silently. It is
    reported as a `[WARNING]` with the reason (file not in the folder, or name does not
    match `<baseName>*.ds`), and all removed entries are listed again at the end of the
    log. When started from Windows Explorer, they are also shown in a message box.
- If changes are needed:
  - Renames original file to `<name>.<yyyyMMddHHmmss>.sfi`
  - Writes updated `.sfi` only after the backup exists; if writing fails, the original
    is put back
- Validates the `.ds` files in the updated `.sfi`:
  - file exists
  - file size > 0 bytes

## Usage

```bash
# Fix all .sfi files in a folder and its subfolders
dotnet run --project FixSfi -- [path]

# Help
dotnet run --project FixSfi -- --help
```

Defaults:

- `path`: current directory

There is no dry-run mode: the `--what-if` option has been removed. Every change is undoable
from the timestamped backup of the `.sfi`. The old `--apply` option is ignored. `--what-if`
shows a warning and stops without changing anything.

On Windows you can also drop a folder (or a drive) on `FixSfi.exe` in Explorer, or
double-click it to fix the folder it is in. The window stays open until you press a key,
so you can read the result.

## Output Codes

- `0`: success (no validation errors; warnings do not count)
- `1`: completed, but one or more `.ds` validation errors were found
- `2`: invalid CLI arguments (including `--what-if`) or invalid target path

## Build

```bash
dotnet build FixSfi.sln
```

## Publish Executables (Manual)

From repo root:

```bash
# Ubuntu x64 single-file
dotnet publish FixSfi/FixSfi.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ./publish/linux-x64

# Windows x64 single-file
dotnet publish FixSfi/FixSfi.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./publish/win-x64
```

## GitHub Release Artifacts

This repository includes a release workflow at:

- `.github/workflows/release.yml`

It builds and uploads:

- `fixsfi-linux-x64.zip`
- `fixsfi-win-x64.zip`

When triggered by a published GitHub Release, those archives are attached to the Release as downloadable assets.

## Recommended Release Process

1. Ensure `main` is green (`dotnet build` passes).
2. Tag with semantic versioning (for example `v1.0.0`).
3. Create/publish a GitHub Release from that tag.
4. Wait for `Release` workflow to complete.
5. Share the Release URL with colleagues (assets are attached there).

## Best Practices

1. The tool writes changes straight away (`--what-if` was removed); to undo a change, restore
   the timestamped backup of the `.sfi`. Read the removed-entries list at the end of the log.
2. Commit only source; do not commit built binaries to git.
3. Use GitHub Releases as the binary distribution channel.
4. Keep release notes focused on behavior changes and operational impact.
5. CI runs `tests/run-fixture-test.sh` on the sample in `tests/fixture`; extend it with each
   behavior change.
