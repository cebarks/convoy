# Convoy

BepInEx 5 plugin for [SPT](https://www.sp-tarkov.com/) that syncs client-side mods from a [Quartermaster](https://github.com/cebarks/quartermaster) server. Runs on game startup, downloads/updates/removes mods to match the server's catalog, then lets the game continue.

## How it works

1. Fetches and validates the v3 catalog and pins its origin and generation
2. Diffs against local state to determine what needs to be installed, updated, or removed
3. Streams only missing or changed objects, reuses verified local bytes and resumes validated partial transfers. Length and XXH3-128 must match before files or sync state are changed. Sync and repair never use a mod ZIP.
4. Prompts for a restart if any BepInEx plugin files changed (they're already loaded by the time Convoy runs)

Startup uses revision and file-presence checks, not a full rehash of an unchanged pack. Read-only path scans index directory names once per scan instead of repeatedly enumerating thousands of siblings; live path, alias and reparse checks remain in place before mutation. The startup dialog reports scan progress and can be cancelled.

When content checks are needed, they use up to the logical processor count reported by .NET minus two readers, with a minimum of one. Up to sixteen distinct objects can download concurrently; Convoy still verifies them before making any live file changes.
When the filesystem supports protected preparation, verification also writes the future install files, and Apply moves those exact files into place without copying or rehashing them.

Optional mod groups are managed in the Convoy F9 menu.

### Installed-file verification

Installed-file integrity verification at startup is **off by default**. Enable **F9 → Status → Verify installed files on startup** to opt in; the same setting is persisted in the `[Convoy]` section of the BepInEx plugin configuration as `Verify installed files on startup`. It takes effect on the next game startup, after normal update planning/confirmation. Normal version, manifest and missing-file update detection still runs with this setting off. A required restart, failed sync or cancelled sync defers verification until a future startup or a manual scan.

Open **F9 → Status → Verify installed files now** for a one-off check that does not change the startup setting. The scan is cancellable and does not download or replace files, save pending mod-selection edits, or accept current bytes as a new baseline. Results describe the installed revision; when the published revision has changed, use **Sync Now** for the ordinary update confirmation.

Select repairable findings, choose **Repair selected files…**, and confirm to replace those files with the matching catalog bytes. Repair is limited to owned files with complete checksum evidence and an exact installed/published non-configuration inventory. Preserved configuration history does not block unrelated DLL repairs. Configuration files and catalog exclusions are skipped; unowned or unverifiable findings cannot be forcibly repaired. Changed selected-file bytes, install state, server, publication or root epoch invalidate repair approval and require another scan. Changes to unselected files do not block or modify the selected repair. Plugin/managed assembly repairs require a restart; bundle-only repairs do not.

Downloaded objects and file-replacement/deletion safeguards are always verified, independently of an installed-file scan.

## Supported files and ownership

Sync supports canonical `BepInEx/` paths, package dependency DLLs directly under `EscapeFromTarkov_Data/Managed/`, and existing SPT bundle-cache exports. Other game-root paths, traversal, drive paths, backslashes, Windows aliases, case collisions and symlink/reparse destinations are rejected before mutation. Missing, corrupt, duplicate or conflicting delivery identities abort the operation without deleting installed files or committing state.

Existing matching files are usable without being adopted: state records `owned: false`. Normal sync offers explicit per-file overwrite approval for differing untracked or unowned files and locally modified owned files, including non-DLL plugin assets, supported Managed DLLs and bundle-cache files. This applies to required first installs and updates as well as selected optional mods. An approved write transfers ownership to Convoy for its selected contributors, so later normal updates/removals use the usual ownership rules; matching pre-existing unowned files are still not adopted.

Existing `BepInEx/config/` files are preserved case-insensitively, including when package defaults change. Catalog exclusions win even if the same path appears in the published inventory. Consent cannot bypass configuration, exclusions, Convoy-private paths, path/case/symlink protections or another retained mod's requirements. Only unchanged owned files no longer needed by any selected mod are removed. Shared dependencies survive removal of one owner. Same-version advertised manifest changes trigger synchronization.

When an excluded path moves to another installed catalog contributor, Convoy keeps that contributor's existing record where available. Otherwise it transfers one intact prior record, preferring usable current XXH3-128 proof, then a record with legacy history, then the lowest source mod ID. This preserves current proof and one original lineage, not every contributor's historical metadata. Incoming excluded bytes are never adopted. If no surviving contributor advertises an excluded path, the local file remains but is no longer tracked, even when the last contributor survives and drops the path from its inventory. When an exclusion ends, ordinary unchanged-owned deletion rules apply only to records still tracked.

### Overwrite and backup choices

In the existing sync confirmation, each conflicting file has two independent controls:

- **Overwrite this local file** starts unchecked. All conflicts belonging to required or checked optional mods need approval before Confirm is enabled; confirmation rechecks approval before executing. Unchecked optional mods do not block other selected work, and reselecting an unapproved optional conflict does not approve it.
- **Keep a backup of the original** starts checked. Turning it off does not approve overwrite. The warning reads: **The original will not be retained after a successful sync.** For a shared path, every selected contributor must approve overwrite, and one original copy is retained if **any** selected contributor requests a backup; one contributor's backup-off choice does not override another's request.

Inactive optional conflicts have disabled controls. Both choices are transient and reset on every fresh plan, including replanning; there is no persistent always-overwrite or backup setting. Approval binds the exact origin, publication, contributor, path and old/new bytes; changed evidence requires fresh review.

Requested original copies are retained under `BepInEx/config/Convoy/recovery/`, outside plugin loading, and their actual paths are reported for recovery. Copy all mappings from the F9 Status panel, including after bundle-only updates; the restart dialog also offers copying. Retained copies are separate from **mandatory temporary transaction rollback**: backup-off still reserves rollback space, rechecks original bytes and restores preimages on ordinary apply/state-save failure. It only suppresses the optional retained copy after success, not rollback protection. Repair remains limited to its existing eligible owned files and does not gain overwrite authority from these normal-sync controls.

Legacy SHA-256/XXH3-64 records are migrated automatically: Convoy accepts current installed bytes as the new XXH3-128 baseline, with no per-file review or selection. This is a one-time trust decision, **not** proof that files still match their old checksums or the server catalog. Historical hashes and prior ownership are retained; matching unowned files are not adopted. Missing files receive no byte proof and can be restored by normal sync. Excluded, removed, disabled and skipped records do not leave an unresolved migration gate. Migration itself changes only state, never installed files; normal mod-level confirmation and ownership rules still control subsequent installs, updates and removals. Config files are preserved. A changed origin, generation, state or observed file aborts the baseline commit. Null legacy ownership keeps its prior BepInEx-only meaning, never ownership of a Managed assembly.

XXH3-128 is a non-cryptographic corruption checksum, not authentication or collision-resistant protection against an attacker. Trust the publisher and transport separately. Seed-zero digests use 32 lowercase hex digits in unsigned high-to-low order; every object also has a nonnegative 64-bit length.

File replacement/deletion is preflighted and rolled back on ordinary I/O failures; state uses atomic replacement. This is not a crash-durable journal or protection against hostile concurrent local filesystem mutation. Do not run other installers during sync. Unique `.convoy-old-*` backups may remain when Windows holds a loaded DLL; unrelated backup files are not recursively deleted.

### Coordinated publisher upgrade

Upgrade this v3 client and Quartermaster as a pair. The new publisher does not serve v2; a new client on an old publisher stops without attempting legacy downloads or changing live files. The endpoints are `/quma/convoy/v3/catalog` and `/quma/convoy/v3/generations/{generation}/objects/{digest}`. Expect downtime until the administrator explicitly rebaselines selected tracked legacy assets and the verified v3 generation becomes ready. Do not depend on self-update to cross this boundary. The existing setup ZIP is separate, not a safe overlay installer for a populated game directory.

Before cutover, preserve the previous binaries, server config and compatible database and the client plugin/configuration/ownership state. Roll back both ends with their compatible data, not by running old software against new state.

## Installation

Convoy builds one plugin per SPT generation from the same source:

- **SPT 3.x** (BepInEx 5, Mono): `Build/BepInEx/plugins/Convoy/` — `Convoy.dll` + `System.IO.Hashing.dll`
- **SPT5** (BepInEx 6, IL2CPP): `Build-SPT5/BepInEx/plugins/Convoy/` — `Convoy.dll` + `System.IO.Hashing.dll` + `Newtonsoft.Json.dll` (SPT5 no longer ships Newtonsoft.Json managed, so the plugin brings its own)

Close the game. Install the standalone [Convoy v0.8.1 package](https://github.com/cebarks/convoy/releases/tag/v0.8.1) with [Quartermaster v0.6.0](https://github.com/cebarks/quartermaster/releases/tag/v0.6.0). For a local source build with `DeployAfterBuild=false`, copy the files above to `BepInEx/plugins/Convoy/` in the package. Do not include game assemblies or regression artifacts. The project derives the plugin version from Git tags.

Convoy uses the active SPT server origin. Keep existing client configuration. Allow room for private transfer staging and temporary apply/rollback copies. Retry/relaunch after an interruption; a verified completed object is not fetched again. Let the server finish initial publication, and ask the administrator to rehash and republish following out-of-band content edits.

## Building

Requires .NET SDK. The project multi-targets: `net472` for SPT 3.x (BepInEx 5) and `net10.0` for SPT5 (BepInEx 6, IL2CPP — the game ships a .NET 10 runtime). Each target resolves its game DLLs from a different install:

```bash
dotnet build Convoy/Convoy.csproj -c Release \
  -p:TarkovDir=/path/to/spt3/ -p:Spt5Dir=/path/to/spt5/ -p:DeployAfterBuild=false
```

`TarkovDir` (or `TARKOV_DIR`) points at the SPT 3.x install; `Spt5Dir` (or `SPT5_DIR`) at the SPT5 install. Both need a trailing slash. The net10.0 target references the Il2CppInterop assemblies in `BepInEx/interop/` (Unity + game types) and `BepInEx/plugins/sptushonka/SPTushonka.Common.dll` — the SPT5 successor of `spt-common`. **BepInEx generates `BepInEx/interop/` on the game's first launch** — launch the game once before building net10.0 for a fresh install. The code picks the right `RequestHandler` per target via `Platform.cs`, and the plugin entry point per BepInEx generation via `ConvoyShell.cs` (`BaseUnityPlugin` on 5, `BasePlugin` + injected `MonoBehaviour` component on 6).

By default the project resolves SPT 3.x game DLLs by looking two directories up from the project root (assumes you cloned inside the SPT directory tree). Set `TarkovDir` or the `TARKOV_DIR` env var to override.

CI builds use stub assemblies (`-p:UseStubs=true`) to avoid needing copyrighted game DLLs.

## Sync regression test

Build Convoy in Release against real SPT installations with `DeployAfterBuild=false`, then run the loopback test. For SPT5 (net10.0) with `dotnet` — the fixture binds to the `BackendUrl` passed in `-config`, so use a free fixed port:

```bash
dotnet build tests/SyncRegression/SyncRegression.csproj -c Release -p:TarkovDir=/path/to/spt3/ -p:Spt5Dir=/path/to/spt5/
dotnet tests/SyncRegression/bin/Release/net10.0/SyncRegression.dll \
  '-config={"BackendUrl":"http://127.0.0.1:47921","Version":"live"}' '-token=convoy-regression-fixture'
```

On SPT5 the request handler fixes `Host`/`SessionId` from `-config`/`-token` (readonly fields), so the few origin-change simulation cases report "case skipped"; every other case runs in-process.

For SPT 3.x (net472) with Mono:

```bash
MONO_PATH="$PWD/Convoy/bin/Release/net472" mono tests/SyncRegression/bin/Release/net472/SyncRegression.exe \
  '-config={"BackendUrl":"http://127.0.0.1:1","Version":"live"}' '-token=convoy-regression-fixture'
```

The launcher arguments initialize the real SPT request handler; use a non-secret fixture token for this isolated process. The test uses ephemeral loopback servers and temporary game roots, not your SPT install. Mono tests do not prove native Unity startup or raid behavior.

For the real cross-repository bridge, build this harness, then run from the Quartermaster worktree (set `CLIENT` to this worktree's absolute path):

```bash
CONVOY_REQUIRE_LIVE=1 \
CONVOY_MONO_REGRESSION="$CLIENT/tests/SyncRegression/bin/Release/SyncRegression.exe" \
MONO_PATH="$CLIENT/Convoy/bin/Release" \
cargo test --test convoy_v2_e2e -- --nocapture
```

The historical test binary name is retained; its delivery contract is v3. It uses real loopback publisher handlers and isolated game roots. Set `CONVOY_V2_LARGE=1` to opt into the resource-intensive large/resume case; without it that case is not exercised. Native Windows/Unity behavior requires separate qualification.

## License

[GNU Affero General Public License v3.0](LICENSE)
