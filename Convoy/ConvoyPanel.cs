using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;
#if NET10_0_OR_GREATER
using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;
#endif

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

        // The visual skin, supplied by the plugin on every draw; styles are rebuilt by the
        // plugin when the screen scale changes.
        private ConvoySkin _s = null!;

        // Layout metrics in real pixels: design sizes scaled to the current screen.
        private float PanelWidth => _s.U(500);
        private float PanelMaxHeight => _s.U(600);
        private float LineHeight => _s.U(26);
        private float Padding => _s.U(16);
        private float IndentWidth => _s.U(28);
        private float TabHeight => _s.U(32);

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

        public void DrawPanel(ConvoySkin skin)
        {
            if (!_open) return;
            _s = skin;

            // Swap in the skin so scroll views and any stock control pick it up, restore after.
            var previousSkin = GUI.skin;
            GUI.skin = skin.GuiSkin;
            try
            {
                DrawPanelBody(skin);
            }
            finally
            {
                GUI.skin = previousSkin;
            }
        }

        private void DrawPanelBody(ConvoySkin s)
        {
            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), s.OverlayTex);

            float panelWidth = PanelWidth;
            float panelHeight = Mathf.Min(PanelMaxHeight, Screen.height - s.U(48));
            float panelX = (Screen.width - panelWidth) / 2f;
            float panelY = (Screen.height - panelHeight) / 2f;
            var panelRect = new Rect(panelX, panelY, panelWidth, panelHeight);

            float shadow = s.U(24);
            GUI.Box(new Rect(panelX - shadow, panelY - shadow, panelWidth + shadow * 2, panelHeight + shadow * 2), "", s.Shadow);
            GUI.Box(panelRect, "", s.Window);

            // Title bar: wordmark left, version beside it, close on the right.
            float titleY = panelY + s.U(12);
            GUI.Label(new Rect(panelX + s.U(16), titleY, panelWidth - s.U(120), s.U(28)), "Convoy", s.Title);
            float titleW = s.Title.CalcSize(new GUIContent("Convoy")).x;
            GUI.Label(new Rect(panelX + s.U(26) + titleW, titleY + s.U(5), s.U(160), s.U(20)),
                VersionInfo.Version, s.VersionText);
            if (GUI.Button(new Rect(panelX + panelWidth - s.U(44), titleY, s.U(28), s.U(28)), "×", s.CloseButton))
                _open = false;

            // Segmented tab bar.
            float innerWidth = panelWidth - Padding * 2;
            float tabY = panelY + s.U(50);
            GUI.Box(new Rect(panelX + Padding, tabY, innerWidth, TabHeight + s.U(6)), "", s.TabBar);
            float tabW = (innerWidth - s.U(6)) / 2f;
            float tabX = panelX + Padding + s.U(3);
            if (GUI.Button(new Rect(tabX, tabY + s.U(3), tabW, TabHeight), "Status",
                _activeTab == Tab.Status ? s.TabActive : s.Tab))
                _activeTab = Tab.Status;
            if (GUI.Button(new Rect(tabX + tabW, tabY + s.U(3), tabW, TabHeight), "Mods",
                _activeTab == Tab.Mods ? s.TabActive : s.Tab))
                _activeTab = Tab.Mods;

            float contentTop = tabY + TabHeight + s.U(14);
            float buttonAreaHeight = _activeTab == Tab.Status ? s.U(152) : s.U(84);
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

        private GUIStyle StatusBadgeStyle(SyncResult? result)
        {
            switch (result)
            {
                case SyncResult.Applied:
                case SyncResult.UpToDate: return _s.BadgeGreen;
                case SyncResult.RestartRequired: return _s.BadgeYellow;
                case SyncResult.Failed: return _s.BadgeRed;
                default: return _s.BadgeNeutral;
            }
        }

        internal static string? RecoveryToCopy(string? recovery) => string.IsNullOrEmpty(recovery) ? null : recovery;

        private void DrawStatusTab(float panelX, float top, float height)
        {
            var s = _s;
            float innerWidth = PanelWidth - Padding * 2;
            float contentW = innerWidth - s.U(20);
            float y = 0f;

            // Header info lines: (label, value, style). The Last Sync row is a badge, drawn separately.
            var lines = new List<(string label, string value, GUIStyle style)>();

            lines.Add(("Convoy", VersionInfo.Version, s.Value));
            if (_outcome?.QuartermasterVersion != null)
                lines.Add(("Quartermaster", _outcome.QuartermasterVersion, s.Value));
            if (_outcome?.SptVersion != null)
                lines.Add(("SPT", _outcome.SptVersion, s.Value));
            if (_outcome?.ServerUrl != null)
                lines.Add(("Server", _outcome.ServerUrl, s.Value));

            string? statusText = null;
            if (_outcome != null)
            {
                statusText = _outcome.Result switch
                {
                    SyncResult.UpToDate => "Up to date",
                    SyncResult.Applied => "Updated",
                    SyncResult.RestartRequired => "Updated — restart required",
                    SyncResult.Failed => "Failed",
                    _ => "Unknown"
                };
                if (_outcome.Recovery != null)
                    lines.Add(("Recovery", _outcome.Recovery, s.Value));
                if (_outcome.Result == SyncResult.Failed && !string.IsNullOrEmpty(_outcome.Error))
                    lines.Add(("Error", _outcome.Error!, s.RedText));
            }

            var recoveryToCopy = RecoveryToCopy(_outcome?.Recovery);
            float copyHeight = recoveryToCopy == null ? 0f : s.U(30);
            int infoRows = lines.Count + (statusText == null ? 0 : 1);
            float headerHeight = infoRows * LineHeight + copyHeight + s.U(16);
            float modListHeight = CalculateModListHeight();
            float verificationHeight = CalculateVerificationHeight();
            float totalContent = headerHeight + s.U(10) + verificationHeight + modListHeight;

            var scrollRect = new Rect(panelX + Padding, top, innerWidth, height);
            var contentRect = new Rect(0, 0, contentW, totalContent);
            _statusScroll = GUI.BeginScrollView(scrollRect, _statusScroll, contentRect);

            // Info card: label/value rows, the sync status as a coloured badge.
            GUI.Box(new Rect(0, y, contentW, headerHeight), "", s.Card);
            float rx = s.U(12);
            float rw = contentW - s.U(24);
            float labelW = s.U(120);
            float ry = y + s.U(6);
            foreach (var (label, value, style) in lines)
            {
                GUI.Label(new Rect(rx, ry, labelW, LineHeight), label, s.Muted);
                GUI.Label(new Rect(rx + labelW, ry, rw - labelW, LineHeight), value, style);
                ry += LineHeight;
            }
            if (statusText != null)
            {
                var badge = StatusBadgeStyle(_outcome!.Result);
                GUI.Label(new Rect(rx, ry, labelW, LineHeight), "Last Sync", s.Muted);
                float badgeWidth = badge.CalcSize(new GUIContent(statusText)).x;
                GUI.Label(new Rect(rx + labelW, ry + (LineHeight - s.U(20)) / 2f, badgeWidth, s.U(20)),
                    statusText, badge);
                ry += LineHeight;
            }
            if (recoveryToCopy != null)
            {
                if (GUI.Button(new Rect(rx, ry, rw, s.U(26)), "Copy original file backup paths", s.Ghost))
                    GUIUtility.systemCopyBuffer = recoveryToCopy;
            }
            y += headerHeight + s.U(10);

            y = DrawVerification(y, contentW);

            // Installed mods, one card per group.
            DrawModList(y, contentW, readOnly: true);

            GUI.EndScrollView();
        }

        private float CalculateVerificationHeight()
        {
            if (_verification == null) return 0f;
            int rows = 1 + (_verification.RevisionChangedModIds.Count > 0 ? 1 : 0)
                + _verification.Issues.Count * 2;
            if (VerificationEditable() && _repairSelected.Count > 0)
                rows += _confirmVerificationRepair ? 2 : 1;
            return rows * LineHeight + _s.U(12) + _s.U(10);
        }

        private bool VerificationEditable() => !_isInRaid() && !_isSyncInProgress();

        // ToggleRow reports the click, not the resulting checkbox state: membership must flip
        // only on the clicked frame, or the frames between clicks would clear the selection.
        internal static void ToggleRepairSelection(HashSet<string> selected, string path, bool clicked)
        {
            if (!clicked) return;
            if (!selected.Remove(path)) selected.Add(path);
        }

        private float DrawVerification(float y, float width)
        {
            if (_verification == null) return y;
            var s = _s;
            var editable = VerificationEditable();
            float cardHeight = CalculateVerificationHeight() - s.U(10);

            GUI.Box(new Rect(0, y, width, cardHeight), "", s.Card);
            float rx = s.U(12);
            float rw = width - s.U(24);
            float ry = y + s.U(4);

            GUI.Label(new Rect(rx, ry, rw, LineHeight), _verification.Issues.Count == 0
                ? "Last verification: tracked files match installed revision"
                : $"Last verification: {_verification.Issues.Count} file issue(s)", s.GroupHeader);
            ry += LineHeight;
            if (_verification.RevisionChangedModIds.Count > 0)
            {
                GUI.Label(new Rect(rx, ry, rw, LineHeight), "Published revisions changed — use Sync Now", s.YellowText);
                ry += LineHeight;
            }
            foreach (var issue in _verification.Issues)
            {
                var selected = _repairSelected.Contains(issue.Path);
                if (editable && issue.CanRepair && !_confirmVerificationRepair)
                    ToggleRepairSelection(_repairSelected, issue.Path,
                        s.ToggleRow(new Rect(rx, ry, rw, LineHeight), selected, issue.Path, textStyle: s.Value));
                else s.ToggleRow(new Rect(rx, ry, rw, LineHeight), selected, issue.Path, enabled: false, textStyle: s.Value);
                ry += LineHeight;
                GUI.Label(new Rect(rx + s.U(26), ry, rw - s.U(26), LineHeight),
                    issue.Kind + " — " + (issue.BlockReason ?? "Owned file; repair available"), s.Muted);
                ry += LineHeight;
            }
            if (editable && _repairSelected.Count > 0)
            {
                if (!_confirmVerificationRepair)
                {
                    if (GUI.Button(new Rect(rx, ry, rw, s.U(26)), "Repair selected files…", s.Button))
                        _confirmVerificationRepair = true;
                }
                else
                {
                    GUI.Label(new Rect(rx, ry, rw, LineHeight), "Replace selected owned files with catalog bytes?", s.YellowText);
                    ry += LineHeight;
                    float half = (rw - s.U(8)) / 2f;
                    if (GUI.Button(new Rect(rx, ry, half, s.U(26)), "Confirm repair", s.ButtonDanger))
                    {
                        _confirmVerificationRepair = false;
                        _onVerifiedRepair?.Invoke(_repairSelected.ToArray());
                    }
                    if (GUI.Button(new Rect(rx + half + s.U(8), ry, half, s.U(26)), "Cancel", s.Ghost))
                        _confirmVerificationRepair = false;
                }
            }
            return y + cardHeight + s.U(10);
        }

        private void DrawModsTab(float panelX, float top, float height)
        {
            var s = _s;
            float innerWidth = PanelWidth - Padding * 2;
            bool inRaid = _isInRaid();

            if (inRaid)
            {
                GUI.Label(new Rect(panelX + Padding, top, innerWidth, LineHeight),
                    "(read-only in raid)", s.Muted);
                top += LineHeight;
                height -= LineHeight;
            }

            if (_modsDirty)
            {
                GUI.Label(new Rect(panelX + Padding, top, innerWidth, LineHeight),
                    "Changes pending — sync to apply", s.YellowText);
                top += LineHeight;
                height -= LineHeight;
            }

            float contentHeight = CalculateModsTabHeight();
            var scrollRect = new Rect(panelX + Padding, top, innerWidth, height);
            var contentRect = new Rect(0, 0, innerWidth - s.U(20), contentHeight);
            _modsScroll = GUI.BeginScrollView(scrollRect, _modsScroll, contentRect);

            DrawModsTabContent(innerWidth - s.U(20), inRaid);

            GUI.EndScrollView();
        }

        private void DrawModList(float startY, float width, bool readOnly)
        {
            if (_catalog == null) return;
            var s = _s;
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

                float cardHeight = GroupCardHeight(modsInGroup.Count, collapsed);
                GUI.Box(new Rect(0, y, width, cardHeight), "", s.Card);

                if (GUI.Button(new Rect(s.U(8), y + s.U(4), width - s.U(16), LineHeight),
                    $"{arrow}  {group.Name}  {tierLabel} — {modsInGroup.Count} mods", s.GroupHeader))
                    _groupCollapsed[slug] = !collapsed;

                if (!collapsed)
                {
                    float ry = y + s.U(4) + LineHeight;
                    foreach (var mod in modsInGroup)
                    {
                        var fileCount = installedVersions.TryGetValue(mod.Id, out var ms) ? ms.Files.Count : 0;
                        GUI.Label(new Rect(s.U(30), ry, width - s.U(42), LineHeight),
                            $"{mod.Name} v{mod.Version} — {fileCount} files", s.Label);
                        ry += LineHeight;
                    }
                }
                y += cardHeight + s.U(6);
            }
        }

        private void DrawModsTabContent(float width, bool inRaid)
        {
            if (_catalog == null) return;
            float y = 0f;

            var requiredGroups = _catalog.Groups.Where(g => g.Tier == "required").OrderBy(g => g.Name).ToList();
            var optionalGroups = _catalog.Groups.Where(g => g.Tier != "required").OrderBy(g => g.Name).ToList();

            if (requiredGroups.Count > 0)
                y = DrawModsSection(y, width, "__section_required", "REQUIRED", requiredGroups, inRaid);

            if (optionalGroups.Count > 0)
                y = DrawModsSection(y, width, "__section_optional", "OPTIONAL", optionalGroups, inRaid);
        }

        private float DrawModsSection(float y, float width, string sectionKey, string sectionLabel, List<CatalogGroup> groups, bool inRaid)
        {
            var s = _s;
            bool sectionCollapsed = _groupCollapsed.ContainsKey(sectionKey) && _groupCollapsed[sectionKey];
            var sectionArrow = sectionCollapsed ? "▸" : "▾";
            if (GUI.Button(new Rect(0, y, width, s.U(22)), $"{sectionArrow}  {sectionLabel}", s.SectionHeader))
                _groupCollapsed[sectionKey] = !sectionCollapsed;
            y += s.U(26);
            if (sectionCollapsed) return y;

            foreach (var group in groups)
            {
                bool isRequired = group.Tier == "required";
                var slug = group.Slug;
                bool collapsed = _groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug];
                var arrow = collapsed ? "▸" : "▾";

                float cardHeight = GroupCardHeight(group.Mods.Count, collapsed);
                GUI.Box(new Rect(0, y, width, cardHeight), "", s.Card);

                if (GUI.Button(new Rect(s.U(6), y + s.U(4), s.U(24), LineHeight), arrow, s.Icon))
                    _groupCollapsed[slug] = !collapsed;

                if (isRequired)
                {
                    GUI.Label(new Rect(s.U(32), y + s.U(4), width - s.U(44), LineHeight),
                        group.Name, s.GroupHeader);
                }
                else
                {
                    bool groupEnabled = _state.EnabledGroups.Contains(slug);
                    if (s.ToggleRow(new Rect(s.U(6), y + s.U(4), width - s.U(12), LineHeight),
                        groupEnabled, group.Name, enabled: !inRaid, textStyle: s.GroupHeader, indent: s.U(20)))
                    {
                        if (groupEnabled) _state.EnabledGroups.Remove(slug);
                        else _state.EnabledGroups.Add(slug);
                        RebuildModChecks();
                        SelectionEdited();
                    }
                }

                if (!collapsed)
                {
                    float ry = y + s.U(4) + LineHeight;
                    bool groupEnabled = _state.EnabledGroups.Contains(slug);
                    foreach (var mod in group.Mods)
                    {
                        if (isRequired || !groupEnabled)
                        {
                            GUI.Label(new Rect(s.U(46), ry, width - s.U(58), LineHeight),
                                $"{mod.Name} v{mod.Version}", isRequired ? s.Label : s.Muted);
                        }
                        else
                        {
                            bool isChecked = _modChecked.ContainsKey(mod.Id) && _modChecked[mod.Id];
                            if (s.ToggleRow(new Rect(s.U(6), ry, width - s.U(12), LineHeight),
                                isChecked, $"{mod.Name} v{mod.Version}", enabled: !inRaid, indent: s.U(34)))
                            {
                                if (isChecked) _state.SkippedMods.Add(mod.Id);
                                else _state.SkippedMods.Remove(mod.Id);
                                _modChecked[mod.Id] = !isChecked;
                                SelectionEdited();
                            }
                        }
                        ry += LineHeight;
                    }
                }
                y += cardHeight + s.U(6);
            }
            return y;
        }

        private void DrawSyncButton(float panelX, float top)
        {
            var s = _s;
            bool inRaid = _isInRaid();
            bool syncing = _isSyncInProgress();

            if (inRaid) return;

            float y = top + s.U(6);

            if (syncing)
            {
                GUI.Label(new Rect(panelX, y, PanelWidth, s.U(30)), "Syncing...", s.Tab);
                return;
            }

            float buttonWidth = s.U(220);
            float buttonX = panelX + (PanelWidth - buttonWidth) / 2f;

            if (GUI.Button(new Rect(buttonX, y, buttonWidth, s.U(36)), "Sync Now", s.ButtonAccent))
            {
                _onSyncRequested();
                _modsDirty = false;
            }
            y += s.U(44);

            float half = (PanelWidth - Padding * 2 - s.U(8)) / 2f;
            if (GUI.Button(new Rect(panelX + Padding, y, half, s.U(30)), "Redownload Bundles", s.Ghost))
                _onRedownloadBundles();
            if (GUI.Button(new Rect(panelX + Padding + half + s.U(8), y, half, s.U(30)), "Redownload All Mods", s.Ghost))
                _onRedownloadAllMods();
            y += s.U(38);

            if (_activeTab == Tab.Status)
            {
                if (_startupVerification != null && s.ToggleRow(
                    new Rect(panelX + Padding, y, PanelWidth - Padding * 2, s.U(26)),
                    _startupVerification.Value, "Verify installed files on startup"))
                    _startupVerification.Value = !_startupVerification.Value;
                y += s.U(30);
                if (_onVerificationRequested != null
                    && GUI.Button(new Rect(panelX + Padding, y, PanelWidth - Padding * 2, s.U(30)),
                        "Verify installed files now", s.Ghost))
                    _onVerificationRequested();
            }
        }

        // A group card: header row, optional mod rows, and the padding around them.
        private float GroupCardHeight(int modCount, bool collapsed)
        {
            var s = _s;
            float height = s.U(8) + LineHeight + s.U(8);
            if (!collapsed) height += modCount * LineHeight + s.U(4);
            return height;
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
                bool collapsed = _groupCollapsed.ContainsKey(group.Slug) && _groupCollapsed[group.Slug];
                height += GroupCardHeight(modsInGroup.Count, collapsed) + _s.U(6);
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
            float height = _s.U(26);
            if (_groupCollapsed.ContainsKey(sectionKey) && _groupCollapsed[sectionKey])
                return height;
            foreach (var group in groups)
            {
                bool collapsed = _groupCollapsed.ContainsKey(group.Slug) && _groupCollapsed[group.Slug];
                height += GroupCardHeight(group.Mods.Count, collapsed) + _s.U(6);
            }
            return height;
        }
    }
}
