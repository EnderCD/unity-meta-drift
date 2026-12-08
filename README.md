# Unity META Drift

A read-only .NET 8 command-line tool for detecting Unity asset identity changes between two copies of an `Assets` directory. Use it after an engine upgrade, branch merge, or asset migration, before opening the candidate tree in the editor.

Unity stores a file or folder's identity in its matching `.meta` file. Moving a sidecar alongside its asset preserves the GUID; replacing the GUID can invalidate references. See [Unity's asset metadata documentation](https://docs.unity3d.com/6000.0/Documentation/Manual/AssetMetadata.html).

## Quick start

Download and extract the Windows x64 release. Install the x64 **.NET 8 Runtime** if it is not already present.

```powershell
.\unity-meta-drift.exe "C:\Baseline\Assets" "C:\Candidate\Assets"
.\unity-meta-drift.exe --json "C:\Baseline\Assets" "C:\Candidate\Assets"
```

Or build and run with the .NET 8 SDK:

```sh
dotnet build UnityMetaDrift.csproj -c Release
dotnet bin/Release/net8.0/unity-meta-drift.dll -- ./baseline/Assets ./candidate/Assets
```

Pass the two **Assets directories**, not project roots. Keep both snapshots unchanged during the scan. Exit codes are **0** for no blocking findings, **1** for blocking findings, and **2** for invalid usage or an incomplete scan. With `--json`, the tool emits a schema-versioned report on stdout when the scan completes; operational errors go to stderr. The JSON paths are relative to the respective Assets root.

| Finding | How to read it |
| --- | --- |
| `guid-moved` | The same unique GUID and asset kind appear at a different path. This is informational, not a claim that bytes are unchanged. |
| `guid-changed` | An asset path now carries a different GUID. Check whether the change was intentional before importing. |
| `kind-changed` | A path or retained GUID switched between a file and a folder. |
| `identity-removed` / `identity-added` | A unique GUID was removed with its old path, or introduced at a new path. Removed identities block by default. Use `--allow-removed` for expected deletions; it does not downgrade other errors. |
| `missing-meta` / `orphan-meta` | A file or folder has no matching sidecar, or a sidecar has no corresponding asset. |
| `invalid-guid` / `ambiguous-meta` | A sidecar lacks one valid nonzero 32-digit top-level GUID, or multiple sidecars match an asset. |
| `duplicate-guid` / `case-collision` | A snapshot has duplicate GUIDs or paths that differ only by case. Duplicate identities are not inferred as moves. |

The tool reads only the selected directories and their sidecar files; it does not write a report file or modify either tree. A path can show more than one finding, such as a GUID replacement at an old path plus a move of the original GUID. Baseline integrity errors are blocking too because they make the comparison incomplete.

The scan skips dot-prefixed entries, names ending in `~`, and `CVS` entries. It stops on symlinks or other encountered reparse points instead of traversing them, and rejects sidecars larger than 32 MiB. It does not run Unity, emulate all importer exclusions, inspect YAML references or sub-asset file IDs, or infer a rename when both path and GUID change.

## Test and package

```sh
dotnet build UnityMetaDrift.csproj -c Release
python3 test_cli.py dotnet bin/Release/net8.0/unity-meta-drift.dll
dotnet publish UnityMetaDrift.csproj -c Release -r win-x64 --self-contained false
```

The test script uses Python 3 only to create synthetic snapshots and invoke the compiled CLI; the tool itself is C# and has no third-party runtime dependencies.

MIT licensed.
