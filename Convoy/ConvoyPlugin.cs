using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace Convoy
{
    /// <summary>
    /// All plugin logic, platform-neutral. The BepInEx entry points live in ConvoyShell.cs:
    /// SPT 3.x drives this through BaseUnityPlugin's Awake/Update/OnGUI; SPT5 attaches it to
    /// an injected MonoBehaviour component from a BasePlugin.
    /// </summary>
    internal sealed class ConvoyLogic
    {
        private enum PluginState { Idle, Planning, AwaitingConfirmation, Executing, RestartRequired, Complete, Retry }

        private readonly ConfigFile _configFile;
        private ConvoyConfig? _config;
        private SyncEngine? _engine;
        private ConvoyPanel? _panel;
        private PluginState _state = PluginState.Idle;

        public ConvoyLogic(ConfigFile configFile)
        {
            _configFile = configFile;
        }

        // Own log source: a ManualLogSource registers with the log handlers on both BepInEx 5
        // and BepInEx 6, so the logic never touches the per-generation plugin Logger property.
        private readonly ManualLogSource _log = new ManualLogSource("Convoy");

        // Cached IMGUI objects. Under IL2CPP every GUIStyle / delegate is a native interop
        // allocation, so anything drawn every frame must be built once, not per frame.
        private GUI.WindowFunction? _modalFn;
        private GUIStyle? _statusStyle;
        private GUIStyle? _statusShadowStyle;

        // Planning phase (only used for panel-triggered re-plans)
        private SyncProgress? _planProgress;
        private Thread? _planThread;
        private volatile SyncPlan? _pendingPlan;
        private volatile InstalledFileVerification? _pendingVerification;
        private InstalledFileVerification? _verificationReport;
        private bool _verifying;
        private bool _verifiedRepair;
        private bool _startupVerificationPending;

        // Confirmation UI state
        private SyncPlan? _plan;
        private Dictionary<string, bool> _groupCollapsed = new Dictionary<string, bool>();
        private Dictionary<long, bool> _modChecked = new Dictionary<long, bool>();
        private Vector2 _scrollPosition;
        private readonly HashSet<ReplacementConsent> _replacementChecked = new HashSet<ReplacementConsent>();
        private string? _replacementNotice;
        private readonly HashSet<ReplacementConsent> _replacementWithoutBackup = new HashSet<ReplacementConsent>();
        private const string WithoutBackupWarning = "The original will not be retained after a successful sync.";
        private const string SharedBackupNotice = "For shared files, one backup is kept if any selected contributor requests it.";

        // Execution phase
        private SyncProgress? _execProgress;
        private Thread? _execThread;

        // Status display
        private string? _statusText;
        private float _statusExpiry;
        private Color _statusColor;

        // The visual skin, rebuilt when the screen scale changes.
        private ConvoySkin? _skin;

        // Layout metrics in real pixels: design sizes scaled to the current screen.
        private float PanelWidth => _skin!.U(500);
        private float PanelMaxHeight => _skin!.U(600);
        private float LineHeight => _skin!.U(26);
        private float Padding => _skin!.U(16);
        private float IndentWidth => _skin!.U(28);
        private const int ModalId = 0x436F6E76; // unique window ID

        internal void Awake()
        {
            _config = new ConvoyConfig(_configFile);
            _engine = new SyncEngine(_log, _config);
            _panel = new ConvoyPanel(
                _config.PanelKeybind!,
                () => StartPlanning(),
                () => StartRedownload(bundlesOnly: true),
                () => StartRedownload(bundlesOnly: false),
                () => _state == PluginState.Planning || _state == PluginState.Executing,
                () => false, // ponytail: in-raid detection, always allow for now — see spec
                StartVerification,
                StartVerifiedRepair,
                _config.VerifyInstalledFilesOnStartup
            );
            _panel.UpdateState(ConvoyState.Load());

            StartStartupSync();
        }

        private void StartStartupSync()
        {
            _startupVerificationPending = _config!.VerifyInstalledFilesOnStartup.Value;
            StartPlanning();
        }

        private void TryStartStartupVerification()
        {
            if (!_startupVerificationPending) return;
            if (_state == PluginState.RestartRequired || _state == PluginState.Retry)
            {
                _startupVerificationPending = false;
                return;
            }
            if (_state != PluginState.Complete) return;
            _startupVerificationPending = false;
            StartVerification();
        }

        private Action? _retry;
        private string? _retryMessage;

        private void HandlePlanResult(SyncPlan? plan, string? error)
        {
            if (error != null)
            {
                var outcome = new SyncOutcome { Result = SyncResult.Failed, Error = error };
                if (plan != null)
                {
                    outcome.SptVersion = plan.Catalog.SptVersion;
                    outcome.QuartermasterVersion = plan.Catalog.QuartermasterVersion;
                    outcome.ServerUrl = plan.ServerUrl;
                }
                _panel?.UpdateOutcome(outcome);
                ShowStatus("Convoy: sync failed — check BepInEx log", Color.red, 15f);
                _retryMessage = error;
                _state = PluginState.Retry;
            }
            else if (plan == null ||
                     (plan.Installs.Count == 0 && plan.Updates.Count == 0 && plan.Removals.Count == 0))
            {
                var outcome = new SyncOutcome { Result = SyncResult.UpToDate };
                if (plan != null)
                {
                    outcome.SptVersion = plan.Catalog.SptVersion;
                    outcome.QuartermasterVersion = plan.Catalog.QuartermasterVersion;
                    outcome.ServerUrl = plan.ServerUrl;
                    _panel?.UpdateCatalog(plan.Catalog);
                }
                _panel?.UpdateOutcome(outcome);
                _panel?.UpdateState(ConvoyState.Load());
                ShowStatus("Convoy: mods up to date", Color.green, 5f);
                _state = PluginState.Complete;
            }
            else
            {
                _plan = plan;
                _panel?.UpdateCatalog(plan.Catalog);
                _panel?.Close();
                InitConfirmationUI(plan);
                _state = PluginState.AwaitingConfirmation;
            }
        }

        private bool FlushSelection()
        {
            try { _panel?.FlushIfDirty(_engine!); return true; }
            catch (Exception ex) { _retryMessage = ex.Message; _state = PluginState.Retry; return false; }
        }

        private void StartPlanning()
        {
            _retry = StartPlanning;
            if (!FlushSelection()) return;
            var engine = _engine!;
            var progress = new SyncProgress();
            _planProgress = progress;
            _pendingPlan = null;

            _planThread = new Thread(() =>
            {
                try
                {
                    var plan = engine.PlanSync(progress);
                    _pendingPlan = plan;
                    progress.Complete(SyncResult.UpToDate);
                }
                catch (Exception ex)
                {
                    if (progress.CancellationRequested) { progress.Complete(SyncResult.Cancelled, "Sync cancelled"); return; }
                    _log.LogError($"Convoy plan failed: {ex.Message}");
                    _log.LogDebug(ex);
                    engine.SendReport("failed", null, ex.Message);
                    progress.Complete(SyncResult.Failed, ex.Message);
                }
            })
            {
                Name = "ConvoyPlan",
                IsBackground = true
            };
            _planThread.Start();
            _state = PluginState.Planning;
        }

        private void StartVerification()
        {
            if (_state == PluginState.Planning || _state == PluginState.Executing || _state == PluginState.RestartRequired
                || _state == PluginState.AwaitingConfirmation) return;
            _panel?.DeferDraftFlush();
            _panel?.Close();
            _retry = StartVerification;
            _verifying = true;
            _pendingVerification = null;
            var progress = new SyncProgress();
            _planProgress = progress;
            _planThread = new Thread(() =>
            {
                try
                {
                    _pendingVerification = _engine!.VerifyInstalledFiles(progress);
                    progress.Complete(SyncResult.UpToDate);
                }
                catch (OperationCanceledException) { progress.Complete(SyncResult.Cancelled); }
                catch (Exception ex) { progress.Complete(SyncResult.Failed, ex.Message); }
            }) { Name = "ConvoyVerify", IsBackground = true };
            _state = PluginState.Planning;
            _planThread.Start();
        }

        private void FinishVerification()
        {
            var progress = _planProgress!;
            if (progress.Result == SyncResult.UpToDate && !progress.CancellationRequested && _pendingVerification != null)
            {
                _verificationReport = _pendingVerification;
                _panel?.UpdateVerification(_verificationReport);
                _panel?.UpdateCatalog(_verificationReport.Catalog);
                _panel?.OpenStatus();
                _state = PluginState.Complete;
            }
            else if (progress.Result == SyncResult.Cancelled || progress.CancellationRequested)
            {
                _panel?.OpenStatus();
                _state = PluginState.Complete;
            }
            else
            {
                _retryMessage = progress.Error ?? "Verification failed; scan again before repairing";
                _state = PluginState.Retry;
            }
            _verifying = false;
            _pendingVerification = null;
        }

        private void StartVerifiedRepair(IReadOnlyList<string> confirmedPaths)
        {
            if (_verificationReport == null || _state != PluginState.Complete) return;
            var report = _verificationReport;
            var paths = confirmedPaths.ToArray();
            _panel?.DeferDraftFlush();
            _panel?.Close();
            _retry = StartVerification;
            _repairMode = true;
            _verifiedRepair = true;
            var progress = new SyncProgress();
            _execProgress = progress;
            _execThread = new Thread(() =>
            {
                var result = _engine!.ExecuteVerifiedRepair(report, paths, progress);
                progress.Complete(result);
            }) { Name = "ConvoyVerifiedRepair", IsBackground = true };
            _state = PluginState.Executing;
            _execThread.Start();
        }

        internal void Update()
        {
            // Suppress keybind while a modal overlay is showing
            if (_state != PluginState.AwaitingConfirmation && _state != PluginState.RestartRequired
                && _state != PluginState.Planning && _state != PluginState.Executing && _state != PluginState.Retry)
                _panel?.HandleKeybind();
            if (_state == PluginState.Idle || _state == PluginState.Complete)
            {
                try { _panel?.FlushAutomaticSelection(_engine!); }
                catch (Exception ex) { ShowStatus("Convoy: could not save selection — " + ex.Message, Color.red, 5f); }
            }

            switch (_state)
            {
                case PluginState.Planning:
                    if (_planProgress != null && _planProgress.IsComplete)
                    {
                        var error = _planProgress.Error;
                        if (_verifying) FinishVerification();
                        else if (_planProgress.Result == SyncResult.Cancelled || _planProgress.CancellationRequested)
                        {
                            _retryMessage = "Sync cancelled";
                            _state = PluginState.Retry;
                        }
                        else HandlePlanResult(_pendingPlan, error);
                        _planThread = null;
                        _planProgress = null;
                        _pendingPlan = null;
                    }
                    break;

                case PluginState.Executing:
                    if (_execProgress != null && _execProgress.IsComplete)
                    {
                        var outcome = new SyncOutcome
                        {
                            Result = _execProgress.Result ?? SyncResult.UpToDate,
                            Recovery = _execProgress.Snapshot().Recovery,
                            Error = _execProgress.Error
                        };
                        if (_plan != null)
                        {
                            outcome.SptVersion = _plan.Catalog.SptVersion;
                            outcome.QuartermasterVersion = _plan.Catalog.QuartermasterVersion;
                            outcome.ServerUrl = _plan.ServerUrl;
                        }
                        if (_verifiedRepair && outcome.Result != SyncResult.Failed && outcome.Result != SyncResult.Cancelled
                            && outcome.Result != SyncResult.Replan)
                        {
                            _verificationReport = null;
                            _panel?.UpdateVerification(null);
                        }
                        _verifiedRepair = false;
                        _replacementNotice = outcome.Recovery;
                        _panel?.UpdateOutcome(outcome);
                        _panel?.RefreshState(ConvoyState.Load(), preserveDraft: _repairMode == true);

                        _execThread = null;
                        _execProgress = null;
                        _plan = null;

                        switch (outcome.Result)
                        {
                            case SyncResult.Replan:
                                if (OpenFreshChooserAfterReplan(_repairMode)) StartPlanning();
                                else goto case SyncResult.Failed;
                                break;
                            case SyncResult.Cancelled:
                            case SyncResult.Failed:
                                _retryMessage = outcome.Error ?? (outcome.Result == SyncResult.Cancelled ? "Sync cancelled" : "Convoy sync failed");
                                _state = PluginState.Retry;
                                break;
                            case SyncResult.RestartRequired:
                                _state = PluginState.RestartRequired;
                                break;
                            case SyncResult.Applied:
                                ShowStatus("Convoy: mods updated", Color.green, 5f);
                                _state = PluginState.Complete;
                                break;
                            default:
                                ShowStatus("Convoy: mods up to date", Color.green, 5f);
                                _state = PluginState.Complete;
                                break;
                        }
                    }
                    break;
            }
            TryStartStartupVerification();
        }

        private void InitConfirmationUI(SyncPlan plan)
        {
            _groupCollapsed.Clear();
            _modChecked.Clear();
            ResetReplacementChoices(_replacementChecked, _replacementWithoutBackup);
            _scrollPosition = Vector2.zero;

            var slugs = plan.Installs.Concat(plan.Updates)
                .Select(m => m.GroupSlug).Distinct();
            foreach (var slug in slugs)
                _groupCollapsed[slug] = false;
            if (plan.Removals.Count > 0)
                _groupCollapsed["__removals"] = false;

            foreach (var mod in plan.Installs.Concat(plan.Updates).Where(m => !m.IsRequired))
                _modChecked[mod.Id] = true;
        }

        private void OnConfirm()
        {
            var plan = _plan!;
            var confirmedModIds = new List<long>();

            confirmedModIds.AddRange(plan.Installs.Where(m => m.IsRequired).Select(m => m.Id));
            confirmedModIds.AddRange(plan.Updates.Where(m => m.IsRequired).Select(m => m.Id));

            foreach (var kvp in _modChecked)
            {
                if (kvp.Value)
                    confirmedModIds.Add(kvp.Key);
            }

            var skippedModIds = new HashSet<long>(plan.State.SkippedMods);
            foreach (var kvp in _modChecked)
            {
                if (!kvp.Value)
                    skippedModIds.Add(kvp.Key);
            }

            var required = RequiredIds(plan);
            var candidates = plan.Replacements.Where(r => ReplacementSelectedFromRequired(required, _modChecked, r)).ToArray();
            var replacements = BuildReplacementGrants(candidates, _replacementChecked, _replacementWithoutBackup);
            if (replacements == null) return;
            StartExecution(confirmedModIds, skippedModIds, replacements);
        }

        private void OnSkipSync()
        {
            _engine!.SendReport("skipped", null, null);
            ShowStatus("Convoy: sync skipped", Color.yellow, 5f);
            _plan = null;
            _state = PluginState.Complete;
        }

        private void StartExecution(List<long> confirmedModIds, HashSet<long> skippedModIds, IReadOnlyList<ReplacementConsent> replacements)
        {
            _repairMode = null;
            var engine = _engine!;
            var plan = _plan!;
            _retry = StartPlanning;
            var progress = new SyncProgress();
            _execProgress = progress;

            _execThread = new Thread(() =>
            {
                try
                {
                    var result = engine.ExecuteSync(plan, confirmedModIds, skippedModIds, replacements, progress);
                    progress.Complete(result);
                }
                catch (Exception ex)
                {
                    _log.LogError($"Convoy sync failed: {ex.Message}");
                    _log.LogDebug(ex);
                    engine.SendReport("failed", null, ex.Message);
                    progress.Complete(SyncResult.Failed, ex.Message);
                }
            })
            {
                Name = "ConvoyExec",
                IsBackground = true
            };
            _execThread.Start();
            _state = PluginState.Executing;
        }

        private bool? _repairMode;
        internal static bool OpenFreshChooserAfterReplan(bool? repairMode) => !repairMode.HasValue;

        private void StartRedownload(bool bundlesOnly)
        {
            _repairMode = bundlesOnly;
            _retry = () => StartRedownload(bundlesOnly);
            if (bundlesOnly) _panel?.DeferDraftFlush();
            else if (!FlushSelection()) return;
            var engine = _engine!;
            var progress = new SyncProgress();
            _execProgress = progress;

            _execThread = new Thread(() =>
            {
                try
                {
                    progress.SetPhase("Fetching catalog...");
                    var result = engine.ExecuteFreshRepair(bundlesOnly, progress);
                    progress.Complete(result);
                }
                catch (Exception ex)
                {
                    if (progress.CancellationRequested) { progress.Complete(SyncResult.Cancelled, "Sync cancelled"); return; }
                    _log.LogError($"Convoy redownload failed: {ex.Message}");
                    _log.LogDebug(ex);
                    engine.SendReport("failed", null, ex.Message);
                    progress.Complete(SyncResult.Failed, ex.Message);
                }
            })
            {
                Name = bundlesOnly ? "ConvoyBundleDL" : "ConvoyFullDL",
                IsBackground = true
            };
            _execThread.Start();
            _panel?.Close();
            _state = PluginState.Executing;
        }

        private void ShowStatus(string text, Color color, float duration)
        {
            _statusText = text;
            _statusColor = color;
            _statusExpiry = Time.realtimeSinceStartup + duration;
        }

        #region OnGUI

        private ConvoySkin EnsureSkin()
        {
            if (_skin == null || _skin.NeedsRebuild(Screen.width, Screen.height))
            {
                _skin?.Dispose();
                _skin = ConvoySkin.Build(ScreenScale.For(Screen.width, Screen.height));
            }
            return _skin;
        }

        internal void OnGUI()
        {
            var skin = EnsureSkin();
            if (_state == PluginState.RestartRequired ||
                _state == PluginState.AwaitingConfirmation ||
                _state == PluginState.Planning ||
                _state == PluginState.Executing || _state == PluginState.Retry)
            {
                var previousSkin = GUI.skin;
                GUI.skin = skin.GuiSkin;
                try
                {
                    // Cached once: per-frame interop/delegate allocations are wasteful, and under
                    // IL2CPP they are native allocations. Il2CppInterop converts a managed
                    // Action<int>; BepInEx 5 Unity needs the delegate constructed explicitly.
                    if (_modalFn == null)
#if NET10_0_OR_GREATER
                        _modalFn = new Action<int>(DrawModalContent);
#else
                        _modalFn = new GUI.WindowFunction(DrawModalContent);
#endif
                    GUI.ModalWindow(ModalId, new Rect(0, 0, Screen.width, Screen.height),
                        _modalFn, "", skin.Overlay);
                }
                finally
                {
                    GUI.skin = previousSkin;
                }
                return;
            }

            // Draw the keybind panel (handles its own open/closed state)
            _panel?.DrawPanel(skin);

            // Don't draw status overlay on top of the panel
            if (_panel != null && _panel.IsOpen) return;

            if (_statusText != null)
            {
                if (Time.realtimeSinceStartup > _statusExpiry)
                {
                    _statusText = null;
                    return;
                }

                var remaining = _statusExpiry - Time.realtimeSinceStartup;
                var alpha = remaining < 2f ? remaining / 2f : 1f;

                _statusStyle ??= new GUIStyle(GUI.skin.label)
                {
                    fontSize = 18,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.UpperLeft,
                };
                _statusShadowStyle ??= new GUIStyle(_statusStyle);
                _statusStyle.normal.textColor = new Color(_statusColor.r, _statusColor.g, _statusColor.b, alpha);
                _statusShadowStyle.normal.textColor = new Color(0, 0, 0, alpha * 0.8f);

                var rect = new Rect(12, 12, 800, 40);
                GUI.Label(new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height), _statusText, _statusShadowStyle);
                GUI.Label(rect, _statusText, _statusStyle);
            }
        }

        private void DrawModalContent(int windowId)
        {
            switch (_state)
            {
                case PluginState.Planning:
                case PluginState.Executing:
                case PluginState.Retry:
                    DrawSyncProgress();
                    break;
                case PluginState.AwaitingConfirmation:
                    if (_plan != null) DrawConfirmation();
                    break;
                case PluginState.RestartRequired:
                    DrawRestart();
                    break;
            }
        }

        private void DrawSyncProgress()
        {
            var s = _skin!;
            float popupWidth = s.U(400);
            float popupHeight = s.U(168);
            float popupX = (Screen.width - popupWidth) / 2f;
            float popupY = (Screen.height - popupHeight) / 2f;
            DrawModalPanel(s, popupX, popupY, popupWidth, popupHeight);
            GUI.Label(new Rect(popupX + Padding, popupY + s.U(10), popupWidth - Padding * 2, s.U(28)), "Convoy", s.Title);

            var progress = _state == PluginState.Planning ? _planProgress : _execProgress;
            var progressText = _state == PluginState.Retry ? _retryMessage : progress != null ? FormatProgress(progress) : "Syncing...";
            GUI.Label(new Rect(popupX + Padding, popupY + s.U(44), popupWidth - Padding * 2, s.U(44)),
                progressText, s.ModalText);

            if (_state != PluginState.Retry && progress?.Snapshot() is { } view && view.Planned > 0)
                s.ProgressBar(new Rect(popupX + Padding, popupY + s.U(96), popupWidth - Padding * 2, s.U(10)),
                    (float)((view.Received + view.Reused) / (double)view.Planned));

            float buttonY = popupY + popupHeight - s.U(44);
            if (_state == PluginState.Retry)
            {
                if (GUI.Button(new Rect(popupX + s.U(90), buttonY, s.U(100), s.U(32)), "Retry", s.Button)) _retry?.Invoke();
                if (GUI.Button(new Rect(popupX + s.U(210), buttonY, s.U(100), s.U(32)), "Close", s.Ghost)) _state = PluginState.Complete;
            }
            else if (progress?.Snapshot().CanCancel == true && GUI.Button(new Rect(popupX + s.U(150), buttonY, s.U(100), s.U(32)), "Cancel", s.Ghost))
                progress.TryCancel();
        }

        // Shared modal chrome: a rounded window with a soft drop shadow behind it.
        private void DrawModalPanel(ConvoySkin s, float x, float y, float width, float height)
        {
            float shadow = s.U(24);
            GUI.Box(new Rect(x - shadow, y - shadow, width + shadow * 2, height + shadow * 2), "", s.Shadow);
            GUI.Box(new Rect(x, y, width, height), "", s.Window);
        }

        private void DrawConfirmation()
        {
            var plan = _plan!;
            var s = _skin!;

            float innerWidth = PanelWidth - Padding * 2 - s.U(20);
            var required = RequiredIds(plan);
            var label = s.LabelWrap;
            var textWidth = innerWidth - IndentWidth;
            var warningHeight = label.CalcHeight(new GUIContent(WithoutBackupWarning), textWidth);
            var sharedHeight = label.CalcHeight(new GUIContent(SharedBackupNotice), textWidth);
            var pathHeights = plan.Replacements.Select(r => label.CalcHeight(new GUIContent(ReplacementPathLabel(r)), textWidth)).ToArray();
            float contentHeight = CalculateContentHeight(plan, pathHeights, warningHeight, sharedHeight);
            float titleHeight = s.U(44);
            float buttonHeight = s.U(48);
            float panelHeight = Math.Min(contentHeight + titleHeight + buttonHeight + Padding * 2, PanelMaxHeight);
            float panelX = (Screen.width - PanelWidth) / 2f;
            float panelY = (Screen.height - panelHeight) / 2f;

            DrawModalPanel(s, panelX, panelY, PanelWidth, panelHeight);
            GUI.Label(new Rect(panelX + Padding, panelY + s.U(10), PanelWidth - Padding * 2, s.U(28)), "Convoy Sync", s.Title);

            float scrollTop = panelY + Padding + titleHeight;
            float scrollHeight = panelHeight - titleHeight - buttonHeight - Padding * 2;
            var scrollViewRect = new Rect(panelX + Padding, scrollTop, PanelWidth - Padding * 2, scrollHeight);
            var scrollContentRect = new Rect(0, 0, innerWidth, contentHeight);
            _scrollPosition = GUI.BeginScrollView(scrollViewRect, _scrollPosition, scrollContentRect);

            float y = 0;

            var allMods = plan.Installs.Concat(plan.Updates);
            var groupedMods = allMods
                .GroupBy(m => m.GroupSlug)
                .OrderBy(g => g.First().IsRequired ? 0 : 1)
                .ThenBy(g => g.First().GroupName);

            foreach (var group in groupedMods)
            {
                var first = group.First();
                var tierLabel = first.IsRequired ? "(required)" : "(optional)";
                var slug = first.GroupSlug;
                bool collapsed = _groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug];
                var arrow = collapsed ? "▸" : "▾";

                if (GUI.Button(new Rect(0, y, innerWidth, LineHeight),
                    $"{arrow}  {first.GroupName}  {tierLabel}", s.GroupHeader))
                {
                    _groupCollapsed[slug] = !collapsed;
                }
                y += LineHeight;

                if (!collapsed)
                {
                    foreach (var mod in group)
                    {
                        var action = mod.OldVersion != null
                            ? $"(update from {mod.OldVersion})"
                            : "(new)";

                        if (first.IsRequired)
                        {
                            GUI.Label(new Rect(IndentWidth, y, innerWidth - IndentWidth, LineHeight),
                                $"{mod.Name} {mod.Version}  {action}", s.Label);
                        }
                        else
                        {
                            bool isChecked = _modChecked.ContainsKey(mod.Id) && _modChecked[mod.Id];
                            if (s.ToggleRow(new Rect(0, y, innerWidth, LineHeight), isChecked,
                                $"{mod.Name} {mod.Version}  {action}", indent: IndentWidth))
                                _modChecked[mod.Id] = !isChecked;
                        }
                        y += LineHeight;
                    }
                }
                y += 4f;
            }

            if (plan.Removals.Count > 0)
            {
                bool collapsed = _groupCollapsed.ContainsKey("__removals") && _groupCollapsed["__removals"];
                var arrow = collapsed ? "▸" : "▾";

                if (GUI.Button(new Rect(0, y, innerWidth, LineHeight),
                    $"{arrow}  Removing", s.GroupHeader))
                {
                    _groupCollapsed["__removals"] = !collapsed;
                }
                y += LineHeight;

                if (!collapsed)
                {
                    foreach (var mod in plan.Removals)
                    {
                        GUI.Label(new Rect(IndentWidth, y, innerWidth - IndentWidth, LineHeight),
                            $"{mod.Name} {mod.Version}", s.Label);
                        y += LineHeight;
                    }
                }
            }

            for (var i = 0; i < plan.Replacements.Count; i++)
                y = DrawReplacement(plan.Replacements[i], y, innerWidth, label, pathHeights[i], warningHeight, sharedHeight, required);
            GUI.EndScrollView();

            float buttonY = panelY + panelHeight - buttonHeight;
            float buttonWidth = 120f;
            float buttonSpacing = 20f;
            float buttonsWidth = buttonWidth * 2 + buttonSpacing;
            float buttonStartX = panelX + (PanelWidth - buttonsWidth) / 2f;

            var confirmEnabled = GUI.enabled;
            GUI.enabled = confirmEnabled && !plan.Replacements.Any(r => ReplacementSelectedFromRequired(required, _modChecked, r) && !_replacementChecked.Contains(r));
            if (GUI.Button(new Rect(buttonStartX, buttonY, buttonWidth, 32f), "Confirm", s.ButtonAccent))
                OnConfirm();
            GUI.enabled = confirmEnabled;

            if (GUI.Button(new Rect(buttonStartX + buttonWidth + buttonSpacing, buttonY, buttonWidth, 32f), "Skip Sync", s.Ghost))
                OnSkipSync();
        }

        private void DrawRestart()
        {
            var s = _skin!;
            float popupWidth = s.U(400);
            float popupHeight = _replacementNotice == null ? s.U(160) : s.U(200);
            float popupX = (Screen.width - popupWidth) / 2f;
            float popupY = (Screen.height - popupHeight) / 2f;

            DrawModalPanel(s, popupX, popupY, popupWidth, popupHeight);

            GUI.Label(new Rect(popupX + Padding, popupY + s.U(10), popupWidth - Padding * 2, s.U(28)),
                "Restart Required", s.Title);
            GUI.Label(new Rect(popupX + Padding, popupY + s.U(44), popupWidth - Padding * 2, s.U(50)),
                "Mods have been updated. Restart the game for changes to take effect.", s.ModalText);

            if (_replacementNotice != null && GUI.Button(new Rect(popupX + Padding, popupY + s.U(100), popupWidth - 2 * Padding, s.U(30)), "Copy original file backup paths", s.Ghost))
                GUIUtility.systemCopyBuffer = _replacementNotice;

            float btnWidth = s.U(130);
            float btnSpacing = s.U(20);
            float btnY = popupY + popupHeight - s.U(44);
            float btnStartX = popupX + (popupWidth - btnWidth * 2 - btnSpacing) / 2f;

            if (GUI.Button(new Rect(btnStartX, btnY, btnWidth, s.U(32)), "Restart Now", s.ButtonAccent))
                Application.Quit();

            if (GUI.Button(new Rect(btnStartX + btnWidth + btnSpacing, btnY, btnWidth, s.U(32)), "Continue Anyway", s.Ghost))
            {
                ShowStatus("Convoy: mods updated — restart required", Color.yellow, 20f);
                _state = PluginState.Complete;
            }
        }

        private static HashSet<long> RequiredIds(SyncPlan plan) => new HashSet<long>(
            plan.Installs.Concat(plan.Updates).Where(m => m.IsRequired).Select(m => m.Id));

        internal static bool ReplacementSelectedFromRequired(ISet<long> required, IReadOnlyDictionary<long, bool> selectedMods, ReplacementConsent replacement) =>
            required.Contains(replacement.ModId) || (selectedMods.TryGetValue(replacement.ModId, out var selected) && selected);

        internal static ReplacementConsent[]? BuildReplacementGrants(IReadOnlyList<ReplacementConsent> candidates,
            HashSet<ReplacementConsent> approved, HashSet<ReplacementConsent> withoutBackup)
        {
            if (candidates.Any(r => !approved.Contains(r))) return null;
            return candidates.Select(r => new ReplacementConsent(r.Origin, r.Generation, r.ModId,
                r.Path, r.PriorXxh3_128, r.NextXxh3_128, !withoutBackup.Contains(r))).ToArray();
        }

        internal static void ResetReplacementChoices(HashSet<ReplacementConsent> approved, HashSet<ReplacementConsent> withoutBackup)
        {
            approved.Clear();
            withoutBackup.Clear();
        }

        private static string ReplacementPathLabel(ReplacementConsent replacement) => $"{replacement.Path} (mod {replacement.ModId})";

        private float DrawReplacement(ReplacementConsent replacement, float y, float width, GUIStyle label,
            float pathHeight, float warningHeight, float sharedHeight, ISet<long> required)
        {
            var textWidth = width - IndentWidth;
            var active = ReplacementSelectedFromRequired(required, _modChecked, replacement);
            var s = _skin!;
            var pathText = ReplacementPathLabel(replacement);
            GUI.Label(new Rect(IndentWidth, y, textWidth, pathHeight), pathText, label);
            y += pathHeight;
            // Inactive conflicts keep their controls visible but disabled, as before the skin
            // rewrite. Approval enforcement stays independent of rendering: an inactive conflict
            // is never approved, even if it was approved while active.
            bool wasApproved = _replacementChecked.Contains(replacement);
            if (s.ToggleRow(new Rect(0, y, width, LineHeight), wasApproved, "Overwrite this local file", enabled: active))
            {
                if (wasApproved) _replacementChecked.Remove(replacement);
                else _replacementChecked.Add(replacement);
            }
            else if (!active) _replacementChecked.Remove(replacement);
            y += LineHeight;
            bool keepBackup = !_replacementWithoutBackup.Contains(replacement);
            if (s.ToggleRow(new Rect(0, y, width, LineHeight), keepBackup, "Keep a backup of the original", enabled: active))
            {
                if (keepBackup) _replacementWithoutBackup.Add(replacement);
                else _replacementWithoutBackup.Remove(replacement);
                keepBackup = !keepBackup;
            }
            y += LineHeight;
            if (!keepBackup) GUI.Label(new Rect(IndentWidth, y, textWidth, warningHeight), WithoutBackupWarning, label);
            y += warningHeight;
            GUI.Label(new Rect(IndentWidth, y, textWidth, sharedHeight), SharedBackupNotice, label);
            return y + sharedHeight + 8f;
        }

        private float CalculateContentHeight(SyncPlan plan, float[] pathHeights, float warningHeight, float sharedHeight)
        {
            float height = 0;
            var allMods = plan.Installs.Concat(plan.Updates);
            foreach (var group in allMods.GroupBy(m => m.GroupSlug))
            {
                height += LineHeight;
                var slug = group.First().GroupSlug;
                if (!(_groupCollapsed.ContainsKey(slug) && _groupCollapsed[slug]))
                    height += group.Count() * LineHeight;
                height += 4f;
            }
            if (plan.Removals.Count > 0)
            {
                height += LineHeight;
                if (!(_groupCollapsed.ContainsKey("__removals") && _groupCollapsed["__removals"]))
                    height += plan.Removals.Count * LineHeight;
            }
            foreach (var pathHeight in pathHeights)
                height += pathHeight + 2 * LineHeight + warningHeight + sharedHeight + 8f;
            return height;
        }

        #endregion

        private static string FormatProgress(SyncProgress progress)
        {
            var view = progress.Snapshot();
            if (view.Planned > 0)
                return $"{view.Phase}: {FormatBytes(view.Received + view.Reused)} / {FormatBytes(view.Planned)}"
                    + $" ({FormatBytes(view.Reused)} reused, {FormatBytes(view.BytesPerSecond)}/s)";
            return view.Expected > 0 ? $"{view.Phase}: {view.Scanned}/{view.Expected}" : view.Phase;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }
}
