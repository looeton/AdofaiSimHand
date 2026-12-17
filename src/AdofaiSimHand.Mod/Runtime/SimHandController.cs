using System;
using System.Collections.Generic;
using System.IO;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Export;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using AdofaiSimHand.Core.Runtime;
using AdofaiSimHand.Mod.Adapters;
using AdofaiSimHand.Mod.Game;
using AdofaiSimHand.Mod.Input;
using AdofaiSimHand.Mod.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AdofaiSimHand.Mod.Runtime
{
    /// <summary>
    /// Central Unity runtime orchestrator bridging ADOFAI gameplay lifecycle with AdofaiSimHand.Core.
    /// </summary>
    public sealed class SimHandController : MonoBehaviour
    {
        public static SimHandController Instance { get; private set; }

        private readonly Human16KPlanner _planner = new Human16KPlanner();
        private readonly PlaybackSchedulerCore _scheduler = new PlaybackSchedulerCore();
        private readonly LiveCoachMatcher _coachMatcher = new LiveCoachMatcher();
        private readonly SafeMappedSendInputDriver _sendInputDriver = new SafeMappedSendInputDriver();

        private TeachingHudOverlay _hud;
        private JipperResourcePackAdapter _jrpAdapter;
        private StandaloneKeyViewerAdapter _standaloneKvAdapter;

        private LiveChartContext _currentContext;
        private Key16Layout _activeLayout;
        private FingeringPlan _currentPlan;
        private List<TileOverrideRule> _currentChartOverrides = new List<TileOverrideRule>();
        private scrController _trackedController;
        private string _activeWarning;
        private bool _isPlayingLevel;
        private bool _wasPaused;
        private bool _wasInsideHoldCheckpoint;
        private bool _blockAutoReenterUntilStateLeavesPlayerControl;
        private bool _loggedInfeasibleBlockThisRun;
        private int _lastAutoStepFrame = -1;
        private double _lastRawProjectedClock = double.NaN;
        private double _lastStepClock = double.NaN;
        private readonly List<PendingHoldRelease> _pendingMandatoryHoldReleases = new List<PendingHoldRelease>(8);
        private readonly List<string> _runTimingHeader = new List<string>(24);
        private readonly Queue<string> _runTimingTail = new Queue<string>(256);
        private int _runTimingTotalEvents;
        private const int MaxTailTimingEvents = 240;

        private void AppendTimingEvent(string line)
        {
            _runTimingTotalEvents++;
            if (_runTimingTail.Count >= MaxTailTimingEvents)
                _runTimingTail.Dequeue();
            _runTimingTail.Enqueue(line);
        }

        private struct PendingHoldRelease
        {
            public VirtualKeyCode PhysicalKey;
            public double TargetTime1xSec;
            public double PlannedTimeSec;
            public int SlotIndex;
            public int TileIndex;
            public string KeyLabel;
        }

        private static int GetCurrentStandingSeq(scrController ctrl)
        {
            try
            {
                var cf = ctrl != null ? ctrl.currFloor : null;
                if (cf != null) return Math.Max(0, cf.seqID);
            }
            catch { }
            return Math.Max(0, GCS.checkpointNum);
        }

        /// <summary>
        /// Returns the TRUE next tile index that requires a hit, using chosenPlanet.currfloor (NEVER stale ctrl.currentSeqID,
        /// which ADOFAI does NOT reset to 0 on Fail/Start_Rewind!).
        /// </summary>
        private static int GetNextHitTileSeq(scrController ctrl)
        {
            try
            {
                var cf = ctrl != null ? ctrl.currFloor : null;
                if (cf != null)
                {
                    // If starting at a checkpoint that IS a hold floor, ADOFAI's HitHoldFloorsIfStartedAtHold auto-hits cf.nextfloor.
                    if (cf.holdLength >= 0 && GCS.checkpointNum == cf.seqID && cf.nextfloor != null && cf.nextfloor.nextfloor != null)
                        return Math.Max(1, cf.nextfloor.nextfloor.seqID);
                    if (cf.nextfloor != null)
                        return Math.Max(1, cf.nextfloor.seqID);
                    return Math.Max(1, cf.seqID + 1);
                }
            }
            catch { }
            return Math.Max(1, GCS.checkpointNum + 1);
        }

        private void ResetClockTracking()
        {
            _lastRawProjectedClock = double.NaN;
            _lastStepClock = double.NaN;
            _pendingMandatoryHoldReleases.Clear();
        }

        public void ArmSendInputFromUserAction()
        {
            if (_sendInputDriver.IsAdofaiForeground())
                _sendInputDriver.Arm();
        }

        public void OnModeChangedFromGui(SimHandRunMode newMode)
        {
            // Cleanly release held keys and disarm previous driver before switching mode
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
            SafeInternalDriver.SetActive(false);
            _sendInputDriver.DisarmForPause();
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();

            Main.Settings.RunMode = newMode;
            if (newMode == SimHandRunMode.HardwareSendInput && _sendInputDriver.IsAdofaiForeground())
                _sendInputDriver.Arm();

            InvalidateAndRebuildPlan(forceReplan: false);
        }

        public string FlushTimingLog(string reason)
        {
            try
            {
                if (_runTimingHeader.Count == 0 && _runTimingTail.Count == 0) return null;
                Directory.CreateDirectory(Main.ModDir);
                string path = Path.Combine(Main.ModDir, "last_run_timing.log");
                var output = new List<string>(_runTimingHeader.Count + _runTimingTail.Count + 4);
                output.AddRange(_runTimingHeader);
                if (_runTimingTotalEvents > _runTimingTail.Count)
                    output.Add($"... ({_runTimingTotalEvents - _runTimingTail.Count} earlier events omitted; showing last {_runTimingTail.Count} of {_runTimingTotalEvents}) ...");
                foreach (var line in _runTimingTail)
                    output.Add(line);
                output.Add($"--- FLUSH ({reason}) @ {DateTime.Now:HH:mm:ss.fff} ---");
                File.WriteAllLines(path, output.ToArray());
                return path;
            }
            catch (Exception ex)
            {
                Main.LogWarning("Failed writing last_run_timing.log: " + ex.Message);
                return null;
            }
        }

        public LiveChartContext CurrentContext => _currentContext;
        public Key16Layout ActiveLayout => _activeLayout;
        public FingeringPlan CurrentPlan => _currentPlan;
        public PlaybackSchedulerCore Scheduler => _scheduler;
        public LiveCoachMatcher CoachMatcher => _coachMatcher;
        public List<TileOverrideRule> CurrentChartOverrides => _currentChartOverrides;
        public JipperResourcePackAdapter JrpAdapter => _jrpAdapter;
        public string ActiveWarning => _activeWarning;

        public void Initialize(Harmony harmony)
        {
            Instance = this;
            _hud = gameObject.AddComponent<TeachingHudOverlay>();
            _jrpAdapter = new JipperResourcePackAdapter();
            _standaloneKvAdapter = new StandaloneKeyViewerAdapter(harmony);

            RefreshActiveLayout();
            InstallLifecyclePatches(harmony);
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        public void Shutdown()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            EmergencyStopAll("Mod unloaded");
            if (Instance == this) Instance = null;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            StopActivePlayback("SceneLoaded:" + scene.name, clearPlan: true);
        }

        public SimHandRunMode GetEffectiveMode()
        {
            var requested = Main.Settings.RunMode;
            if (requested == SimHandRunMode.Off || requested == SimHandRunMode.CoachOverlayOnly)
                return requested;

            if (_wasInsideHoldCheckpoint)
                return SimHandRunMode.CoachOverlayOnly;

            return requested;
        }

        public void RefreshActiveLayout()
        {
            var baseLayout = Main.Settings.BuildActiveLayout();
            if (GetEffectiveMode() == SimHandRunMode.HardwareSendInput)
            {
                var (safe, _) = Key16Presets.CreateSendInputSafeMapping(baseLayout, Main.Settings.GetReservedHotkeyVirtualCodes());
                _activeLayout = safe;
            }
            else
            {
                _activeLayout = baseLayout;
            }
            _hud?.ApplyLayout(_activeLayout);
        }

        public void InvalidateAndRebuildPlan(bool forceReplan = false)
        {
            // Late-bind mods loaded alphabetically after AdofaiSimHand (JipperResourcePack)
            _jrpAdapter?.EnsureBound();

            if (forceReplan) _planner.ClearCache();
            RefreshActiveLayout();

            var ctx = LiveChartExtractor.TryExtractCurrent(Main.Settings);
            if (ctx == null)
            {
                _currentContext = null;
                _currentPlan = null;
                _activeWarning = "等待关卡时间轴初始化完成...";
                return;
            }
            _currentContext = ctx;
            _currentChartOverrides = ModSettings.LoadChartOverrides(Main.ModDir, ctx.Timeline.ChartFingerprint);

            var plannerSettings = Main.Settings.BuildPlannerSettings(ctx.CurrentPlaybackSpeed, _currentChartOverrides);
            _currentPlan = _planner.Plan(ctx.Timeline, _activeLayout, plannerSettings, ctx.GameRules, ctx.KeyBudgetConfig);
            _scheduler.MaxLateDispatchMs = Main.Settings.MaxLateDispatchMs;
            _scheduler.RewindDetectionEpsilonSec = 0.050;

            ResetClockTracking();
            int startSeq = GetNextHitTileSeq(ADOBase.controller);
            double nowProj = LiveChartExtractor.GetCurrentProjectedClockSec(ctx.CurrentPlaybackSpeed);
            var seek = _scheduler.LoadPlan(_currentPlan, startSeq, nowProj);
            _wasInsideHoldCheckpoint = seek.CheckpointInsideActiveHold;
            _coachMatcher.Reset(_currentPlan, _activeLayout, startSeq);
            _hud?.ResetCounts();

            UpdateWarningMessage();
        }

        public void SaveCurrentChartOverridesAndRebuild()
        {
            if (_currentContext != null)
            {
                ModSettings.SaveChartOverrides(Main.ModDir, _currentContext.Timeline.ChartFingerprint, _currentChartOverrides);
            }
            InvalidateAndRebuildPlan(forceReplan: false);
        }

        public void EmergencyStopAll(string reason)
        {
            _activeWarning = reason;
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
            SafeInternalDriver.SetActive(false);
            _sendInputDriver.DisarmAndReleaseAll(reason);
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();
            _scheduler.InvalidateAndReleaseAll(GetSafeProjectedClock());
            Main.Log("[SimHand] EmergencyStopAll: " + reason);
        }

        public string ExportCurrentPlan(string format)
        {
            if (_currentPlan == null) return null;
            string exportDir = Path.Combine(Main.ModDir, "Exports");
            Directory.CreateDirectory(exportDir);

            string safeName = SanitizeFileName(_currentPlan.ChartName);
            string ext = format == "csv" ? "csv" : (format == "json" ? "json" : "md");
            string path = Path.Combine(exportDir, $"{safeName}_16k_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}");
            string content = format == "csv"
                ? PlanExporter.ToCsv(_currentPlan)
                : (format == "json" ? PlanExporter.ToJson(_currentPlan) : PlanExporter.ToMarkdown(_currentPlan));
            File.WriteAllText(path, content);
            Main.Log($"[Export] Wrote {path}");
            return path;
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
            {
                bool wasActiveSendInput = (_isPlayingLevel || _sendInputDriver.IsArmed)
                                          && GetEffectiveMode() == SimHandRunMode.HardwareSendInput;
                // SendInput MUST stop immediately on focus loss and NEVER auto-resume when focus returns!
                _sendInputDriver.OnFocusLost();
                if (wasActiveSendInput)
                {
                    Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                    _activeWarning = "窗口失焦：SendInput 已停止并切回纯提示模式（切回焦点不会自动续发）。";
                    RefreshActiveLayout();
                }
            }
        }

        private void Update()
        {
            HandleHotkeys();
            SafeInternalDriver.BeginFrame();

            var ctrl = ADOBase.controller;
            var cond = ADOBase.conductor;
            if (ctrl == null || cond == null)
            {
                if (_isPlayingLevel || _trackedController != null || _currentPlan != null)
                    StopActivePlayback("ControllerNull", clearPlan: true);
                _trackedController = null;
                return;
            }

            // Detect synchronous scene reload where ADOBase.controller swaps directly from old -> new without a null frame!
            if (ctrl != _trackedController)
            {
                StopActivePlayback("ControllerSwapped", clearPlan: true);
                _trackedController = ctrl;
                _wasPaused = ctrl.paused || ctrl.audioPaused;
            }

            // Lazy fallback: if CalculateFloorEntryTimes finished and we don't have a plan yet, build it now!
            if (_currentPlan == null && ADOBase.lm != null && ADOBase.lm.listFloors != null && ADOBase.lm.listFloors.Count > 2)
            {
                var floors = ADOBase.lm.listFloors;
                double firstT = floors[1] != null ? floors[1].entryTime : 0.0;
                double lastT = floors[floors.Count - 1] != null ? floors[floors.Count - 1].entryTime : 0.0;
                if (lastT > firstT + 1e-4)
                    InvalidateAndRebuildPlan(forceReplan: false);
            }

            bool paused = ctrl.paused || ctrl.audioPaused;
            bool inPlayerControl = ctrl.state == States.PlayerControl;

            if (!inPlayerControl)
                _blockAutoReenterUntilStateLeavesPlayerControl = false;

            // Strictly sync _isPlayingLevel with ADOFAI's true state machine so Start/Countdown/Fail/Restart can NEVER run stale state!
            if (_isPlayingLevel && !inPlayerControl)
            {
                StopActivePlayback("LeftPlayerControl:" + ctrl.state, clearPlan: false);
            }
            else if (!_isPlayingLevel && !_blockAutoReenterUntilStateLeavesPlayerControl && inPlayerControl && !paused && cond.hasSongStarted)
            {
                // Self-healing entry if a restart/mod transitioned straight into PlayerControl without firing PlayerControl_Enter Postfix
                OnPlayerControlEntered(ctrl.startedFromCheckpoint);
            }

            if (paused != _wasPaused)
            {
                _wasPaused = paused;
                if (paused)
                {
                    ResetClockTracking();
                    SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
                    _sendInputDriver.DisarmForPause();
                    _jrpAdapter?.ReleaseAll();
                    _standaloneKvAdapter?.ReleaseAll();
                    _scheduler.InvalidateAndReleaseAll(GetSafeProjectedClock());
                }
                else if (_isPlayingLevel && inPlayerControl && _currentPlan != null)
                {
                    // Resume safely from current planet's TRUE next tile cursor
                    ResetClockTracking();
                    int seq = GetNextHitTileSeq(ctrl);
                    double clock = GetSafeProjectedClock();
                    var seek = _scheduler.SeekToTile(seq, clock);
                    _wasInsideHoldCheckpoint = seek.CheckpointInsideActiveHold;
                    if (GetEffectiveMode() == SimHandRunMode.HardwareSendInput && !_sendInputDriver.IsTripped)
                        _sendInputDriver.Arm();
                }
            }

            SimHandRunMode mode = GetEffectiveMode();
            double speed = LiveChartExtractor.GetCurrentPlaybackSpeed();
            double projectedClock = LiveChartExtractor.GetCurrentProjectedClockSec(speed);

            if (_isPlayingLevel && inPlayerControl && !paused && cond.hasSongStarted && _currentPlan != null)
            {
                // Check if playback speed changed dynamically (e.g., practice speed changed without scene reload)
                if (Math.Abs(speed - _currentPlan.PlaybackSpeed) > 0.01)
                    InvalidateAndRebuildPlan(forceReplan: false);

                if (mode == SimHandRunMode.CoachOverlayOnly)
                {
                    SafeInternalDriver.SetActive(false);
                    _coachMatcher.ObserveTimelineClock(projectedClock);
                    PollRealPlayerKeysForCoach(projectedClock);
                }
                else if (mode == SimHandRunMode.SafeInternal || mode == SimHandRunMode.HardwareSendInput)
                {
                    // Auto-demo primarily runs inside scrController.UpdateInput Prefix for same-frame zero-latency consumption;
                    // fallback here only if UpdateInput did not run yet this frame.
                    if (_lastAutoStepFrame != Time.frameCount)
                        StepAutoDemo(mode, projectedClock);
                }
                else
                {
                    SafeInternalDriver.SetActive(false);
                }
            }
            else
            {
                SafeInternalDriver.SetActive(false);
            }

            int curSeq = GetCurrentStandingSeq(ctrl);
            _hud?.UpdateHudFrame(Main.Settings, mode, projectedClock, curSeq, _currentPlan, _scheduler, _coachMatcher, _activeWarning);
        }

        internal void OnBeforeControllerUpdateInput()
        {
            var ctrl = ADOBase.controller;
            var cond = ADOBase.conductor;
            if (ctrl == null || cond == null || ctrl.paused || ctrl.audioPaused || !cond.hasSongStarted)
                return;

            if (ctrl.state != States.PlayerControl)
                return;

            if (!_isPlayingLevel)
            {
                if (_blockAutoReenterUntilStateLeavesPlayerControl)
                    return;
                OnPlayerControlEntered(ctrl.startedFromCheckpoint);
            }

            if (_currentPlan == null)
                return;

            var mode = GetEffectiveMode();
            if (mode != SimHandRunMode.SafeInternal && mode != SimHandRunMode.HardwareSendInput)
                return;

            SafeInternalDriver.BeginFrame();
            double speed = LiveChartExtractor.GetCurrentPlaybackSpeed();
            if (Math.Abs(speed - _currentPlan.PlaybackSpeed) > 0.01)
                InvalidateAndRebuildPlan(forceReplan: false);

            double projectedClock = LiveChartExtractor.GetCurrentProjectedClockSec(speed);
            StepAutoDemo(mode, projectedClock);
        }

        private void StepAutoDemo(SimHandRunMode mode, double projectedClock)
        {
            _lastAutoStepFrame = Time.frameCount;
            if (_currentPlan == null || !_currentPlan.CanAutoExecute)
            {
                SafeInternalDriver.SetActive(false);
                int diagCnt = _currentPlan?.Diagnostics?.Count ?? 0;
                _activeWarning = $"当前谱面存在 {diagCnt} 处不可解物理冲突或配置错误，已禁止自动执行（仅保留提示）。";
                if (!_loggedInfeasibleBlockThisRun)
                {
                    _loggedInfeasibleBlockThisRun = true;
                    string firstDiag = diagCnt > 0 ? _currentPlan.Diagnostics[0].Message : "ConfigError";
                    AppendTimingEvent($"[BLOCKED_PLAN] CanAutoExecute=False DiagCount={diagCnt} First={firstDiag}");
                    Main.LogWarning($"[SimHand] Auto-demo blocked: CanAutoExecute=False (DiagCount={diagCnt}): {firstDiag}");
                }
                return;
            }

            bool useSafeInternal = mode == SimHandRunMode.SafeInternal;
            SafeInternalDriver.SetActive(useSafeInternal);
            if (!useSafeInternal && !_sendInputDriver.IsArmed && !_sendInputDriver.IsTripped && _sendInputDriver.IsAdofaiForeground())
                _sendInputDriver.Arm();

            // In Sync Input mode or HardwareSendInput, round to nearest frame (+0.5 * dt) so frame discretization centers around 0 ms
            // instead of always lagging late. In Async SafeInternal mode, exact sub-frame ticks are stamped so step at exact live projectedClock.
            bool asyncActive = false;
            try { asyncActive = AsyncInputManager.isActive; } catch { }

            // Allow a slightly higher late ceiling in Async SafeInternal since SkyHookEvent timestamps exact TargetTime1xSec even after a GC/shader hitch.
            _scheduler.MaxLateDispatchMs = (useSafeInternal && asyncActive)
                ? Math.Max(Main.Settings.MaxLateDispatchMs, 120.0)
                : Main.Settings.MaxLateDispatchMs;

            // Detect genuine backward clock rewind (>50ms) and re-seek cleanly; clamp variable 0.5*dt lead monotonically so frame jitter never false-triggers rewind!
            if (!double.IsNaN(_lastRawProjectedClock) && projectedClock < _lastRawProjectedClock - 0.050)
            {
                int reseekSeq = GetNextHitTileSeq(ADOBase.controller);
                AppendTimingEvent($"[REWIND] PrevProj={_lastRawProjectedClock * 1000:F1}ms NewProj={projectedClock * 1000:F1}ms -> Reseek Tile#{reseekSeq}");
                ResetClockTracking();
                SafeInternalDriver.ReleaseAllHeld(projectedClock);
                _sendInputDriver.ReleaseAllHeldKeys();
                _jrpAdapter?.ReleaseAll();
                _standaloneKvAdapter?.ReleaseAll();
                _scheduler.SeekToTile(reseekSeq, projectedClock);
            }
            _lastRawProjectedClock = projectedClock;

            double rawStepClock = (useSafeInternal && asyncActive)
                ? projectedClock
                : projectedClock + Math.Min(0.010, 0.5 * Time.unscaledDeltaTime);
            double stepClock = double.IsNaN(_lastStepClock) ? rawStepClock : Math.Max(_lastStepClock, rawStepClock);
            _lastStepClock = stepClock;

            var sendBatch = !useSafeInternal ? new List<(VirtualKeyCode, bool)>(8) : null;
            float minFlashSec = (float)(Main.Settings.MinVisualFlashMs / 1000.0);

            // Flush any mandatory hold releases that waited 1 frame for scrPlanet.Update() to update currFloor.holdCompletion >= _holdMargin!
            if (_pendingMandatoryHoldReleases.Count > 0)
            {
                double planetSong1x = ADOBase.conductor != null ? ADOBase.conductor.songposition_minusi : LiveChartExtractor.GetLiveSongPosition1xSec();
                var currF = ADOBase.controller != null ? ADOBase.controller.currFloor : null;

                for (int i = _pendingMandatoryHoldReleases.Count - 1; i >= 0; i--)
                {
                    var pr = _pendingMandatoryHoldReleases[i];
                    bool stillWaitingOnThisHold = currF != null && currF.seqID == pr.TileIndex && currF.holdLength >= 0
                                                  && currF.holdCompletion < 0.95f && planetSong1x < pr.TargetTime1xSec - 0.002;
                    if (!stillWaitingOnThisHold)
                    {
                        _pendingMandatoryHoldReleases.RemoveAt(i);
                        DispatchReleaseEvent(useSafeInternal, pr.PhysicalKey, pr.TargetTime1xSec, pr.PlannedTimeSec, projectedClock, pr.SlotIndex, minFlashSec, sendBatch);
                        AppendTimingEvent($"[HOLD-UP] Tile#{pr.TileIndex} Key={pr.KeyLabel} Plan1x={pr.TargetTime1xSec * 1000:F2}ms PlanetSong1x={planetSong1x * 1000:F2}ms Comp={(currF != null ? currF.holdCompletion : -1f):F2}");
                    }
                }
            }

            var dueEvents = _scheduler.Step(stepClock, enforceAutoExecutableGate: true);

            foreach (var ev in dueEvents)
            {
                if (ev.Status == DispatchStatus.BlockedInfeasible || ev.Status == DispatchStatus.DroppedLate)
                {
                    AppendTimingEvent($"[SKIP:{ev.Status}] Tile#{ev.SourceEvent.TileIndex} {ev.SourceEvent.Kind} Key={ev.SourceEvent.KeyLabel} Plan1x={ev.SourceEvent.TargetTime1xSec * 1000:F1}ms CurProj={projectedClock * 1000:F1}ms");
                    continue;
                }

                bool pressed = ev.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown;
                var vk = ev.SourceEvent.PhysicalKey;

                // For mandatory Hold KeyUp, ensure scrPlanet.Update() has already advanced THIS hold tile's holdCompletion
                // (prevents 1-frame-early premature release death in UpdateHoldBehavior; never delays if planet already moved to next hold!).
                if (!pressed && ev.SourceEvent.IsMandatoryHold)
                {
                    double planetSong1x = ADOBase.conductor != null ? ADOBase.conductor.songposition_minusi : LiveChartExtractor.GetLiveSongPosition1xSec();
                    var currF = ADOBase.controller != null ? ADOBase.controller.currFloor : null;
                    if (currF != null && currF.seqID == ev.SourceEvent.TileIndex && currF.holdLength >= 0
                        && currF.holdCompletion < 0.95f && planetSong1x < ev.SourceEvent.TargetTime1xSec - 0.002)
                    {
                        _pendingMandatoryHoldReleases.Add(new PendingHoldRelease
                        {
                            PhysicalKey = vk,
                            TargetTime1xSec = ev.SourceEvent.TargetTime1xSec,
                            PlannedTimeSec = ev.PlannedTimeSec,
                            SlotIndex = ev.SourceEvent.SlotIndex,
                            TileIndex = ev.SourceEvent.TileIndex,
                            KeyLabel = ev.SourceEvent.KeyLabel
                        });
                        continue;
                    }
                }

                if (useSafeInternal)
                {
                    if (pressed)
                    {
                        SafeInternalDriver.EmitPress(vk, ev.SourceEvent.TargetTime1xSec, ev.PlannedTimeSec, projectedClock);
                        _coachMatcher.RecordSimulatedPress();
                        _hud?.NotifyKeyEdge(ev.SourceEvent.SlotIndex, true, minFlashSec, Main.Settings.EnableHudRain);
                        if (Main.Settings.EnableJipperResourcePackBridge)
                        {
                            _jrpAdapter?.EnsureBound();
                            _jrpAdapter?.OnVirtualKeyEdge(vk, true);
                        }
                        if (Main.Settings.EnableStandaloneKeyViewerBridge)
                            _standaloneKvAdapter?.OnVirtualKeyEdge(vk, true);
                    }
                    else
                    {
                        DispatchReleaseEvent(true, vk, ev.SourceEvent.TargetTime1xSec, ev.PlannedTimeSec, projectedClock, ev.SourceEvent.SlotIndex, minFlashSec, null);
                    }
                }
                else
                {
                    if (pressed)
                    {
                        sendBatch.Add((vk, true));
                        _coachMatcher.RecordSimulatedPress();
                        _hud?.NotifyKeyEdge(ev.SourceEvent.SlotIndex, true, minFlashSec, Main.Settings.EnableHudRain);
                    }
                    else
                    {
                        DispatchReleaseEvent(false, vk, ev.SourceEvent.TargetTime1xSec, ev.PlannedTimeSec, projectedClock, ev.SourceEvent.SlotIndex, minFlashSec, sendBatch);
                    }
                }

                if (pressed)
                {
                    double liveSong1x = LiveChartExtractor.GetLiveSongPosition1xSec();
                    double err1xMs = (liveSong1x - ev.SourceEvent.TargetTime1xSec) * 1000.0;
                    string extra = (useSafeInternal && asyncActive && _runTimingTotalEvents < 12) ? $" | {SafeInternalDriver.LastEnqueueDebugInfo}" : "";
                    AppendTimingEvent($"[DOWN] Tile#{ev.SourceEvent.TileIndex} Key={ev.SourceEvent.KeyLabel}({ev.SourceEvent.Hand}) Plan1x={ev.SourceEvent.TargetTime1xSec * 1000:F2}ms Live1x={liveSong1x * 1000:F2}ms Diff={err1xMs:+0.00;-0.00}ms Hold={ev.SourceEvent.IsMandatoryHold} Mode={mode}{extra}");
                }
            }

            if (sendBatch != null && sendBatch.Count > 0)
            {
                var res = _sendInputDriver.DispatchBatch(sendBatch);
                if (!res.Succeeded)
                {
                    _activeWarning = res.FailureReason;
                    AppendTimingEvent($"[SEND-ERR] TempPause={res.IsTemporaryPause} Reason={res.FailureReason}");
                    if (!res.IsTemporaryPause)
                        Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                }
            }
        }

        private void DispatchReleaseEvent(bool useSafeInternal, VirtualKeyCode vk, double targetTime1xSec, double plannedTimeSec, double projectedClock, int slotIndex, float minFlashSec, List<(VirtualKeyCode, bool)> sendBatch)
        {
            if (useSafeInternal)
            {
                SafeInternalDriver.EmitRelease(vk, targetTime1xSec, plannedTimeSec, projectedClock);
                _hud?.NotifyKeyEdge(slotIndex, false, minFlashSec, Main.Settings.EnableHudRain);
                if (Main.Settings.EnableJipperResourcePackBridge)
                {
                    _jrpAdapter?.EnsureBound();
                    _jrpAdapter?.OnVirtualKeyEdge(vk, false);
                }
                if (Main.Settings.EnableStandaloneKeyViewerBridge)
                    _standaloneKvAdapter?.OnVirtualKeyEdge(vk, false);
            }
            else
            {
                sendBatch?.Add((vk, false));
                _hud?.NotifyKeyEdge(slotIndex, false, minFlashSec, Main.Settings.EnableHudRain);
            }
        }

        private void PollRealPlayerKeysForCoach(double projectedClock)
        {
            if (_activeLayout == null) return;
            float minFlashSec = (float)(Main.Settings.MinVisualFlashMs / 1000.0);

            for (int slot = 0; slot < 16; slot++)
            {
                var vk = _activeLayout.Slots[slot].PhysicalKey;
                var kc = KeyCodeBridge.ToUnityKeyCode(vk);
                if (kc == KeyCode.None) continue;

                if (UnityEngine.Input.GetKeyDown(kc))
                {
                    _hud?.NotifyKeyEdge(slot, true, minFlashSec, Main.Settings.EnableHudRain);
                    var fb = _coachMatcher.RecordRealPlayerPress(vk, projectedClock);
                    if (fb.Matched)
                        _hud?.NotifyCoachPlayerFeedback(slot, fb.ExactKeyMatched);
                }
                if (UnityEngine.Input.GetKeyUp(kc))
                {
                    _hud?.NotifyKeyEdge(slot, false, minFlashSec, Main.Settings.EnableHudRain);
                }
            }
        }

        private void HandleHotkeys()
        {
            bool ctrlShift = (UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl))
                          && (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift));

            if (Main.Settings.HotkeyEmergencyStop != KeyCode.None && UnityEngine.Input.GetKeyDown(Main.Settings.HotkeyEmergencyStop))
            {
                EmergencyStopAll("用户触发急停热键，已释放全部按键并切回纯提示。");
                if (Main.Settings.RunMode == SimHandRunMode.SafeInternal || Main.Settings.RunMode == SimHandRunMode.HardwareSendInput)
                    Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                return;
            }

            if (Main.Settings.HotkeyCycleMode != KeyCode.None &&
                (!Main.Settings.HotkeyCycleRequiresCtrlShift || ctrlShift) &&
                UnityEngine.Input.GetKeyDown(Main.Settings.HotkeyCycleMode))
            {
                CycleRunMode();
            }

            if (Main.Settings.HotkeyToggleHud != KeyCode.None &&
                (!Main.Settings.HotkeyToggleHudRequiresCtrlShift || ctrlShift) &&
                UnityEngine.Input.GetKeyDown(Main.Settings.HotkeyToggleHud))
            {
                Main.Settings.ShowTeachingHud = !Main.Settings.ShowTeachingHud;
                Main.Settings.Save(Main.ModDir);
            }

            if (Main.Settings.HotkeyExportPlan != KeyCode.None &&
                (!Main.Settings.HotkeyExportRequiresCtrlShift || ctrlShift) &&
                UnityEngine.Input.GetKeyDown(Main.Settings.HotkeyExportPlan))
            {
                string path = ExportCurrentPlan("md");
                if (path != null) _activeWarning = "已导出指法表: " + Path.GetFileName(path);
            }
        }

        private void CycleRunMode()
        {
            var next = Main.Settings.RunMode switch
            {
                SimHandRunMode.Off => SimHandRunMode.CoachOverlayOnly,
                SimHandRunMode.CoachOverlayOnly => SimHandRunMode.SafeInternal,
                SimHandRunMode.SafeInternal => SimHandRunMode.HardwareSendInput,
                _ => SimHandRunMode.CoachOverlayOnly
            };

            // Switching modes mid-run invalidates old scheduler queue and releases held keys
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
            _sendInputDriver.DisarmAndReleaseAll();
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();

            Main.Settings.RunMode = next;
            RefreshActiveLayout();
            InvalidateAndRebuildPlan(forceReplan: false);
            Main.Settings.Save(Main.ModDir);
        }

        private void UpdateWarningMessage()
        {
            if (_wasInsideHoldCheckpoint)
            {
                _activeWarning = "检查点位于长按中途（未验证自动续按）：已安全保持纯提示模式。";
                return;
            }
            if (_currentPlan != null && _currentPlan.HasInfeasibleActions)
            {
                _activeWarning = $"存在 {_currentPlan.Diagnostics.Count} 处物理不可解冲突（已禁止自动执行，详见导出诊断表）。";
                return;
            }
            if (_currentPlan != null && _currentPlan.UnsupportedSegments.Count > 0)
            {
                _activeWarning = $"含 {_currentPlan.UnsupportedSegments.Count} 段自由拍（FreeRoam），入段时请手动操作。";
                return;
            }
            _activeWarning = "";
        }

        private double GetSafeProjectedClock()
        {
            double sp = LiveChartExtractor.GetCurrentPlaybackSpeed();
            return LiveChartExtractor.GetCurrentProjectedClockSec(sp);
        }

        // ====== ADOFAI Gameplay Lifecycle Callbacks (via Harmony) ======

        internal void OnLevelBuilt()
        {
            InvalidateAndRebuildPlan(forceReplan: false);
        }

        internal void OnFloorTimesCalculated()
        {
            InvalidateAndRebuildPlan(forceReplan: false);
        }

        internal void OnPlayerControlEntered(bool startedFromCheckpoint)
        {
            _trackedController = ADOBase.controller;
            _wasPaused = false;
            _wasInsideHoldCheckpoint = false;
            _blockAutoReenterUntilStateLeavesPlayerControl = false;
            _loggedInfeasibleBlockThisRun = false;
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());

            // Rebuild & re-seek FIRST so _wasInsideHoldCheckpoint, _activeLayout, and _scheduler are 100% fresh
            // BEFORE checking GetEffectiveMode() or arming SendInput!
            InvalidateAndRebuildPlan(forceReplan: false);

            var effectiveMode = GetEffectiveMode();

            if (effectiveMode == SimHandRunMode.HardwareSendInput && _sendInputDriver.IsAdofaiForeground())
                _sendInputDriver.Arm();

            _isPlayingLevel = true;

            // Start fresh diagnostic timing log (header + 240-event rolling tail right up to fail/win)
            _runTimingHeader.Clear();
            _runTimingTail.Clear();
            _runTimingTotalEvents = 0;

            bool asyncActive = false;
            try { asyncActive = AsyncInputManager.isActive; } catch { }
            int currStanding = GetCurrentStandingSeq(ADOBase.controller);
            int nextHit = GetNextHitTileSeq(ADOBase.controller);
            int staleCtrlSeq = ADOBase.controller != null ? ADOBase.controller.currentSeqID : -1;
            int asyncLimCnt = 0;
            try { asyncLimCnt = Persistence.keyLimiterKeys?.asyncKeysCache?.Count ?? 0; } catch { }

            string excludedInfo = "";
            if (_currentContext?.KeyBudgetConfig?.GameAllowedKeys != null && _activeLayout != null)
            {
                var excluded = new List<string>();
                foreach (var sl in _activeLayout.Slots)
                {
                    if (sl.PhysicalKey != VirtualKeyCode.None && !_currentContext.KeyBudgetConfig.GameAllowedKeys.Contains(sl.PhysicalKey))
                        excluded.Add(sl.DisplayLabel);
                }
                if (excluded.Count > 0)
                    excludedInfo = $" ExcludedByLimiter=[{string.Join(",", excluded)}]";
            }

            _runTimingHeader.Add($"=== AdofaiSimHand Run Timing Log @ {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
            _runTimingHeader.Add($"Chart={_currentContext?.Timeline?.ChartName} | Mode={effectiveMode} (Requested={Main.Settings.RunMode}) | Async={asyncActive} | Pitch={_currentContext?.CurrentPlaybackSpeed:F3} | Hold={_currentContext?.GameRules?.HoldBehavior} | MultiTap={_currentContext?.GameRules?.MultiTapBehavior} | OffsetTick={AsyncInputManager.offsetTick} | CalI={scrConductor.calibration_i:F4} | AddOff={ADOBase.conductor?.addoffset:F4}");
            int totalFloors = ADOBase.lm?.listFloors?.Count ?? 0;
            _runTimingHeader.Add($"Cursor: CurrFloor={currStanding} NextHitTile={nextHit} TotalFloors={totalFloors} Ckpt={GCS.checkpointNum} StaleCtrlSeqID={staleCtrlSeq} SeekEvtIdx={_scheduler.NextEventIndex}/{(_currentPlan?.Events?.Count ?? 0)} | KeyLimiter={RDInput.useKeyLimiter}({_currentContext?.KeyLimiterSource}, vanillaAsync={asyncLimCnt}){excludedInfo} | JRPBound={_jrpAdapter?.IsAvailable}");
            if (_currentPlan != null)
            {
                _runTimingHeader.Add($"PlanStatus: CanAutoExecute={_currentPlan.CanAutoExecute} Hits={_currentPlan.Hits.Count} DistinctKeys={_currentPlan.DistinctKeysUsedCount} Diags={_currentPlan.Diagnostics.Count} ConfigIssues={_currentPlan.ConfigIssues.Count}");
                int diagShow = Math.Min(3, _currentPlan.Diagnostics.Count);
                for (int d = 0; d < diagShow; d++)
                    _runTimingHeader.Add($"  Diag[{d}] Tile#{_currentPlan.Diagnostics[d].TileIndex} {_currentPlan.Diagnostics[d].Code}: {_currentPlan.Diagnostics[d].Message}");

                int startPreviewIdx = FindFirstHitIndexAtOrAfter(_currentPlan.Hits, nextHit);
                int previewEnd = Math.Min(_currentPlan.Hits.Count, startPreviewIdx + 8);
                for (int i = startPreviewIdx; i < previewEnd; i++)
                {
                    var h = _currentPlan.Hits[i];
                    _runTimingHeader.Add($"  Plan[{i}] Tile#{h.TileIndex} 1x={h.TargetTime1xSec * 1000:F2}ms Proj={h.PressTimeSec * 1000:F2}ms Hold={h.IsMandatoryHold}({h.ReleaseTime1xSec * 1000:F1}ms) Key={h.KeyLabel}({h.AssignedHand}) Exec={h.IsExecutable} Reason={h.SelectionReason}");
                }
                if (_currentPlan.Hits.Count > previewEnd)
                {
                    var lastHit = _currentPlan.Hits[_currentPlan.Hits.Count - 1];
                    _runTimingHeader.Add($"  PlanTail[{_currentPlan.Hits.Count - 1}] Tile#{lastHit.TileIndex} 1x={lastHit.TargetTime1xSec * 1000:F2}ms Proj={lastHit.PressTimeSec * 1000:F2}ms Hold={lastHit.IsMandatoryHold}({lastHit.ReleaseTime1xSec * 1000:F1}ms) Key={lastHit.KeyLabel}({lastHit.AssignedHand}) Exec={lastHit.IsExecutable}");
                }
            }
        }

        private void StopActivePlayback(string reason, bool clearPlan)
        {
            if (_isPlayingLevel)
                FlushTimingLog(reason);

            // Prevent self-healing re-entry during the same frame that FailAction/Won/Restart queued a MonsterLove state change!
            var ctrl = ADOBase.controller;
            if (ctrl != null && ctrl.state == States.PlayerControl)
                _blockAutoReenterUntilStateLeavesPlayerControl = true;

            _isPlayingLevel = false;
            _wasPaused = false;
            _wasInsideHoldCheckpoint = false;
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
            SafeInternalDriver.SetActive(false);
            _sendInputDriver.DisarmForPause();
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();
            _scheduler.InvalidateAndReleaseAll(GetSafeProjectedClock());

            if (clearPlan)
            {
                _currentPlan = null;
                _currentContext = null;
            }
        }

        internal void OnCheckpointEntered()
        {
            // Stop active playback cleanly without permanently tripping SendInput or clearing Attempt contamination!
            StopActivePlayback("Checkpoint", clearPlan: false);
        }

        internal void OnFailAction(bool overload, bool multipress, string failMessage, bool noFail)
        {
            if (_isPlayingLevel)
            {
                try
                {
                    var ctrl = ADOBase.controller;
                    var cf = ctrl?.currFloor;
                    var nf = cf?.nextfloor;
                    int totalFloors = ADOBase.lm?.listFloors?.Count ?? 0;
                    double live1x = LiveChartExtractor.GetLiveSongPosition1xSec();
                    string cfDesc = cf != null ? $"#{cf.seqID}(hold={cf.holdLength},mid={cf.midSpin},portal={cf.isportal})" : "null";
                    string nfDesc = nf != null ? $"#{nf.seqID}(t={nf.entryTime * 1000:F2}ms,hold={nf.holdLength},mid={nf.midSpin},portal={nf.isportal},auto={nf.auto},taps={nf.tapsNeeded})" : "null";
                    AppendTimingEvent($"[FAIL] Overload={overload} Multipress={multipress} NoFail={noFail} Msg='{failMessage ?? ""}' | Live1x={live1x * 1000:F2}ms Curr={cfDesc} Next={nfDesc} TotalFloors={totalFloors} NextEvt={_scheduler.NextEventIndex}/{(_currentPlan?.Events?.Count ?? 0)}");
                }
                catch { }
            }
            StopActivePlayback("FailAction", clearPlan: false);
        }

        internal void OnExitPlayingState(string reason = "WonOrExit", bool clearPlan = false)
        {
            StopActivePlayback(reason, clearPlan);
        }

        internal void OnGameJudgedHit(scrFloor hitFloor, scrPlayer player, scrPlanet priorChosenPlanet)
        {
            if (hitFloor == null || _currentPlan == null) return;
            // Verified in scrPlayer.Hit IL: UpdateHitErrorMeter receives hitFloor = currFloor BEFORE switching,
            // so the target tile actually judged is hitFloor.nextfloor!
            var targetFloor = hitFloor.nextfloor ?? hitFloor;
            double speed = LiveChartExtractor.GetCurrentPlaybackSpeed();
            double judgedProjectedSec = LiveChartExtractor.GetCurrentProjectedClockSec(speed);
            double liveSong1x = LiveChartExtractor.GetLiveSongPosition1xSec();
            double diffMs = (liveSong1x - targetFloor.entryTime) * 1000.0;
            string marginStr = "Unknown";
            try
            {
                if (player != null && player.marginTracker != null && player.marginTracker.lastAddedHitMargin.HasValue)
                    marginStr = player.marginTracker.lastAddedHitMargin.Value.ToString();
            }
            catch { }
            AppendTimingEvent($"[JUDGED] TargetTile#{targetFloor.seqID}(from#{hitFloor.seqID}) Margin={marginStr} Entry1x={targetFloor.entryTime * 1000:F2}ms Live1x={liveSong1x * 1000:F2}ms Diff={diffMs:+0.00;-0.00}ms");
            // Binary-search hits belonging to this target tile and stamp Clock 3 (handles Multitap tiles too!)
            int firstIdx = FindFirstHitIndexAtOrAfter(_currentPlan.Hits, targetFloor.seqID);
            for (int i = firstIdx; i < _currentPlan.Hits.Count && _currentPlan.Hits[i].TileIndex == targetFloor.seqID; i++)
            {
                if (_scheduler.RecordGameJudgment(_currentPlan.Hits[i].ActionIndex, judgedProjectedSec))
                    break;
            }
        }

        private static int FindFirstHitIndexAtOrAfter(IReadOnlyList<PlannedHit> hits, int tileSeqId)
        {
            int lo = 0, hi = hits.Count - 1, ans = hits.Count;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (hits[mid].TileIndex >= tileSeqId)
                {
                    ans = mid;
                    hi = mid - 1;
                }
                else lo = mid + 1;
            }
            return ans;
        }

        private static void InstallLifecyclePatches(Harmony harmony)
        {
            try
            {
                var makeLevel = AccessTools.Method(typeof(scrLevelMaker), nameof(scrLevelMaker.MakeLevel));
                if (makeLevel != null)
                    harmony.Patch(makeLevel, postfix: new HarmonyMethod(typeof(SimHandController), nameof(MakeLevel_Postfix)));

                var calcTimes = AccessTools.Method(typeof(scrLevelMaker), nameof(scrLevelMaker.CalculateFloorEntryTimes));
                if (calcTimes != null)
                    harmony.Patch(calcTimes, postfix: new HarmonyMethod(typeof(SimHandController), nameof(CalculateFloorEntryTimes_Postfix)));

                var pcEnter = AccessTools.Method(typeof(scrController), "PlayerControl_Enter");
                if (pcEnter != null)
                    harmony.Patch(pcEnter, postfix: new HarmonyMethod(typeof(SimHandController), nameof(PlayerControl_Enter_Postfix)));

                var cpEnter = AccessTools.Method(typeof(scrController), "Checkpoint_Enter");
                if (cpEnter != null)
                    harmony.Patch(cpEnter, prefix: new HarmonyMethod(typeof(SimHandController), nameof(Checkpoint_Enter_Prefix)));

                var failAction = AccessTools.Method(typeof(scrController), nameof(scrController.FailAction));
                if (failAction != null)
                    harmony.Patch(failAction, prefix: new HarmonyMethod(typeof(SimHandController), nameof(FailAction_Prefix)));

                var wonEnter = AccessTools.Method(typeof(scrController), "Won_Enter");
                if (wonEnter != null)
                    harmony.Patch(wonEnter, prefix: new HarmonyMethod(typeof(SimHandController), nameof(WonOrExit_Prefix)));

                var startLoading = AccessTools.Method(typeof(scrController), nameof(scrController.StartLoadingScene));
                if (startLoading != null)
                    harmony.Patch(startLoading, prefix: new HarmonyMethod(typeof(SimHandController), nameof(RestartOrSceneUnload_Prefix)));

                var restartMethod = AccessTools.Method(typeof(scrController), nameof(scrController.Restart));
                if (restartMethod != null)
                    harmony.Patch(restartMethod, prefix: new HarmonyMethod(typeof(SimHandController), nameof(RestartOrSceneUnload_Prefix)));

                var rewindMethod = AccessTools.Method(typeof(scrController), nameof(scrController.Start_Rewind));
                if (rewindMethod != null)
                    harmony.Patch(rewindMethod, prefix: new HarmonyMethod(typeof(SimHandController), nameof(Rewind_Prefix)));

                var quitMenu = AccessTools.Method(typeof(scrController), nameof(scrController.QuitToMainMenu));
                if (quitMenu != null)
                    harmony.Patch(quitMenu, prefix: new HarmonyMethod(typeof(SimHandController), nameof(RestartOrSceneUnload_Prefix)));

                var resetScene = AccessTools.Method(typeof(scnGame), nameof(scnGame.ResetScene));
                if (resetScene != null)
                    harmony.Patch(resetScene, prefix: new HarmonyMethod(typeof(SimHandController), nameof(RestartOrSceneUnload_Prefix)));

                var loadWithTrans = AccessTools.Method(typeof(scrLoader), nameof(scrLoader.LoadSceneWithTransition));
                if (loadWithTrans != null)
                    harmony.Patch(loadWithTrans, prefix: new HarmonyMethod(typeof(SimHandController), nameof(RestartOrSceneUnload_Prefix)));

                var updateInput = AccessTools.Method(typeof(scrController), nameof(scrController.UpdateInput));
                if (updateInput != null)
                    harmony.Patch(updateInput, prefix: new HarmonyMethod(typeof(SimHandController), nameof(UpdateInput_Prefix)));

                var hitMeter = AccessTools.Method(typeof(scrController), nameof(scrController.UpdateHitErrorMeter));
                if (hitMeter != null)
                    harmony.Patch(hitMeter, postfix: new HarmonyMethod(typeof(SimHandController), nameof(UpdateHitErrorMeter_Postfix)));
            }
            catch (Exception ex)
            {
                Main.LogWarning("Failed installing one or more lifecycle patches: " + ex.Message);
            }
        }

        private static void MakeLevel_Postfix() => Instance?.OnLevelBuilt();
        private static void CalculateFloorEntryTimes_Postfix() => Instance?.OnFloorTimesCalculated();
        private static void PlayerControl_Enter_Postfix(scrController __instance) => Instance?.OnPlayerControlEntered(__instance != null && __instance.startedFromCheckpoint);
        private static void Checkpoint_Enter_Prefix() => Instance?.OnCheckpointEntered();
        private static void FailAction_Prefix(bool overload, bool multipress, string failMessage, bool noFail) => Instance?.OnFailAction(overload, multipress, failMessage, noFail);
        private static void WonOrExit_Prefix() => Instance?.OnExitPlayingState("WonOrExit", clearPlan: false);
        private static void Rewind_Prefix() => Instance?.OnExitPlayingState("StartRewind", clearPlan: false);
        private static void RestartOrSceneUnload_Prefix() => Instance?.OnExitPlayingState("RestartOrSceneUnload", clearPlan: true);
        private static void UpdateInput_Prefix() => Instance?.OnBeforeControllerUpdateInput();
        private static void UpdateHitErrorMeter_Postfix(scrFloor hitFloor, scrPlayer player, scrPlanet priorChosenPlanet) => Instance?.OnGameJudgedHit(hitFloor, player, priorChosenPlanet);

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Chart";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
    }
}
