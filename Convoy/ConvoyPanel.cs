using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;

namespace Convoy
{
    public class ConvoyPanel
    {
        private enum Tab { Status, Mods }

        private readonly ConfigEntry<KeyboardShortcut> _keybind;
        private readonly Action _onSyncRequested;
        private readonly Action _onRedownloadBundles;
        private readonly Action _onRedownloadAllMods;
        private readonly Func<bool> _isSyncInProgress;
        private readonly Func<bool> _isInRaid;
        private readonly Action? _onVerificationRequested;
        private readonly Action<IReadOnlyList<string>>? _onVerifiedRepair;
        private readonly ConfigEntry<bool>? _startupVerification;
        private InstalledFileVerification? _verification;
        private readonly HashSet<string> _repairSelected = new HashSet<string>(StringComparer.Ordinal);
        private bool _confirmVerificationRepair;

        private bool _open;
        private Tab _activeTab = Tab.Status;

        private ConvoyState _state = new ConvoyState();
        private SyncOutcome? _outcome;
        private DeliveryManifest? _catalog;

        // Group collapse state (shared across tabs)
        private readonly Dictionary<string, bool> _groupCollapsed = new Dictionary<string, bool>();

        // Mods tab: per-mod checkbox state
        private readonly Dictionary<long, bool> _modChecked = new Dictionary<long, bool>();
        private bool _modsDirty;
        private bool _stateDirty;
        private bool _deferDraftFlush;
        private HashSet<string> _savedGroups = new HashSet<string>();
        private HashSet<long> _savedSkips = new HashSet<long>();

        // Scroll positions per tab
        private Vector2 _statusScroll;
        private Vector2 _modsScroll;

        // Cached IMGUI resources
        private Texture2D? _overlayTex;
        private Texture2D? _panelBgTex;
        private Texture2D? _tabActiveTex;
        private GUIStyle? _panelStyle;
        private GUIStyle? _titleStyle;
        private GUIStyle? _headerStyle;
        private GUIStyle? _modStyle;
        private GUIStyle? _tabStyle;
        private GUIStyle? _tabActiveStyle;
        private GUIStyle? _infoStyle;
        private GUIStyle? _infoValueStyle;
        private GUIStyle? _dirtyStyle;
        private GUIStyle? _greenValueStyle;
        private GUIStyle? _yellowValueStyle;
        private GUIStyle? _redValueStyle;

        private const float PanelWidth = 500f;
        private const float PanelMaxHeight = 600f;
        private const float LineHeight = 26f;
        private const float Padding = 16f;
        private const float IndentWidth = 28f;
        private const float TabHeight = 32f;

        public bool IsOpen => _open;

        public ConvoyPanel(
            ConfigEntry<KeyboardShortcut> keybind,
            Action onSyncRequested,
            Action onRedownloadBundles,
            Action onRedownloadAllMods,
            Func<bool> isSyncInProgress,
            Func<bool> isInRaid,
            Action? onVerificationRequested = null,
            Action<IReadOnlyList<string>>? onVerifiedRepair = null,
            ConfigEntry<bool>? startupVerification = null)
        {
            _keybind = keybind;
            _onSyncRequested = onSyncRequested;
            _onRedownloadBundles = onRedownloadBundles;
            _onRedownloadAllMods = onRedownloadAllMods;
            _isSyncInProgress = isSyncInProgress;
            _isInRaid = isInRaid;
            _onVerificationRequested = onVerificationRequested;
            _onVerifiedRepair = onVerifiedRepair;
            _startupVerification = startupVerification;
        }

        public void UpdateState(ConvoyState state) => RefreshState(state, preserveDraft: false);

        internal void RefreshState(ConvoyState state, bool preserveDraft)
        {
            var savedGroups = new HashSet<string>(state.EnabledGroups);
            var savedSkips = new HashSet<long>(state.SkippedMods);
            if (preserveDraft && _stateDirty)
            {
                // Reapply only the user's pending edits to the new durable selection.
                state.EnabledGroups.UnionWith(_state.EnabledGroups.Except(_savedGroups));
                state.EnabledGroups.ExceptWith(_savedGroups.Except(_state.EnabledGroups));
                state.SkippedMods.UnionWith(_state.SkippedMods.Except(_savedSkips));
                state.SkippedMods.ExceptWith(_savedSkips.Except(_state.SkippedMods));
                _stateDirty = !state.EnabledGroups.SetEquals(savedGroups) || !state.SkippedMods.SetEquals(savedSkips);
            }
            else
            {
                _stateDirty = false;
                if (!preserveDraft)
                {
                    _modsDirty = false;
                    _deferDraftFlush = false;
                }
            }
            _state = state;
            _savedGroups = savedGroups;
            _savedSkips = savedSkips;
            RebuildModChecks();
        }

        public void UpdateOutcome(SyncOutcome outcome) => _outcome = outcome;

        public void UpdateCatalog(DeliveryManifest? catalog) => _catalog = catalog;

        public void Close() => _open = false;
        internal void OpenStatus() { _activeTab = Tab.Status; _open = true; }

        public void UpdateVerification(InstalledFileVerification? verification)
        {
            _verification = verification;
            _repairSelected.Clear();
            _confirmVerificationRepair = false;
        }

        public void HandleKeybind()
        {
            if (_keybind.Value.IsDown())
                _open = !_open;
        }

        internal void DeferDraftFlush() => _deferDraftFlush = true;

        internal void FlushAutomaticSelection(SyncEngine engine)
        {
            if (!_deferDraftFlush) FlushIfDirty(engine);
        }

        private void SelectionEdited()
        {
            _deferDraftFlush = false;
            _modsDirty = true;
            _stateDirty = true;
        }

        // Save only an independent user edit, not a side effect of a bundle action.
        internal void FlushIfDirty(SyncEngine engine)
        {
            if (!_stateDirty) return;
            engine.SavePanelSelection(
                _state.EnabledGroups.Except(_savedGroups), _savedGroups.Except(_state.EnabledGroups),
                _state.SkippedMods.Except(_savedSkips), _savedSkips.Except(_state.SkippedMods));
            _stateDirty = false;
            _deferDraftFlush = false;
            _savedGroups = new HashSet<string>(_state.EnabledGroups);
            _savedSkips = new HashSet<long>(_state.SkippedMods);
        }

        private void RebuildModChecks()
        {
            _modChecked.Clear();
            if (_catalog == null) return;
            foreach (var group in _catalog.Groups.Where(g => g.Tier == "optional"))
            {
                if (!_state.EnabledGroups.Contains(group.Slug)) continue;
                foreach (var mod in group.Mods)
                    _modChecked[mod.Id] = !_state.SkippedMods.Contains(mod.Id);
            }
        }

        private void EnsureStyles()
        {
            if (_panelStyle != null) return;

            _overlayTex = new Texture2D(1, 1);
            _overlayTex.SetPixel(0, 0, new Color(0, 0, 0, 0.7f));
            _overlayTex.Apply();

            _panelBgTex = new Texture2D(1, 1);
            _panelBgTex.SetPixel(0, 0, new Color(0.15f, 0.15f, 0.15f, 0.95f));
            _panelBgTex.Apply();

            _tabActiveTex = new Texture2D(1, 1);
            _tabActiveTex.SetPixel(0, 0, new Color(0.25f, 0.25f, 0.25f, 1f));
            _tabActiveTex.Apply();

            _panelStyle = new GUIStyle { normal = { background = _panelBgTex } };
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 20, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white }
            };
            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14, fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.9f, 0.9f, 0.9f, 1f) }
            };
            _modStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                normal = { textColor = new Color(0.8f, 0.8f, 0.8f, 1f) }
            };
            _tabStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.6f, 0.6f, 0.6f, 1f) }
            };
            _tabActiveStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white, background = _tabActiveTex }
            };
            _infoStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                normal = { textColor = new Color(0.6f, 0.6f, 0.6f, 1f) }
            };
            _infoValueStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                normal = { textColor = new Color(0.9f, 0.9f, 0.9f, 1f) }
            };
            _dirtyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                normal = { textColor = Color.yellow }
            };
            _greenValueStyle = new GUIStyle(_infoValueStyle) { normal = { textColor = Color.green } };
            _yellowValueStyle = new GUIStyle(_infoValueStyle) { normal = { textColor = Color.yellow } };
            _redValueStyle = new GUIStyle(_infoValueStyle) { normal = { textColor = Color.red } };
        }

        public void DrawPanel()
        {
            if (!_open) return;
            EnsureStyles();

            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), _overlayTex!);

            float panelHeight = PanelMaxHeight;
            float panelX = (Screen.width - PanelWidth) / 2f;
            float panelY = (Screen.height - panelHeight) / 2f;
            var panelRect = new Rect(panelX, panelY, PanelWidth, panelHeight);

            GUI.Box(panelRect, "", _panelStyle!);

            // Title
            float y = panelY + Padding;
            GUI.Label(new Rect(panelX, y, PanelWidth, 30f), "Convoy", _titleStyle!);

            // Close button
            if (GUI.Button(new Rect(panelX + PanelWidth - 36, y, 24, 24), "X"))
                _open = false;

            y += 36f;

            // Tab bar
            float tabWidth = (PanelWidth - Padding * 2) / 2f;
            float tabX = panelX + Padding;
            if (GUI.Button(new Rect(tabX, y, tabWidth, TabHeight), "Status",
                _activeTab == Tab.Status ? _tabActiveStyle! : _tabStyle!))
                _activeTab = Tab.Status;
            if (GUI.Button(new Rect(tabX + tabWidth, y, tabWidth, TabHeight), "Mods",
                _activeTab == Tab.Mods ? _tabActiveStyle! : _tabStyle!))
                _activeTab = Tab.Mods;

            y += TabHeight + 8f;

            float contentTop = y;
            float buttonAreaHeight = _activeTab == Tab.Status ? 172f : 108f;
            float contentHeight = panelY + panelHeight - contentTop - Padding - buttonAreaHeight;

            switch (_activeTab)
            {
                case Tab.Status:
                    DrawStatusTab(panelX, contentTop, contentHeight);
                    DrawSyncButton(panelX, contentTop + contentHeight);
                    break;
                case Tab.Mods:
                    DrawModsTab(panelX, contentTop, contentHeight);
                    DrawSyncButton(panelX, contentTop + contentHeight);
                    break;
            }
        }

        private GUIStyle StatusValueStyle(SyncResult? result)
        {
            switch (result)
            {
                case SyncResult.Applied:
                case SyncResult.UpToDate: return _greenValueStyle!;
                case SyncResult.RestartRequired: return _yellowValueStyle!;
                case SyncResult.Failed: return _redValueStyle!;
                default: return _infoValueStyle!;
            }
        }

        private void DrawStatusTab(float panelX, float top, float height)
        {
            float innerWidth = PanelWidth - Padding * 2;
            float y = 0f;

            // Header info lines: (label, value, style)
            var lines = new List<(string label, string value, GUIStyle style)>();

            lines.Add(("Convoy", VersionInfo.Version, _infoValueStyle!));
            if (_outcome?.QuartermasterVersion != null)
                lines.Add(("Quartermaster", _outcome.QuartermasterVersion, _infoValueStyle!));
            if (_outcome?.SptVersion != null)
                lines.Add(("SPT", _outcome.SptVersion, _infoValueStyle!));
            if (_outcome?.ServerUrl != null)
                lines.Add(("Server", _outcome.ServerUrl, _infoValueStyle!));

            if (_outcome != null)
            {
                var statusLabel = _outcome.Result switch
                {
                    SyncResult.UpToDate => "Up to date",
                     SyncResult.Applied => "Updated",
                    SyncResult.RestartRequired => "Updated — restart required",
                    SyncResult.Failed => "Failed",
                    _ => "Unknown"
                };
                lines.Add(("Last Sync", statusLabel, StatusValueStyle(_outcome.Result)));
                if (_outcome.Recovery != null)
                    lines.Add(("Recovery", _outcome.Recovery, _infoValueStyle!));
                if (_outcome.Result == SyncResult.Failed && !string.IsNullOrEmpty(_outcome.Error))
                    lines.Add(("Error", _outcome.Error!, _redValueStyle!));
            }

            float headerHeight = lines.Count * LineHeight + 8f;

            // Mod listing
            float modListHeight = CalculateModListHeight();
            float verificationHeight = _verification == null ? 0f
                : (3 + _verification.Issues.Count * 2 + (_verification.RevisionChangedModIds.Count > 0 ? 1 : 0)
                    + (_confirmVerificationRepair ? 2 : 0)) * LineHeight;
            float totalContent = headerHeight + modListHeight + verificationHeight;

            var scrollRect = new Rect(panelX + Padding, top, innerWidth, height);
            var contentRect = new Rect(0, 0, innerWidth - 20f, totalContent);
            _statusScroll = GUI.BeginScrollView(scrollRect, _statusScroll, contentRect);

            float labelWidth = 120f;
            foreach (var (label, value, style) in lines)
            {
                GUI.Label(new Rect(0, y, labelWidth, LineHeight), label, _infoStyle!);
                GUI.Label(new Rect(labelWidth, y, innerWidth - labelWidth - 20f, LineHeight), value, style);
                y += LineHeight;
            }
            y += 8f;

            y = DrawVerification(y, innerWidth - 20f);

            // Installed mods grouped
            DrawModList(y, innerWidth - 20f, readOnly: true);

            GUI.EndScrollView();
        }

        private float DrawVerification(float y, float width)
        {
            if (_verification == null) return y;
            var editable = !_isInRaid() && !_isSyncInProgress();
            GUI.Label(new Rect(0, y, width, LineHeight), _verification.Issues.Count == 0
                ? "Last verification: tracked files match installed revision"
                : $"Last verification: {_verification.Issues.Count} file issue(s)", _headerStyle!);
            y += LineHeight;
            if (_verification.RevisionChangedModIds.Count > 0)
            {
                GUI.Label(new Rect(0, y, width, LineHeight), "Published revisions changed — use Sync Now", _yellowValueStyle!);
                y += LineHeight;
            }
            foreach (var issue in _verification.Issues)
            {
                var selected = _repairSelected.Contains(issue.Path);
                if (editable && issue.CanRepair && !_confirmVerificationRepair)
                {
                    if (GUI.Toggle(new Rect(0, y, width, LineHeight), selected, issue.Path)) _repairSelected.Add(issue.Path);
                    else _repairSelected.Remove(issue.Path);
                }
                else GUI.Label(new Rect(0, y, width, LineHeight), (selected ? "[x] " : "") + issue.Path, _infoValueStyle!);
                y += LineHeight;
                GUI.Label(new Rect(0, y, width, LineHeight), issue.Kind + " — " + (issue.BlockReason ?? "Owned file; repair available"), _infoStyle!);
                y += LineHeight;
            }
            if (editable && _repairSelected.Count > 0)
            {
                if (!_confirmVerificationRepair)
                {
                    if (GUI.Button(new Rect(0, y, width, LineHeight), "Repair selected files…")) _confirmVerificationRepair = true;
                }
                else
                {
                    GUI.Label(new Rect(0, y, width, LineHeight), "Replace selected owned files with catalog bytes?", _yellowValueStyle!);
                    y += LineHeight;
                    if (GUI.Button(new Rect(0, y, width / 2, LineHeight), "Confirm repair"))
                    {
                        _confirmVerificationRepair = false;
                        _onVerifiedRepair?.Invoke(_repairSelected.ToArray());
                    }
                    if (GUI.Button(new Rect(width / 2, y, width / 2, LineHeight), "Cancel")) _confirmVerificationRepair = false;
                }
                y += LineHeight;
            }
            return y + LineHeight;
        }

        private void DrawModsTab(float panelX, float top, float height)
        {
            float innerWidth = PanelWidth - Padding * 2;
            bool inRaid = _isInRaid();

            if (inRaid)
            {
                GUI.Label(new Rect(panelX + Padding, top, innerWidth, LineHeight),
                    "(read-only in raid)", _infoStyle!);
                top += LineHeight;
                height -= LineHeight;
            }

            if (_modsDirty)
            {
                GUI.Label(new Rect(panelX + Padding, top, innerWidth, LineHeight),
                    "Changes pending — sync to apply", _dirtyStyle!);
                top += LineHeight;
                height -= LineHeight;
            }

            float contentHeight = CalculateModsTabHeight();
            var scrollRect = new Rect(panelX + Padding, top, innerWidth, height);
            var contentRect = new Rect(0, 0, innerWidth - 20f, contentHeight);
            _modsScroll = GUI.BeginScrollView(scrollRect, _modsScroll, contentRect);

            DrawModsTabContent(innerWidth - 20f, inRaid);

            GUI.EndScrollView();
        }

        private void DrawModList(float startY, float width, bool readOnly)
        {
            if (_catalog == null) return;
            float y = startY;

            var installedIds = new HashSet<long>(_state.Mods.Select(m => m.Id));
            var installedVersions = _state.Mods.ToDictionary(m => m.Id);

            foreach (var group in _catalog.Groups.OrderBy(g => g.Tier == "required" ? 0 : 1).ThenBy(g => g.Name))
            {
                var modsInGroup = group.Mods.Where(m => installedIds.Contains(m.Id)).ToList();
                if (modsInGroup.Count == 0) continue;

                var slug = group.Slug;
                var tierLabel = group.Tier == "required" ? "(required)" : "(optional)";
                bool collapsed = _groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug];
                var arrow = collapsed ? "▸" : "▾";

                if (GUI.Button(new Rect(0, y, width, LineHeight),
                    $"{arrow}  {group.Name}  {tierLabel} — {modsInGroup.Count} mods", _headerStyle!))
                    _groupCollapsed[slug] = !collapsed;
                y += LineHeight;

                if (!collapsed)
                {
                    foreach (var mod in modsInGroup)
                    {
                        var fileCount = installedVersions.TryGetValue(mod.Id, out var ms) ? ms.Files.Count : 0;
                        GUI.Label(new Rect(IndentWidth, y, width - IndentWidth, LineHeight),
                            $"{mod.Name} v{mod.Version} — {fileCount} files", _modStyle!);
                        y += LineHeight;
                    }
                }
                y += 4f;
            }
        }

        private void DrawModsTabContent(float width, bool inRaid)
        {
            if (_catalog == null) return;
            float y = 0f;

            var requiredGroups = _catalog.Groups.Where(g => g.Tier == "required").OrderBy(g => g.Name).ToList();
            var optionalGroups = _catalog.Groups.Where(g => g.Tier != "required").OrderBy(g => g.Name).ToList();

            if (requiredGroups.Count > 0)
                y = DrawModsSection(y, width, "__section_required", "Required", requiredGroups, inRaid);

            if (optionalGroups.Count > 0)
                y = DrawModsSection(y, width, "__section_optional", "Optional", optionalGroups, inRaid);
        }

        private float DrawModsSection(float y, float width, string sectionKey, string sectionLabel, List<CatalogGroup> groups, bool inRaid)
        {
            bool sectionCollapsed = _groupCollapsed.ContainsKey(sectionKey) && _groupCollapsed[sectionKey];
            var sectionArrow = sectionCollapsed ? "▸" : "▾";

            if (GUI.Button(new Rect(0, y, width, LineHeight), $"{sectionArrow}  {sectionLabel}", _titleStyle!))
                _groupCollapsed[sectionKey] = !sectionCollapsed;
            y += LineHeight + 2f;

            if (sectionCollapsed) return y;

            foreach (var group in groups)
            {
                bool isRequired = group.Tier == "required";
                var slug = group.Slug;
                bool collapsed = _groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug];
                var arrow = collapsed ? "▸" : "▾";

                if (GUI.Button(new Rect(IndentWidth, y, IndentWidth, LineHeight), arrow, _headerStyle!))
                    _groupCollapsed[slug] = !collapsed;

                if (isRequired)
                {
                    GUI.Label(new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight),
                        group.Name, _headerStyle!);
                }
                else
                {
                    bool groupEnabled = _state.EnabledGroups.Contains(slug);
                    bool newGroupEnabled = inRaid ? groupEnabled :
                        GUI.Toggle(new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight), groupEnabled,
                            $" {group.Name}");
                    if (newGroupEnabled != groupEnabled && !inRaid)
                    {
                        if (newGroupEnabled)
                            _state.EnabledGroups.Add(slug);
                        else
                            _state.EnabledGroups.Remove(slug);
                        RebuildModChecks();
                        SelectionEdited();
                    }
                }
                y += LineHeight;

                if (!collapsed)
                {
                    foreach (var mod in group.Mods)
                    {
                        if (isRequired)
                        {
                            GUI.Label(new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight),
                                $"{mod.Name} v{mod.Version}", _modStyle!);
                        }
                        else
                        {
                            bool isChecked = _modChecked.ContainsKey(mod.Id) && _modChecked[mod.Id];
                            bool enabled = _state.EnabledGroups.Contains(slug);
                            if (!enabled)
                            {
                                GUI.Label(new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight),
                                    $"{mod.Name} v{mod.Version}", _modStyle!);
                            }
                            else if (inRaid)
                            {
                                GUI.Toggle(new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight),
                                    isChecked, $" {mod.Name} v{mod.Version}");
                            }
                            else
                            {
                                bool newChecked = GUI.Toggle(
                                    new Rect(IndentWidth * 2, y, width - IndentWidth * 2, LineHeight),
                                    isChecked, $" {mod.Name} v{mod.Version}");
                                if (newChecked != isChecked)
                                {
                                    _modChecked[mod.Id] = newChecked;
                                    if (newChecked)
                                        _state.SkippedMods.Remove(mod.Id);
                                    else
                                        _state.SkippedMods.Add(mod.Id);
                                    SelectionEdited();
                                }
                            }
                        }
                        y += LineHeight;
                    }
                }
                y += 4f;
            }
            return y;
        }

        private void DrawSyncButton(float panelX, float top)
        {
            float buttonWidth = 180f;
            float buttonX = panelX + (PanelWidth - buttonWidth) / 2f;
            bool inRaid = _isInRaid();
            bool syncing = _isSyncInProgress();

            if (inRaid) return;

            float y = top + 8f;

            if (syncing)
            {
                GUI.Label(new Rect(buttonX, y, buttonWidth, 32f), "Syncing...", _tabStyle!);
                return;
            }

            if (GUI.Button(new Rect(buttonX, y, buttonWidth, 28f), "Sync Now"))
            {
                _onSyncRequested();
                _modsDirty = false;
            }
            y += 32f;

            if (GUI.Button(new Rect(buttonX, y, buttonWidth, 28f), "Redownload Bundles"))
                _onRedownloadBundles();
            y += 32f;

            if (GUI.Button(new Rect(buttonX, y, buttonWidth, 28f), "Redownload All Mods"))
                _onRedownloadAllMods();
            y += 32f;
            if (_activeTab == Tab.Status)
            {
                if (_startupVerification != null)
                    _startupVerification.Value = GUI.Toggle(new Rect(panelX + Padding, y, PanelWidth - Padding * 2, 28f),
                        _startupVerification.Value, "Verify installed files on startup");
                y += 32f;
                if (_onVerificationRequested != null
                    && GUI.Button(new Rect(panelX + Padding, y, PanelWidth - Padding * 2, 28f), "Verify installed files now"))
                    _onVerificationRequested();
            }
        }

        private float CalculateModListHeight()
        {
            if (_catalog == null) return 0f;
            float height = 0f;
            var installedIds = new HashSet<long>(_state.Mods.Select(m => m.Id));

            foreach (var group in _catalog.Groups)
            {
                var modsInGroup = group.Mods.Where(m => installedIds.Contains(m.Id)).ToList();
                if (modsInGroup.Count == 0) continue;
                height += LineHeight;
                var slug = group.Slug;
                if (!(_groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug]))
                    height += modsInGroup.Count * LineHeight;
                height += 4f;
            }
            return height;
        }

        private float CalculateModsTabHeight()
        {
            if (_catalog == null) return 0f;
            float height = 0f;

            var requiredGroups = _catalog.Groups.Where(g => g.Tier == "required").ToList();
            var optionalGroups = _catalog.Groups.Where(g => g.Tier != "required").ToList();

            if (requiredGroups.Count > 0)
                height += CalculateSectionHeight("__section_required", requiredGroups);
            if (optionalGroups.Count > 0)
                height += CalculateSectionHeight("__section_optional", optionalGroups);

            return height;
        }

        private float CalculateSectionHeight(string sectionKey, List<CatalogGroup> groups)
        {
            float height = LineHeight + 2f; // section header
            if (_groupCollapsed.ContainsKey(sectionKey) && _groupCollapsed[sectionKey])
                return height;

            foreach (var group in groups)
            {
                height += LineHeight;
                var slug = group.Slug;
                if (!(_groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug]))
                    height += group.Mods.Count * LineHeight;
                height += 4f;
            }
            return height;
        }
    }
}
