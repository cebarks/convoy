# Changelog

## Unreleased

### Added

- Review normal-sync file ownership conflicts on required installs/updates and selected optional mods with separate per-file **Overwrite this local file** (default off) and **Keep a backup of the original** (default on) controls. Choices reset for each fresh plan; approved writes become Convoy-owned, while matching pre-existing unowned files are not adopted.
- Retained original backups are optional after successful sync; shared files retain one copy if any selected contributor requests it. Temporary rollback protection remains mandatory even with retained backups off. Configuration, exclusions, private paths and retained-mod protections remain enforced.
- Opt in to startup installed-file integrity scans using the persistent **Verify installed files on startup** setting in the F9 Status tab or BepInEx configuration. Defaults to off; normal update detection and mandatory download/mutation verification remain enabled.
- Verify tracked installed files on demand from the Convoy F9 Status tab. Review missing or modified files and explicitly confirm repairs of eligible owned files; configuration and unowned files remain protected. Repair requires an unchanged installed/published revision and a fresh scan.
- Overhauled the in-game UI: rounded panels with soft drop shadows, card sections, pill tabs, custom checkbox rows with hover, coloured status badges and a sync progress bar. The whole skin is built at the screen's resolution scale, so text stays crisp at any resolution, and its textures now survive raid scene loads.

### Fixed

- Interrupt blocked download/error response bodies promptly on cancel or deadline under .NET Core: `HttpWebRequest.Abort` alone does not unblock a mid-read, so the response is now also closed (mono tolerated the old behaviour).
- Run the 16-object download wave on dedicated long-running tasks so .NET Core thread-pool ramp-up no longer throttles concurrent object downloads below the advertised 16.
- Reject replayed overwrite approvals unless their exact identity was offered by the captured plan, and reject duplicate or unused approvals before mutation.
- Preserve excluded-file current ownership evidence when its contributor changes: retain the survivor's own record or select one intact prior record deterministically. If no surviving contributor advertises the path, including when the last contributor drops it without changing version, leave its bytes untouched but stop tracking it.
- Make original recovery paths copyable from the F9 Status panel, including bundle-only updates and multiple backups.
- Preserve files that appear at previously missing destinations after the final sync check instead of backing them up and overwriting them during apply.
- Keep preserved or legacy configuration records from blocking verification repair of otherwise-current non-configuration files.

## [0.8.1] - 2026-11-27

### Changed

- Automatically accept currently installed legacy files as the new checksum baseline, retaining historical hashes and ownership. Remove per-file legacy review and its sync-blocking approval gate; ordinary mod-level confirmation, config preservation and download verification remain.

### Fixed

- Index directory names within read-only path scans instead of rescanning every sibling for each file, avoiding quadratic startup work for large modpacks. Keep fresh path checks at mutation boundaries and show cancellable installed-file scan progress.

## [0.8.0] - 2026-11-26

### Changed

- Check and re-verify installed files with up to the logical processor count reported by .NET minus two parallel readers (minimum one), and download up to sixteen distinct objects at a time. Verified installation and rollback remain serial.
- Prepare install files while verifying each object, then publish the verified files without copying or hashing them during Apply. Installations that cannot protect prepared files keep verification during the copy.

### Breaking

- Require the paired Convoy v3 publisher in Quartermaster v0.6.0. File proofs, objects, generations and transfer checkpoints use canonical XXH3-128 identities and byte lengths; no legacy ZIP or checksum fallback is used. Install the standalone client package with the game closed.
- Keep legacy state pending until explicit player review. Matching approvals retain ownership and historical evidence; differing plugin DLLs require separate backup-and-replace consent. Disabled or skipped optional files cannot be approved or replaced.

### Fixed

- Allow game installations beneath linked parent directories while retaining protections on the game root and internal destinations.
- Install package-tracked direct Managed DLL dependencies advertised by Quartermaster, including same-version manifest additions.
- Validate supported canonical roots, case aliases, reparse destinations, complete checksums and delivery identities before changes; reject conflicting entries rather than ignoring them.
- Preserve existing matching unowned files without adopting them, preserve BepInEx configuration, reject conflicting local assemblies, and remove only unchanged owned files no retained mod needs.
- Preflight replacements/removals, roll back ordinary I/O failures, and atomically replace sync state. Redownload operates only on installed selections rather than enabling every optional group.
- Reject incompatible file/directory transitions before mutation; attempt every rollback recovery action and report original plus recovery failures, retaining any unrestored backup for recovery.
- Validate complete catalog manifests and duplicate mod identities before normal planning or either redownload mode, including no-op selections.
- Stop recursively deleting arbitrary `.convoy-old` files; loaded-DLL backups use unique names and may remain until manually inspected after process exit.

### Upgrade requirements

- Upgrade Quartermaster and the standalone Convoy client together. Legacy automatic sync and repair delivery routes are retired; setup/bootstrap ZIP delivery is independent and unchanged. For rollback, restore both old binaries and the compatible saved configuration, DB and client state. See the README for the paired cutover and rollback steps.
