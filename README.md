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

- Recursively scans `*.sfi` from the target path. Folders that cannot be read (for
  example `System Volume Information` on a drive root) are skipped; an `.sfi` that cannot
  be read is reported as an error and the run goes on.
- Skips backup `.sfi` files named:
  - `<name>.<digits>.sfi`
  - `<name>.<digits>_<digits>.sfi`
- For each active `.sfi`:
  - Finds the `.ds` files in the same directory that belong to it: `<baseName>.ds` and
    the numbered `<baseName>-N.ds` and `<baseName>_N.ds`. Case is ignored for this, so
    Windows and Linux find the same files. Other files, such as `gis_ace.ds` next to
    `gis.sfi`, belong to another database and are not added.
  - Writes their absolute local paths to the `.sfi`: `<baseName>.ds` first, then the
    numbered files in number order.
  - If there is no such file, the `.sfi` is not changed and an error is reported: an
    `.sfi` is never emptied. An `.sfi` without entries is filled in when its files exist.
- Compares the file name of each `.ds` entry in the `.sfi` with these files,
  case-sensitively. Only the file name is compared, because the listed paths usually
  come from another machine (often Linux).
  - A name that differs only in case (`GIS-1.ds` listed, `gis-1.ds` on disk) is corrected
    to the name on disk and reported as `[CASE FIXED]`.
  - An entry that will not be in the updated `.sfi` is never dropped silently. It is
    reported as a `[WARNING]` with the reason (not in the folder, not one of the files
    above, or listed twice), and all removed entries are listed again at the end of the
    log.
- If changes are needed:
  - Renames the original file to `<name>.<yyyyMMddHHmmss>.sfi` (the backup)
  - Writes the updated `.sfi` only after the backup exists. If writing fails, the
    original is put back; if even that fails, the error says where the backup is.
  - Keeps the bytes of the two header lines: a UTF-8 file stays UTF-8 (with or without
    byte order mark), any other file is read and written as Latin-1.
- Reports an error for each `.ds` file in the updated `.sfi` that is empty (0 bytes).
- Writes everything it prints to a log file `fixsfi.<yyyyMMddHHmmss>.log` in the scanned
  folder (or the temp folder when that cannot be written).

## Usage

```bash
# Fix all .sfi files in a folder and its subfolders
dotnet run --project FixSfi -- [path]

# Help
dotnet run --project FixSfi -- --help
```

Defaults:

- `path`: current directory

There is no dry-run mode: `--what-if` is no longer supported. If it is given, FixSfi shows
a warning and stops without changing anything. The old `--apply` option is ignored. Every
change can be undone from the timestamped backup of the `.sfi`.

On Windows you can also drop a folder (or a drive) on `FixSfi.exe` in Explorer, or
double-click it to fix the folder it is in. The window stays open until you press a key,
or for 10 minutes, so you can read the result; the log file keeps it afterwards.

The last line before the list of removed entries is a summary:

```
Summary: changed=<n>, unchanged=<n>, case fixes=<n>, warnings=<n>, errors=<n>
```

## Output Codes

- `0`: done, no errors (warnings and case fixes do not count)
- `1`: done, but there were errors (an `.sfi` that could not be read, written or fixed,
  or an empty `.ds` file)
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
5. CI runs `tests/run-fixture-test.sh` on copies of the samples in `tests/fixture*`; extend
   it with each behavior change. The sample `.sfi` files are stored as `*.sfi.in`, so
   running FixSfi on a checkout does not change them.
