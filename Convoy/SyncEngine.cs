using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using BepInEx;
using BepInEx.Logging;
using Newtonsoft.Json;

namespace Convoy
{
    public class PlannedMod
    {
        public long Id;
        public string Name = "";
        public string Version = "";
        public string? OldVersion;
        public string GroupName = "";
        public string GroupSlug = "";
        public bool IsRequired;
    }

    public sealed class ReplacementConsent
    {
        public string Origin { get; }
        public string Generation { get; }
        public long ModId { get; }
        public string Path { get; }
        public string PriorXxh3_128 { get; }
        public string NextXxh3_128 { get; }
        public bool KeepBackup { get; }

        public ReplacementConsent(string origin, string generation, long modId, string path, string priorXxh3_128, string nextXxh3_128)
            : this(origin, generation, modId, path, priorXxh3_128, nextXxh3_128, true) { }

        public ReplacementConsent(string origin, string generation, long modId, string path, string priorXxh3_128, string nextXxh3_128, bool keepBackup)
        {
            Origin = FileDelivery.Origin(origin).GetLeftPart(UriPartial.Authority);
            Generation = generation;
            ModId = modId;
            Path = path;
            PriorXxh3_128 = priorXxh3_128;
            NextXxh3_128 = nextXxh3_128;
            KeepBackup = keepBackup;
        }

        internal (string, string, long, string, string, string) Identity =>
            (Origin, Generation, ModId, Path, PriorXxh3_128, NextXxh3_128);
    }

    public sealed class PlannedConfig
    {
        public string Path = "";
        public string Policy = "";
        public string Action = "";
    }

    public class SyncPlan
    {
        public DeliveryManifest Catalog = null!;
        public ConvoyState State = new ConvoyState();
        internal sealed class ExecutionInput
        {
            internal readonly DeliveryManifest Catalog;
            internal readonly Uri Origin;
            internal readonly ConvoyState.Snapshot Snapshot;
            internal readonly string Epoch;
            private HashSet<(string, string, long, string, string, string)> _offered = new HashSet<(string, string, long, string, string, string)>();
            private bool _sealed;
            internal void SealOffers(IEnumerable<ReplacementConsent> offers)
            {
                if (_sealed) throw new InvalidOperationException("Plan offers already captured");
                _offered = new HashSet<(string, string, long, string, string, string)>(offers.Select(o => o.Identity));
                _sealed = true;
            }
            internal bool Offered(ReplacementConsent offer) => _sealed && _offered.Contains(offer.Identity);

            internal ExecutionInput(DeliveryManifest catalog, Uri origin, ConvoyState.Snapshot snapshot, string epoch)
            { Catalog = catalog; Origin = origin; Snapshot = snapshot; Epoch = epoch; }
        }

        internal ExecutionInput? Captured { get; }

        public SyncPlan() { }

        internal SyncPlan(ExecutionInput captured)
        {
            Captured = captured;
            Catalog = captured.Catalog;
            ServerUrl = captured.Origin.GetLeftPart(UriPartial.Authority);
        }
        public Dictionary<long, CatalogMod> WantedMods = new Dictionary<long, CatalogMod>();
        public string ServerUrl = "";
        public List<PlannedMod> Installs = new List<PlannedMod>();
        public List<PlannedMod> Updates = new List<PlannedMod>();
        public IReadOnlyList<ReplacementConsent> Replacements { get; internal set; } = Array.Empty<ReplacementConsent>();
        public List<PlannedMod> Removals = new List<PlannedMod>();
        public List<PlannedConfig> ConfigActions = new List<PlannedConfig>();
    }

    public enum SyncResult { UpToDate, Applied, RestartRequired, Failed, Cancelled, Replan }

    public class SyncEngine
    {
        private const string StatePath = "BepInEx/config/Convoy/state.json";
        private const int DownloadWorkers = 16;
        private readonly ManualLogSource _log;
        private readonly ConvoyConfig _config;
        private readonly string _gameRoot;
        private readonly FileDelivery _delivery = new FileDelivery();

        public SyncEngine(ManualLogSource log, ConvoyConfig config)
        {
            _log = log;
            _config = config;
            _gameRoot = Paths.GameRootPath;
        }

        private static Uri ConfiguredOrigin() => FileDelivery.Origin(SPT.Common.Http.RequestHandler.Host);
        private static string OriginName(Uri origin) => origin.GetLeftPart(UriPartial.Authority);
        private static bool IsLegacy(ModFileState f) => f.Legacy == null && !SyncFiles.Configuration(f.Path)
            && (f.Sha256 != null || !DeliveryManifest.Hex(f.Hash, 32));
        private static ModFileState[] LegacyRecords(ConvoyState state) =>
            state.Mods.SelectMany(mod => mod.Files).Where(IsLegacy).ToArray();

        private static void CheckStateOrigin(ConvoyState state, Uri origin)
        {
            if (state.Mods.Count == 0) return;
            Uri recorded;
            try { recorded = FileDelivery.Origin(state.ServerUrl); }
            catch (InvalidOperationException) { throw new InvalidOperationException("Convoy install record has no known origin; restore its server URL before syncing"); }
            if (recorded != origin) throw new InvalidOperationException("Convoy install record belongs to another server; use its original SPT origin or a separate game install");
        }

        private SyncFiles Guard(DeliveryManifest catalog, ConvoyState state, Uri origin, CancellationToken cancel, SyncProgress? progress = null)
        {
            if (catalog.Origin != origin) throw new InvalidOperationException("Convoy catalog belongs to another origin; fetch it again");
            CheckStateOrigin(state, origin);
            var files = new SyncFiles(_gameRoot, state.Mods, cancel);
            GuardStateTarget(files);
            using var scan = files.IndexPaths();
            var paths = catalog.Groups.SelectMany(g => g.Mods).SelectMany(m => m.Assets).Select(a => a.Path)
                .Concat(catalog.Configs.Select(c => c.Path)).Distinct().ToArray();
            progress?.SetPhase("Checking installed files");
            progress?.Expect(paths.Length);
            foreach (var path in paths)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.BeforeLocalObservation?.Invoke(path);
                cancel.ThrowIfCancellationRequested();
                if (Directory.Exists(files.Resolve(path))) throw new IOException("Directory at catalog file: " + path);
                progress?.Scan();
            }
            return files;
        }

        private static string GuardStateTarget(SyncFiles files)
        {
            var target = files.Resolve(StatePath);
            if (target != Path.GetFullPath(ConvoyState.FilePath))
                throw new IOException("Unexpected Convoy state target; replan after restoring the game configuration path");
            return target;
        }

        private ConvoyState.Snapshot LoadState() => new ConvoyState.Snapshot(
            GuardStateTarget(new SyncFiles(_gameRoot, Array.Empty<ModState>())));

        private static void RequireStateAndOrigin(SyncFiles files, ConvoyState.Snapshot snapshot, Uri origin)
        {
            snapshot.RequireCurrent(GuardStateTarget(files));
            if (ConfiguredOrigin() != origin) throw new InvalidOperationException("SPT origin changed; replan before applying");
        }

        private static string Identity(CatalogMod mod, ISet<string> excluded)
        {
            var canonical = string.Join("\n", mod.Assets.Where(a => !excluded.Contains(a.Path)).OrderBy(a => a.Path, StringComparer.Ordinal)
                .Select(a => a.Xxh3_128 + " " + a.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + a.Path));
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(canonical), false);
            return Hash128.Compute(bytes, default);
        }

        // A grant only describes a particular preimage; authority is derived again from the locked snapshot.
        private static ReplacementConsent? Candidate(DeliveryManifest catalog, CatalogMod mod, DeliveryAsset asset,
            DeliveryAsset? actual, SyncFiles files)
        {
            if (!files.RequiresReplacement(asset, actual)) return null;
            return new ReplacementConsent(OriginName(catalog.Origin), catalog.Generation, mod.Id, asset.Path, actual!.Xxh3_128, asset.Xxh3_128);
        }

        internal enum ConfigAction { None, Install, Overwrite, Preserve, Remove }

        internal sealed class ConfigDecision
        {
            public CatalogConfig Config = null!;
            public ConfigAction Action;
            public bool Included;          // participates in this sync's incoming set
            public bool Authoritative;     // silent write allowed (skips the preserve-config gate)
            public ModFileState? Prior;
        }

        // Tier semantics: enforced = server guarantee (silent overwrite, no consent, no opt-out);
        // optional = install if missing, follow the server while the client has not edited the file,
        // hands off once the client edits it, removable via F12 opt-out.
        private ConfigDecision DecideConfig(ConvoyState state, SyncFiles files, CatalogConfig config, ISet<string> excluded)
        {
            var decision = new ConfigDecision
            {
                Config = config,
                Prior = state.Configs.FirstOrDefault(c => string.Equals(c.Path, config.Path, StringComparison.OrdinalIgnoreCase))
            };
            if (excluded.Contains(config.Path)) return decision;
            if (config.Policy == "optional" && _config.IsConfigOptedOut(config.Path))
            {
                decision.Action = decision.Prior is { } prior && SyncFiles.Owns(prior) && files.Observe(config.Path) != null
                    ? ConfigAction.Remove : ConfigAction.None;
                return decision;
            }
            decision.Included = true;
            var actual = files.Observe(config.Path);
            if (actual == null) { decision.Action = ConfigAction.Install; decision.Authoritative = true; }
            else if (actual.Same(config.Asset)) decision.Action = ConfigAction.None;
            else if (config.Policy == "enforced") { decision.Action = ConfigAction.Overwrite; decision.Authoritative = true; }
            else if (decision.Prior is { } owned && SyncFiles.Owns(owned) && SyncFiles.StoredByUs(actual, owned))
            { decision.Action = ConfigAction.Overwrite; decision.Authoritative = true; } // unedited: still ours, follow server
            else decision.Action = ConfigAction.Preserve; // client-edited optional config: hands off
            return decision;
        }

        private static List<ModFileState> NextConfigRecords(SyncFiles transaction, IEnumerable<ConfigDecision> decisions) =>
            decisions.Where(d => d.Included).Select(d => transaction.Record(d.Config.Asset)).ToList();

        private static bool ExactInventory(ModState installed, CatalogMod published, ISet<string> excluded, bool ignoreConfiguration = false)
        {
            if (installed.Version != published.Version || installed.Manifest != Identity(published, excluded)) return false;
            var records = installed.Files.Where(f => !excluded.Contains(f.Path) && (!ignoreConfiguration || !SyncFiles.Configuration(f.Path))).ToArray();
            var assets = published.Assets.Where(a => !excluded.Contains(a.Path) && (!ignoreConfiguration || !SyncFiles.Configuration(a.Path))).ToArray();
            var files = records.ToLookup(f => f.Path, StringComparer.Ordinal);
            return records.Length == assets.Length && assets.All(asset =>
            {
                var records = files[asset.Path];
                if (records.Count() != 1) return false;
                var record = records.Single();
                return record.MatchesV3(asset) || (SyncFiles.Configuration(record.Path)
                    && record.Owned == false && record.Hash == "" && record.Sha256 == null && record.Length == null);
            });
        }

        public SyncPlan? PlanSync(SyncProgress? progress = null)
        {
            var origin = ConfiguredOrigin();
            var cancel = progress?.Token ?? default;
            var catalog = _delivery.Fetch(origin, progress, cancel);
            cancel.ThrowIfCancellationRequested();
            using var spool = TransferSpool.Acquire(_gameRoot, origin, _config.SpoolMaxBytes);
            var snapshot = RebaselineLegacy(spool, catalog, LoadState(), progress, cancel);
            var state = snapshot.Parse();
            CheckStateOrigin(state, origin);
            var files = Guard(catalog, state, origin, cancel, progress);
            using var scan = files.IndexPaths();
            var plan = new SyncPlan(new SyncPlan.ExecutionInput(catalog, origin, snapshot, spool.Epoch())) { State = state };
            files.Progress = progress;
            files.Cancel = cancel;
            var replacements = new List<ReplacementConsent>();
            var excluded = new HashSet<string>(catalog.Exclusions, StringComparer.OrdinalIgnoreCase);
            var current = state.Mods.ToDictionary(m => m.Id);
            var inventory = new Dictionary<long, (CatalogGroup Group, CatalogMod Mod)>();
            foreach (var group in catalog.Groups)
                foreach (var mod in group.Mods)
                {
                    cancel.ThrowIfCancellationRequested();
                    inventory.Add(mod.Id, (group, mod));
                    var required = group.Tier == "required";
                    if (!required && !state.EnabledGroups.Contains(group.Slug)) continue;
                    current.TryGetValue(mod.Id, out var existing);
                    var skipped = !required && state.SkippedMods.Contains(mod.Id);
                    if (skipped && existing == null) continue;
                    plan.WantedMods.Add(mod.Id, mod);
                    if (skipped) continue;
                    var row = new PlannedMod { Id = mod.Id, Name = mod.Name, Version = mod.Version,
                        GroupName = group.Name, GroupSlug = group.Slug, IsRequired = required, OldVersion = existing?.Version };
                    var nextIdentity = existing == null ? null : Identity(mod, excluded);
                    var publishedPaths = new HashSet<string>(mod.Assets.Select(a => a.Path), StringComparer.Ordinal);
                    if (existing == null) plan.Installs.Add(row);
                    else if (existing.Version != mod.Version || existing.Manifest != nextIdentity
                        || existing.Files.Any(f => !SyncFiles.Configuration(f.Path) && !excluded.Contains(f.Path) && !publishedPaths.Contains(f.Path))
                        || mod.Assets.Any(a => !excluded.Contains(a.Path) && !File.Exists(files.Resolve(a.Path))))
                    {
                        plan.Updates.Add(row);
                    }
                    else continue;
                    foreach (var asset in mod.Assets.Where(a => !excluded.Contains(a.Path) && !SyncFiles.Configuration(a.Path)))
                    {
                        var replacement = Candidate(catalog, mod, asset, files.Observe(asset.Path), files);
                        if (replacement != null) replacements.Add(replacement);
                    }
                }
            var configDecisions = catalog.Configs.Select(c => DecideConfig(state, files, c, excluded)).ToList();
            plan.ConfigActions = configDecisions
                .Where(d => d.Action == ConfigAction.Install || d.Action == ConfigAction.Overwrite || d.Action == ConfigAction.Remove)
                .Select(d => new PlannedConfig { Path = d.Config.Path, Policy = d.Config.Policy, Action = d.Action.ToString() })
                .ToList();
            plan.Captured!.SealOffers(replacements);
            plan.Replacements = replacements.AsReadOnly();
            foreach (var mod in current.Values.Where(m => !plan.WantedMods.ContainsKey(m.Id)))
            {
                inventory.TryGetValue(mod.Id, out var item);
                plan.Removals.Add(new PlannedMod { Id = mod.Id, Name = item.Mod?.Name ?? $"Mod {mod.Id}", Version = mod.Version,
                    GroupName = item.Group?.Name ?? "", GroupSlug = item.Group?.Slug ?? "" });
            }
            cancel.ThrowIfCancellationRequested();
            var groups = _config.RegisterOptionalGroups(catalog.Groups.ToList());
            var groupsChanged = !state.OptionalGroups.Select(g => (g.Slug, g.Name, g.Description))
                .SequenceEqual(groups.Select(g => (g.Slug, g.Name, g.Description)));
            state.OptionalGroups = groups;
            if (plan.Installs.Count + plan.Updates.Count + plan.Removals.Count + plan.ConfigActions.Count == 0)
            {
                var skipsChanged = state.SkippedMods.RemoveWhere(id => !inventory.ContainsKey(id)) != 0;
                var orphansChanged = PruneExcludedOrphans(state.Mods,
                    inventory.ToDictionary(item => item.Key, item => item.Value.Mod), excluded);
                RequireCurrent(origin, catalog, progress, cancel);
                RequireStateAndOrigin(files, snapshot, origin);
                if (groupsChanged || skipsChanged || orphansChanged)
                {
                    spool.RequireFree(StateBytes(state));
                    progress?.BeginApply();
                    spool.AdvanceEpoch();
                    state.Save(snapshot.Target);
                }
                else cancel.ThrowIfCancellationRequested();
                SendReport("up_to_date", state.Mods, null);
            }
            return plan;
        }

        // This is a one-time acceptance of current bytes, not verification of the old checksum.
        private ConvoyState.Snapshot RebaselineLegacy(TransferSpool spool, DeliveryManifest catalog,
            ConvoyState.Snapshot snapshot, SyncProgress? progress, CancellationToken cancel)
        {
            var state = snapshot.Parse();
            CheckStateOrigin(state, spool.Origin);
            var excluded = new HashSet<string>(catalog.Exclusions, StringComparer.OrdinalIgnoreCase);
            var legacy = LegacyRecords(state).Where(f => !excluded.Contains(f.Path)).ToArray();
            if (legacy.Length == 0) return snapshot;
            var files = Guard(catalog, state, spool.Origin, cancel, progress);
            files.Progress = progress;
            files.Cancel = cancel;
            RequireStateAndOrigin(files, snapshot, spool.Origin);
            progress?.SetPhase("Accepting installed files");
            files.ObserveAll(legacy.Select(f => f.Path));
            foreach (var file in legacy)
            {
                var actual = files.Observe(file.Path);
                file.Legacy = new LegacyFileBaseline { Hash = file.Hash, Sha256 = file.Sha256,
                    Length = file.Length, Owned = file.Owned };
                file.Hash = actual?.Xxh3_128 ?? "";
                file.Length = actual?.Length;
                file.Sha256 = null;
            }
            progress?.BeforeStateSave?.Invoke();
            RequireCurrent(spool.Origin, catalog, progress, cancel);
            files.RecheckObserved();
            RequireStateAndOrigin(files, snapshot, spool.Origin);
            spool.RequireFree(StateBytes(state));
            void Commit()
            {
                spool.AdvanceEpoch();
                state.Save(snapshot.Target);
            }
            if (progress != null) progress.CommitLegacyBaseline(Commit, cancel);
            else
            {
                cancel.ThrowIfCancellationRequested();
                Commit();
            }
            _log.LogInfo($"Accepted current bytes for {legacy.Length} legacy file records");
            return LoadState();
        }

        // Panel toggles are deltas, not authority to write the panel's cached ownership record.
        internal void SavePanelSelection(IEnumerable<string> enable, IEnumerable<string> disable,
            IEnumerable<long> skip, IEnumerable<long> unskip)
        {
            var origin = ConfiguredOrigin();
            using var spool = TransferSpool.Acquire(_gameRoot, origin, _config.SpoolMaxBytes);
            var snapshot = LoadState();
            var state = snapshot.Parse();
            CheckStateOrigin(state, origin);
            state.EnabledGroups.UnionWith(enable);
            state.EnabledGroups.ExceptWith(disable);
            state.SkippedMods.UnionWith(skip);
            state.SkippedMods.ExceptWith(unskip);
            spool.RequireFree(StateBytes(state));
            RequireStateAndOrigin(new SyncFiles(_gameRoot, state.Mods), snapshot, origin);
            spool.AdvanceEpoch();
            state.Save(snapshot.Target);
        }

        public DeliveryManifest FetchCatalogPublic() => FetchCatalogForRepair(null);

        internal SyncResult ExecuteFreshRepair(bool bundlesOnly, SyncProgress progress) =>
            ExecuteRedownload(FetchCatalogForRepair(progress), bundlesOnly, progress);

        public InstalledFileVerification VerifyInstalledFiles(SyncProgress? progress = null, CancellationToken cancel = default)
        {
            using var linked = LinkCancellation(progress, cancel);
            cancel = linked?.Token ?? progress?.Token ?? cancel;
            var origin = ConfiguredOrigin();
            var catalog = _delivery.Fetch(origin, progress, cancel);
            using var spool = TransferSpool.Acquire(_gameRoot, origin, _config.SpoolMaxBytes);
            var captured = new SyncPlan.ExecutionInput(catalog, origin, LoadState(), spool.Epoch());
            var report = VerifyInstalledLocked(captured, progress, cancel);
            RequireCurrent(origin, catalog, progress, cancel);
            return report;
        }

        private InstalledFileVerification VerifyInstalledLocked(SyncPlan.ExecutionInput captured, SyncProgress? progress, CancellationToken cancel)
        {
            var state = captured.Snapshot.Parse();
            CheckStateOrigin(state, captured.Origin);
            var files = new SyncFiles(_gameRoot, Array.Empty<ModState>(), cancel) { Progress = progress };
            RequireStateAndOrigin(files, captured.Snapshot, captured.Origin);
            var published = captured.Catalog.Groups.SelectMany(g => g.Mods).ToDictionary(m => m.Id);
            var excluded = new HashSet<string>(captured.Catalog.Exclusions, StringComparer.OrdinalIgnoreCase);
            var changed = new HashSet<long>(state.Mods.Where(m => !published.TryGetValue(m.Id, out var mod)
                || !ExactInventory(m, mod, excluded, ignoreConfiguration: true)).Select(m => m.Id));
            var assets = Assets(published.Values.SelectMany(m => m.Assets));
            var records = state.Mods.SelectMany(m => m.Files.Select(f => (Mod: m, File: f))).ToArray();
            using (files.IndexPaths())
                foreach (var record in records)
                {
                    if (SyncFiles.Private(record.File.Path)) throw new IOException("Private path in Convoy install record: " + record.File.Path);
                    files.Resolve(record.File.Path);
                }
            var groups = records.Where(r => !SyncFiles.Configuration(r.File.Path) && !excluded.Contains(r.File.Path))
                .GroupBy(r => r.File.Path, StringComparer.Ordinal).ToArray();
            progress?.SetPhase("Verifying installed files");
            files.ObserveAll(groups.Select(g => g.Key));
            var issues = new List<InstalledFileIssue>();
            foreach (var group in groups)
            {
                cancel.ThrowIfCancellationRequested();
                var actual = files.Observe(group.Key);
                var valid = group.All(r => r.File.Sha256 == null && DeliveryManifest.Hex(r.File.Hash, 32) && r.File.Length.HasValue);
                var matches = valid && actual != null && group.All(r => r.File.Hash == actual.Xxh3_128 && r.File.Length == actual.Length);
                if (matches) continue;
                string? blocked = !valid ? "Legacy or incomplete checksum; run normal sync first"
                    : group.Any(r => !SyncFiles.Owns(r.File)) ? "Unowned file; restore it manually"
                    : group.Any(r => changed.Contains(r.Mod.Id)) ? "Revision changed; use Sync Now"
                    : null;
                assets.TryGetValue(group.Key, out var expected);
                if (blocked == null && (expected == null || group.Any(r => r.File.Hash != expected.Xxh3_128 || r.File.Length != expected.Length)))
                    blocked = "Conflicting installed records; resolve ownership before repair";
                issues.Add(new InstalledFileIssue(group.Key, group.Select(r => r.Mod.Id), !valid ? InstalledFileIssueKind.Unverifiable
                    : actual == null ? InstalledFileIssueKind.Missing : InstalledFileIssueKind.Mismatched, blocked, expected, actual));
            }
            RequireStateAndOrigin(files, captured.Snapshot, captured.Origin);
            cancel.ThrowIfCancellationRequested();
            return new InstalledFileVerification(captured, issues, changed);
        }

        public SyncResult ExecuteVerifiedRepair(InstalledFileVerification verification, IReadOnlyList<string> confirmedPaths,
            SyncProgress? progress = null, CancellationToken cancel = default)
        {
            using var linked = LinkCancellation(progress, cancel);
            cancel = linked?.Token ?? progress?.Token ?? cancel;
            try
            {
                var captured = verification.Captured;
                using var spool = TransferSpool.Acquire(_gameRoot, captured.Origin, _config.SpoolMaxBytes);
                if (captured.Epoch != spool.Epoch()) throw new IOException("Game root changed; verify again before repairing");
                RequireCurrent(captured.Origin, captured.Catalog, progress, cancel);
                var selected = confirmedPaths.ToArray();
                if (selected.Length == 0 || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length)
                    throw new IOException("Invalid verified repair selection");
                var grants = verification.Issues.ToDictionary(i => i.Path, StringComparer.Ordinal);
                var fresh = VerifyInstalledLocked(captured, progress, cancel).Issues.ToDictionary(i => i.Path, StringComparer.Ordinal);
                var incoming = new Dictionary<string, DeliveryAsset>(StringComparer.Ordinal);
                foreach (var path in selected)
                {
                    if (!grants.TryGetValue(path, out var grant) || !grant.CanRepair || grant.Expected == null
                        || !fresh.TryGetValue(path, out var issue) || !issue.CanRepair || issue.Expected == null
                        || !issue.Expected.Same(grant.Expected) || !SameObservation(issue.Observed, grant.Observed))
                        throw new IOException("Repair finding changed or is protected; verify again: " + path);
                    incoming.Add(path, issue.Expected);
                }
                var state = captured.Snapshot.Parse();
                var files = Guard(captured.Catalog, state, captured.Origin, cancel);
                files.Progress = progress;
                files.Cancel = cancel;
                files.PreflightVerifiedRepair(incoming, state.Mods.SelectMany(m => m.Files),
                    (asset, actual) => SameObservation(actual, grants[asset.Path].Observed));
                var result = Apply(spool, captured.Origin, captured.Catalog, files, incoming, captured.Snapshot,
                    () => { }, progress, cancel);
                SendReport(result == SyncResult.UpToDate ? "up_to_date" : "updated", state.Mods, null);
                return result;
            }
            catch (Exception ex) { return Failed(ex, progress); }
        }

        private static bool SameObservation(DeliveryAsset? left, DeliveryAsset? right)
            => left == null ? right == null : right != null && left.Same(right);

        internal DeliveryManifest FetchCatalogForRepair(SyncProgress? progress) => _delivery.Fetch(ConfiguredOrigin(), progress, progress?.Token ?? default);

        public SyncResult ExecuteRedownload(DeliveryManifest catalog, bool bundlesOnly, SyncProgress? progress = null, CancellationToken cancel = default)
        {
            using var linked = LinkCancellation(progress, cancel);
            cancel = linked?.Token ?? progress?.Token ?? cancel;
            try
            {
                cancel.ThrowIfCancellationRequested();
                var origin = ConfiguredOrigin();
                using var spool = TransferSpool.Acquire(_gameRoot, origin, _config.SpoolMaxBytes);
                var snapshot = RebaselineLegacy(spool, catalog, LoadState(), progress, cancel);
                var state = snapshot.Parse();
                var transaction = Guard(catalog, state, origin, cancel);
                RequireStateAndOrigin(transaction, snapshot, origin);
                var ids = new HashSet<long>(state.Mods.Select(m => m.Id));
                var mods = catalog.Groups.SelectMany(g => g.Mods).Where(m => ids.Contains(m.Id)).ToDictionary(m => m.Id);
                if (!bundlesOnly)
                    return ExecuteSyncLocked(spool, new SyncPlan.ExecutionInput(catalog, origin, snapshot, spool.Epoch()), Array.Empty<long>(),
                        mods.Keys.ToList(), state.SkippedMods, Array.Empty<ReplacementConsent>(), progress, cancel, repair: true);
                var excluded = new HashSet<string>(catalog.Exclusions, StringComparer.OrdinalIgnoreCase);
                if (state.Mods.Any(m => !mods.TryGetValue(m.Id, out var published) || !ExactInventory(m, published, excluded)))
                    throw new InvalidOperationException("Bundle repair requires an exact installed Convoy revision for every mod; run normal sync first");
                transaction.Progress = progress;
                transaction.Cancel = cancel;
                var incoming = Assets(mods.Values.SelectMany(m => m.Bundles).Where(a => !excluded.Contains(a.Path)));
                transaction.PreflightWithConsent(incoming, Array.Empty<ModFileState>(), Array.Empty<ModFileState>(), null, true);
                var result = Apply(spool, origin, catalog, transaction, incoming, snapshot, () => { }, progress, cancel, force: true);
                SendReport(result == SyncResult.UpToDate ? "up_to_date" : "updated", state.Mods, null);
                return result;
            }
            catch (Exception ex) { return Failed(ex, progress); }
        }

        private static Dictionary<string, DeliveryAsset> Assets(IEnumerable<DeliveryAsset> entries)
            => entries.GroupBy(a => a.Path, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        private static CancellationTokenSource? LinkCancellation(SyncProgress? progress, CancellationToken cancel) =>
            progress != null && cancel.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(progress.Token, cancel) : null;

        public SyncResult ExecuteSync(SyncPlan plan, List<long> confirmedModIds, HashSet<long> skippedModIds,
            IReadOnlyList<ReplacementConsent> consents, SyncProgress? progress = null, CancellationToken cancel = default)
        {
            using var linked = LinkCancellation(progress, cancel);
            cancel = linked?.Token ?? progress?.Token ?? cancel;
            try
            {
                cancel.ThrowIfCancellationRequested();
                var captured = plan.Captured ?? throw new InvalidOperationException("Missing Convoy execution plan; replan before applying");
                if (ConfiguredOrigin() != captured.Origin || FileDelivery.Origin(plan.ServerUrl) != captured.Origin)
                    throw new InvalidOperationException("SPT origin changed since planning");
                if (!ReferenceEquals(plan.Catalog, captured.Catalog))
                    throw new InvalidOperationException("Convoy catalog changed since planning; replan before applying");
                var displayedRemovals = plan.Removals.Select(m => m.Id).ToArray();
                using var spool = TransferSpool.Acquire(_gameRoot, captured.Origin, _config.SpoolMaxBytes);
                return ExecuteSyncLocked(spool, captured, displayedRemovals, confirmedModIds, skippedModIds, consents.ToArray(), progress, cancel);
            }
            catch (Exception ex) { return Failed(ex, progress); }
        }

        private SyncResult ExecuteSyncLocked(TransferSpool spool, SyncPlan.ExecutionInput captured, IReadOnlyList<long> displayedRemovals,
            List<long> confirmedModIds, HashSet<long> skippedModIds, IReadOnlyList<ReplacementConsent> consents,
            SyncProgress? progress, CancellationToken cancel, bool repair = false)
        {
            var origin = captured.Origin;
            if (spool.Origin != origin || ConfiguredOrigin() != origin)
                throw new InvalidOperationException("SPT origin changed since planning");
            var catalog = captured.Catalog;
            var snapshot = captured.Snapshot;
            var state = snapshot.Parse();
            var transaction = Guard(catalog, state, origin, cancel);
            if (captured.Epoch != spool.Epoch()) throw new FileDelivery.DeliveryFailure("publication changed or game root updated; replan before applying");
            transaction.Progress = progress;
            transaction.Cancel = cancel;
            RequireStateAndOrigin(transaction, snapshot, origin);
            var confirmed = new HashSet<long>(confirmedModIds);
            var groups = catalog.Groups.SelectMany(g => g.Mods.Select(m => (m.Id, Group: g))).ToDictionary(x => x.Id, x => x.Group);
            var published = catalog.Groups.SelectMany(g => g.Mods).ToDictionary(m => m.Id);
            var installed = state.Mods.ToDictionary(m => m.Id);
            var removed = repair ? new HashSet<long>() : new HashSet<long>(installed.Keys.Where(id =>
                !groups.TryGetValue(id, out var group) || (group.Tier != "required" && !state.EnabledGroups.Contains(group.Slug))));
            if (!removed.SetEquals(displayedRemovals) || confirmed.Count != confirmedModIds.Count || confirmed.Any(id =>
                removed.Contains(id) || !groups.TryGetValue(id, out var group) || (repair ? !installed.ContainsKey(id)
                    : group.Tier != "required" && (!state.EnabledGroups.Contains(group.Slug) || state.SkippedMods.Contains(id)))))
                throw new InvalidOperationException("Invalid confirmed mod selection");
            var accepted = published.Values.Where(m => confirmed.Contains(m.Id)).ToList();
            var retained = state.Mods.Where(m => !confirmed.Contains(m.Id) && !removed.Contains(m.Id)).ToList();
            var excluded = new HashSet<string>(catalog.Exclusions, StringComparer.OrdinalIgnoreCase);
            var incoming = Assets(accepted.SelectMany(m => m.Assets).Where(a => !excluded.Contains(a.Path)));
            var configDecisions = catalog.Configs.Select(c => DecideConfig(state, transaction, c, excluded)).ToList();
            transaction.TrackConfigs(state.Configs);
            transaction.CatalogConfigPaths.UnionWith(catalog.Configs.Select(c => c.Path));
            transaction.Authoritative.UnionWith(configDecisions.Where(d => d.Authoritative).Select(d => d.Config.Path));
            foreach (var decision in configDecisions.Where(d => d.Included))
                incoming[decision.Config.Path] = decision.Config.Asset;
            var retiredConfigs = configDecisions.Where(d => d.Action == ConfigAction.Remove).Select(d => d.Prior!).ToList();
            var identities = accepted.ToDictionary(m => m.Id, m => Identity(m, excluded));
            var contributors = accepted.SelectMany(m => m.Assets.Where(a => !excluded.Contains(a.Path)).Select(a => (a.Path, Mod: m)))
                .ToLookup(x => x.Path, x => x.Mod, StringComparer.Ordinal);
            var grants = new Dictionary<(string, string, long, string, string, string), ReplacementConsent>();
            foreach (var consent in consents)
                if (!captured.Offered(consent) || grants.ContainsKey(consent.Identity))
                    throw new IOException("Replacement consent was not offered or is duplicated; replan");
                else grants.Add(consent.Identity, consent);
            ReplacementDecision Approved(DeliveryAsset asset, DeliveryAsset actual)
            {
                if (repair) return ReplacementDecision.Deny;
                var backup = false;
                foreach (var mod in contributors[asset.Path])
                {
                    var expected = Candidate(catalog, mod, asset, actual, transaction);
                    if (expected == null || !grants.TryGetValue(expected.Identity, out var grant)) return ReplacementDecision.Deny;
                    grants.Remove(expected.Identity);
                    backup |= grant.KeepBackup;
                }
                return backup ? ReplacementDecision.BackupAndOverwrite : ReplacementDecision.Overwrite;
            }
            transaction.PreflightWithConsent(incoming, retained.SelectMany(m => m.Files), state.Mods
                .Where(m => confirmed.Contains(m.Id) || removed.Contains(m.Id)).SelectMany(m => m.Files).Where(f => !excluded.Contains(f.Path)), Approved, repair);
            if (grants.Count != 0) throw new IOException("Replacement consent no longer matches the accepted update and installed original; replan");
            foreach (var record in retiredConfigs) transaction.RetireConfig(record);
            var updatedMods = accepted.ToDictionary(m => m.Id, m =>
            {
                installed.TryGetValue(m.Id, out var prior);
                var records = m.Assets.Where(asset => !excluded.Contains(asset.Path)).Select(asset =>
                {
                    var record = transaction.Record(asset);
                    if (prior != null)
                    {
                        var priorFile = prior.Files.SingleOrDefault(f => f.Path == asset.Path);
                        if (priorFile != null && SyncFiles.Configuration(asset.Path)) return priorFile;
                        record.Legacy = priorFile?.Legacy;
                    }
                    return record;
                }).ToList();
                if (prior != null)
                {
                    var paths = new HashSet<string>(records.Select(f => f.Path), StringComparer.Ordinal);
                    records.AddRange(prior.Files.Where(f => (SyncFiles.Configuration(f.Path) || excluded.Contains(f.Path)) && !paths.Contains(f.Path)));
                }
                return new ModState { Id = m.Id, Version = m.Version, Manifest = identities[m.Id], Files = records };
            });
            var next = repair ? state.Mods.Select(m => updatedMods.TryGetValue(m.Id, out var update) ? update : m).ToList()
                : retained.Select(m => new ModState { Id = m.Id, Version = m.Version, Manifest = m.Manifest, Files = m.Files.ToList() })
                    .Concat(updatedMods.Values).ToList();
            if (!repair) TransferExcludedEvidence(state.Mods, next, published, excluded);
            var skipped = new HashSet<long>(skippedModIds);
            if (!repair)
            {
                skipped.ExceptWith(confirmed);
                skipped.IntersectWith(published.Keys);
            }
            var updated = new ConvoyState { ServerUrl = repair ? state.ServerUrl : OriginName(origin), Mods = next,
                EnabledGroups = state.EnabledGroups, OptionalGroups = repair ? state.OptionalGroups : _config.RegisterOptionalGroups(catalog.Groups.ToList()), SkippedMods = skipped,
                Configs = NextConfigRecords(transaction, configDecisions) };
            var changedState = JsonConvert.SerializeObject(state) != JsonConvert.SerializeObject(updated);
            var result = Apply(spool, origin, catalog, transaction, incoming, snapshot, () =>
            {
                if (!changedState) return;
                progress?.BeforeStateSave?.Invoke();
                RequireStateAndOrigin(transaction, snapshot, origin);
                updated.Save(snapshot.Target);
            }, progress, cancel, changedState ? StateBytes(updated) : 0, force: repair);
            SendReport(result == SyncResult.UpToDate ? "up_to_date" : "updated", next, null);
            return result;
        }

        private static bool PruneExcludedOrphans(IReadOnlyCollection<ModState> mods,
            IReadOnlyDictionary<long, CatalogMod> published, ISet<string> excluded)
        {
            var advertised = new HashSet<string>(mods.Where(m => published.ContainsKey(m.Id))
                .SelectMany(m => published[m.Id].Assets).Select(a => a.Path), StringComparer.Ordinal);
            var removed = 0;
            foreach (var mod in mods)
                removed += mod.Files.RemoveAll(f => excluded.Contains(f.Path) && !advertised.Contains(f.Path));
            return removed != 0;
        }

        private static void TransferExcludedEvidence(IEnumerable<ModState> previous, IReadOnlyCollection<ModState> next,
            IReadOnlyDictionary<long, CatalogMod> published, ISet<string> excluded)
        {
            PruneExcludedOrphans(next, published, excluded);
            var evidence = previous.SelectMany(mod => mod.Files.Where(f => excluded.Contains(f.Path))
                .Select(file => (mod.Id, File: file)))
                .GroupBy(item => item.File.Path, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.OrderByDescending(item =>
                    DeliveryManifest.Hex(item.File.Hash, 32) && item.File.Sha256 == null && item.File.Length != null)
                    .ThenByDescending(item => item.File.Legacy != null).ThenBy(item => item.Id).First().File,
                    StringComparer.Ordinal);
            foreach (var mod in next)
            {
                if (!published.TryGetValue(mod.Id, out var catalogMod)) continue;
                var paths = new HashSet<string>(mod.Files.Select(file => file.Path), StringComparer.Ordinal);
                foreach (var asset in catalogMod.Assets)
                    if (excluded.Contains(asset.Path) && paths.Add(asset.Path) && evidence.TryGetValue(asset.Path, out var record))
                        mod.Files.Add(record);
            }
        }

        private void RequireCurrent(Uri origin, DeliveryManifest catalog, SyncProgress? progress, CancellationToken cancel, FileDelivery.ManifestBudget? budget = null)
        {
            if (ConfiguredOrigin() != origin || !_delivery.IsCurrent(origin, catalog.Generation, progress, cancel, budget))
                throw new FileDelivery.DeliveryFailure("publication changed or is unavailable; replan before applying");
        }

        private static long StateBytes(ConvoyState state) => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(state, Formatting.Indented));

        internal Func<string, long>? AvailableSpace { get; set; }
        internal Func<string, string>? VolumeIdentity { get; set; }

        private SyncResult Apply(TransferSpool spool, Uri origin, DeliveryManifest catalog, SyncFiles files, Dictionary<string, DeliveryAsset> incoming,
            ConvoyState.Snapshot snapshot, Action saveState, SyncProgress? progress, CancellationToken cancel, long stateBytes = 0, bool force = false)
        {
            var writes = files.Writes.Select(path => incoming[path]).ToArray();
            var unique = (force ? incoming.Values.Where(a => files.RepairEligible(a.Path)) : writes).GroupBy(a => a.Xxh3_128).Select(g => g.First()).ToArray();
            var metadataBytes = checked(stateBytes + (writes.LongLength + files.RemovalCount) * 4096 + 64 * 1024L);
            var applyBytes = checked(writes.Sum(a => a.Length) + metadataBytes); // Existing rollback files are renamed, not copied.
            void CheckVolumes() => spool.CheckVolumes(files.Mutations.Concat(files.RecoveryPaths).Select(files.Resolve).Append(snapshot.Target), VolumeIdentity);
            CheckVolumes();
            if (force) foreach (var asset in unique) FileDelivery.PrepareForcedRetrieval(asset, spool);
            spool.Reserve(unique, checked(applyBytes + files.RecoveryBytes));
            using var prepared = spool.PrepareInstall(writes, cancel);
            progress?.Plan(unique.Sum(a => a.Length));
            var manifestBudget = _delivery.NewManifestBudget();
            var failures = new ConcurrentQueue<Exception>();
            var workerCount = Math.Min(DownloadWorkers, unique.Length);
            var next = workerCount - 1;
            var workers = Enumerable.Range(0, workerCount).Select(first => Task.Run(() =>
            {
                // Each worker reuses its own slot without changing the game's ServicePoint limits.
                var connectionGroup = "io.cebarks.convoy.objects." + first.ToString(System.Globalization.CultureInfo.InvariantCulture);
                for (var i = first; ; i = Interlocked.Increment(ref next))
                {
                    if (i >= unique.Length) return;
                    var asset = unique[i];
                    try { _delivery.Stage(origin, catalog.Generation, asset, spool, progress, cancel, manifestBudget, connectionGroup, prepared); }
                    catch (Exception ex) { failures.Enqueue(ex); return; }
                    if (!failures.IsEmpty) return;
                }
            })).ToArray();
            Task.WaitAll(workers);
            cancel.ThrowIfCancellationRequested();
            if (failures.TryPeek(out var failure)) throw failure;
            progress?.SetPhase("Verifying");
            files.AdvanceEpoch = spool.AdvanceEpoch;
            void CheckApplyAdmission()
            {
                cancel.ThrowIfCancellationRequested();
                CheckVolumes();
                spool.RequireFree(checked((prepared != null ? metadataBytes : applyBytes) + files.PendingRecoveryBytes), AvailableSpace);
            }
            CheckApplyAdmission();
            files.ApplyWithPrecommit((path, output) => spool.CopyVerified(incoming[path], output), saveState,
                () => RequireCurrent(origin, catalog, progress, cancel, manifestBudget),
                () => RequireStateAndOrigin(files, snapshot, origin), CheckApplyAdmission, prepared == null ? null : prepared.Place);
            if (files.RecoveryNotice is string recovery)
            {
                _log.LogInfo(recovery);
                progress?.SetRecovery(recovery);
            }
            return !files.HasChanges ? SyncResult.UpToDate : files.NeedsRestart ? SyncResult.RestartRequired : SyncResult.Applied;
        }

        private SyncResult Failed(Exception ex, SyncProgress? progress)
        {
            var detail = ex.Message;
            if (ex.Data["ConvoyRecovery"] is string recovery)
            {
                detail += "\n" + recovery;
                _log.LogInfo(recovery);
                progress?.SetRecovery(recovery);
            }
            if (ex is OperationCanceledException || progress?.CancellationRequested == true)
            {
                progress?.SetError(detail);
                return SyncResult.Cancelled;
            }
            var stale = ex is FileDelivery.DeliveryFailure failure && (failure.Code == "stale_generation" || failure.Code.StartsWith("publication changed"));
            _log.LogError("Convoy apply failed: " + detail);
            SendReport("failed", null, ex.Message);
            progress?.SetError(detail);
            return stale && progress != null ? SyncResult.Replan : SyncResult.Failed;
        }

        internal void SendReport(string result, List<ModState>? mods, string? error)
        {
            try
            {
                var report = new Dictionary<string, object>
                {
                    ["aid"] = SPT.Common.Http.RequestHandler.SessionId,
                    ["result"] = result,
                    ["client_version"] = VersionInfo.Version,
                };

                if (mods != null)
                    report["mods"] = mods.Select(m => new { id = m.Id, version = m.Version }).ToArray();

                if (error != null)
                    report["error"] = error;

                var json = JsonConvert.SerializeObject(report);
                var request = FileDelivery.Request(ConfiguredOrigin(), "/quma/convoy/report");
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Timeout = 10_000;
                var body = Encoding.UTF8.GetBytes(json);
                request.ContentLength = body.Length;
                using (var s = request.GetRequestStream())
                    s.Write(body, 0, body.Length);
                using (request.GetResponse()) { }
                _log.LogDebug($"Sync report sent: {result}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"Failed to send sync report: {ex.Message}");
            }
        }
    }
}
