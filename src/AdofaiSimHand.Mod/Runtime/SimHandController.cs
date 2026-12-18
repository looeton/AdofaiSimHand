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
        private string _overrideLoadWarning;
        private bool _isPlayingLevel;
        private bool _wasPaused;
        private bool _wasInsideHoldCheckpoint;
        private bool _blockAutoReenterUntilStateLeavesPlayerControl;
        private bool _loggedInfeasibleBlockThisRun;
        private int _lastAutoStepFrame = -1;
        private int _lastEmergencyStopFrame = -1;
        private float _nextStuckReleaseRetryUnscaled;
        private int _stuckReleaseAutoRetriesRemaining;
        private const int MaxStuckReleaseAutoRetries = 5;
        private double _lastRawProjectedClock = double.NaN;
        private double _lastStepClock = double.NaN;
        private double _lastSafeInternalTime1xSec = double.NegativeInfinity;
        private readonly List<PendingHoldRelease> _pendingMandatoryHoldReleases = new List<PendingHoldRelease>(8);
        private readonly List<VirtualKeyCode> _coachFrameDownKeys = new List<VirtualKeyCode>(8);
        private readonly List<int> _coachFrameDownSlots = new List<int>(8);
        private readonly List<string> _runTimingHeader = new List<string>(24);
        private readonly Queue<string> _runTimingTail = new Queue<string>(256);
        private int _runTimingTotalEvents;
        private const int MaxTailTimingEvents = 240;
        private static readonly System.Reflection.MethodInfo PlayerHoldMarginGetter =
            AccessTools.PropertyGetter(typeof(scrPlayer), "_holdMargin");

        private static double GetRequiredHoldMargin(scrController ctrl)
        {
            try
            {
                var p1 = ctrl?.playerOne;
                if (p1 != null && PlayerHoldMarginGetter != null)
                {
                    object val = PlayerHoldMarginGetter.Invoke(p1, null);
                    if (val is double d && d > 0.0 && d < 1.0)
                        return d;
                }
            }
            catch { }
            return 0.995;
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static bool ShouldDeferMandatoryHoldRelease(scrController ctrl, int holdTileIndex, double chartHoldEnd1xSec, double planetSong1x)
        {
            if (!IsFinite(planetSong1x) || !IsFinite(chartHoldEnd1xSec))
                return false;
            var currF = ctrl?.currFloor;
            if (currF == null || currF.seqID != holdTileIndex || currF.holdLength < 0)
                return false;
            // Safety timeout: never hang forever past +25ms after true chart hold tail if holdCompletion stalls
            if (planetSong1x >= chartHoldEnd1xSec + 0.025)
                return false;
            double reqMargin = GetRequiredHoldMargin(ctrl);
            double threshold = Math.Min(0.9995, reqMargin + 0.0005);
            return currF.holdCompletion < threshold;
        }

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
            public double ChartHoldEnd1xSec;
            public double PlannedTimeSec;
            public int SlotIndex;
            public int TileIndex;
            public int ActionIndex;
            public string KeyLabel;
            public HandSide Hand;
        }

        private struct PendingSendInputItem
        {
            public VirtualKeyCode Key;
            public bool IsDown;
            public int SlotIndex;
            public int TileIndex;
            public int ActionIndex;
            public string KeyLabel;
            public HandSide Hand;
            public double TargetTime1xSec;
            public double PlannedTimeSec;
            public bool IsMandatoryHold;
            public bool IsDeferredHoldRelease;
            public double DeferredPlanetSong1x;
            public float DeferredHoldCompletion;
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
            _lastSafeInternalTime1xSec = double.NegativeInfinity;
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
        public string OverrideLoadWarning => _overrideLoadWarning;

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

            if (Main.Settings.HasConfigErrors)
                return SimHandRunMode.CoachOverlayOnly;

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

        private bool ReleaseAllRuntimeInputs(double clockSec, bool invalidateScheduler)
        {
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(clockSec);
            bool allSendReleased = _sendInputDriver.ReleaseAllHeldKeys();
            if (!allSendReleased)
                ArmStuckReleaseRetry();
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();
            _hud?.ReleaseAllVisualHeld();
            if (invalidateScheduler)
                _scheduler.InvalidateAndReleaseAll(clockSec);
            return allSendReleased;
        }

        private bool ReseekCurrentPlanSafely(int targetTileSeq, double clockSec)
        {
            bool allReleased = ReleaseAllRuntimeInputs(clockSec, invalidateScheduler: false);
            var seek = _scheduler.SeekToTile(targetTileSeq, clockSec);
            _wasInsideHoldCheckpoint = seek.CheckpointInsideActiveHold;
            if (_wasInsideHoldCheckpoint)
            {
                SafeInternalDriver.SetActive(false);
                _sendInputDriver.DisarmForPause();
            }
            UpdateWarningMessage();
            if (!allReleased || _sendInputDriver.HasUnconfirmedReleasedKeys)
                _activeWarning = _sendInputDriver.TripReason;
            return allReleased && !_wasInsideHoldCheckpoint && !_sendInputDriver.HasUnconfirmedReleasedKeys;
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
                ReleaseAllRuntimeInputs(GetSafeProjectedClock(), invalidateScheduler: true);
                SafeInternalDriver.SetActive(false);
                _currentContext = null;
                _currentPlan = null;
                _wasInsideHoldCheckpoint = false;
                _activeWarning = _sendInputDriver.HasUnconfirmedReleasedKeys
                    ? _sendInputDriver.TripReason
                    : "等待关卡时间轴初始化完成...";
                return;
            }
            _currentContext = ctx;
            string legacyFp = ChartTimeline.ComputeLegacyV1Fingerprint(ctx.Timeline.Tiles, ctx.Timeline.BaseBpm);
            _currentChartOverrides = ModSettings.LoadChartOverrides(Main.ModDir, ctx.Timeline.ChartFingerprint, legacyFp, out _overrideLoadWarning);

            var plannerSettings = Main.Settings.BuildPlannerSettings(ctx.CurrentPlaybackSpeed, _currentChartOverrides);
            try
            {
                _currentPlan = _planner.Plan(ctx.Timeline, _activeLayout, plannerSettings, ctx.GameRules, ctx.KeyBudgetConfig);
            }
            catch (Exception ex)
            {
                ReleaseAllRuntimeInputs(GetSafeProjectedClock(), invalidateScheduler: true);
                SafeInternalDriver.SetActive(false);
                _currentPlan = null;
                _wasInsideHoldCheckpoint = false;
                _activeWarning = _sendInputDriver.HasUnconfirmedReleasedKeys
                    ? _sendInputDriver.TripReason
                    : ("指法规划异常，已禁止自动执行: " + ex.Message);
                Main.LogWarning("[SimHand] Planner failed during InvalidateAndRebuildPlan: " + ex);
                return;
            }
            _scheduler.MaxLateDispatchMs = Main.Settings.MaxLateDispatchMs;
            _scheduler.RewindDetectionEpsilonSec = 0.050;

            bool allReleased = ReleaseAllRuntimeInputs(GetSafeProjectedClock(), invalidateScheduler: false);

            int startSeq = GetNextHitTileSeq(ADOBase.controller);
            double nowProj = LiveChartExtractor.GetCurrentProjectedClockSec(ctx.CurrentPlaybackSpeed);
            double? safeNowProj = IsFinite(nowProj) ? nowProj : (double?)null;
            var seek = _scheduler.LoadPlan(_currentPlan, startSeq, safeNowProj);
            _wasInsideHoldCheckpoint = seek.CheckpointInsideActiveHold;
            if (_wasInsideHoldCheckpoint)
            {
                SafeInternalDriver.SetActive(false);
                _sendInputDriver.DisarmForPause();
            }
            _coachMatcher.Reset(_currentPlan, _activeLayout, startSeq);
            _hud?.ResetCounts();

            UpdateWarningMessage();
            if (!allReleased || _sendInputDriver.HasUnconfirmedReleasedKeys)
                _activeWarning = _sendInputDriver.TripReason;
        }

        public bool TryApplyChartOverrides(List<TileOverrideRule> candidateRules, out string statusMessage)
        {
            if (_currentContext == null)
            {
                statusMessage = "当前未加载关卡，无法保存覆写。";
                return false;
            }

            var safeRules = candidateRules != null
                ? new List<TileOverrideRule>(candidateRules)
                : new List<TileOverrideRule>();

            RefreshActiveLayout();
            var trialSettings = Main.Settings.BuildPlannerSettings(_currentContext.CurrentPlaybackSpeed, safeRules);
            FingeringPlan trialPlan;
            try
            {
                trialPlan = _planner.Plan(_currentContext.Timeline, _activeLayout, trialSettings, _currentContext.GameRules, _currentContext.KeyBudgetConfig);
            }
            catch (Exception ex)
            {
                statusMessage = "覆写试算失败（未写入磁盘）: " + ex.Message;
                Main.LogWarning("[SimHand] Rejecting chart override before save: " + ex);
                return false;
            }

            // Trial plan succeeded without throwing -> persist atomically; abort and retain old rules if disk write fails!
            if (!ModSettings.SaveChartOverrides(Main.ModDir, _currentContext.Timeline.ChartFingerprint, safeRules, out string saveErr))
            {
                statusMessage = "覆写写入磁盘失败（已保留原规则）: " + saveErr;
                return false;
            }

            _currentChartOverrides = safeRules;
            _overrideLoadWarning = null;
            InvalidateAndRebuildPlan(forceReplan: false);

            if (!trialPlan.CanAutoExecute)
            {
                string firstDiag = trialPlan.Diagnostics.Count > 0 ? trialPlan.Diagnostics[0].Message : "存在配置或物理冲突";
                statusMessage = $"覆写已保存，但产生 {trialPlan.Diagnostics.Count} 处冲突（已禁止自动执行）：{firstDiag}";
            }
            else
            {
                statusMessage = $"覆写已验证并生效（共 {_currentChartOverrides.Count} 条规则）。";
            }
            return true;
        }

        public void SaveCurrentChartOverridesAndRebuild()
        {
            TryApplyChartOverrides(_currentChartOverrides, out _);
        }

        private void ArmStuckReleaseRetry()
        {
            _stuckReleaseAutoRetriesRemaining = MaxStuckReleaseAutoRetries;
            _nextStuckReleaseRetryUnscaled = Time.unscaledTime + 0.25f;
        }

        public void EmergencyStopAll(string reason)
        {
            _activeWarning = reason;
            ResetClockTracking();
            SafeInternalDriver.ReleaseAllHeld(GetSafeProjectedClock());
            SafeInternalDriver.SetActive(false);
            _sendInputDriver.DisarmAndReleaseAll(reason);
            if (_sendInputDriver.HasUnconfirmedReleasedKeys)
            {
                _activeWarning = _sendInputDriver.TripReason;
                ArmStuckReleaseRetry();
            }
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();
            _hud?.ReleaseAllVisualHeld();
            _scheduler.InvalidateAndReleaseAll(GetSafeProjectedClock());
            Main.Log("[SimHand] EmergencyStopAll: " + reason);
        }

        public void TriggerEmergencyStopFromHotkey()
        {
            if (_lastEmergencyStopFrame == Time.frameCount)
                return;
            _lastEmergencyStopFrame = Time.frameCount;

            ModSettingsGui.CancelKeyCapture();
            const string stopMsg = "用户触发急停热键，已释放全部按键并切回纯提示。";
            EmergencyStopAll(stopMsg);
            if (Main.Settings.RunMode == SimHandRunMode.SafeInternal || Main.Settings.RunMode == SimHandRunMode.HardwareSendInput)
            {
                Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                Main.Settings.Save(Main.ModDir);
                InvalidateAndRebuildPlan(forceReplan: false);
                _activeWarning = _sendInputDriver.HasUnconfirmedReleasedKeys ? _sendInputDriver.TripReason : stopMsg;
            }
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
                _hud?.ReleaseAllVisualHeld();
                if (_sendInputDriver.HasUnconfirmedReleasedKeys)
                    ArmStuckReleaseRetry();

                if (wasActiveSendInput)
                {
                    Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                    Main.Settings.Save(Main.ModDir);
                    InvalidateAndRebuildPlan(forceReplan: false);
                    _activeWarning = _sendInputDriver.HasUnconfirmedReleasedKeys
                        ? _sendInputDriver.TripReason
                        : "窗口失焦：SendInput 已停止并切回纯提示模式（切回焦点不会自动续发）。";
                }
            }
        }

        private void Update()
        {
            HandleHotkeys();
            SafeInternalDriver.BeginFrame();

            // Limited automatic retry for any OS keys whose Win32 SendInput KEYUP previously failed
            if (_sendInputDriver.HasUnconfirmedReleasedKeys)
            {
                _activeWarning = _sendInputDriver.TripReason;
                if (_stuckReleaseAutoRetriesRemaining > 0 &&
                    Time.unscaledTime >= _nextStuckReleaseRetryUnscaled &&
                    _sendInputDriver.IsAdofaiForeground())
                {
                    _stuckReleaseAutoRetriesRemaining--;
                    _nextStuckReleaseRetryUnscaled = Time.unscaledTime + 0.25f;
                    if (_sendInputDriver.ReleaseAllHeldKeys(1))
                    {
                        _activeWarning = "此前未确认释放的按键已完成补发松键（请手动重新开启自动模式）。";
                        _hud?.ReleaseAllVisualHeld();
                    }
                }
            }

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
                    if (_sendInputDriver.HasUnconfirmedReleasedKeys)
                        ArmStuckReleaseRetry();
                    _jrpAdapter?.ReleaseAll();
                    _standaloneKvAdapter?.ReleaseAll();
                    _hud?.ReleaseAllVisualHeld();
                    _scheduler.InvalidateAndReleaseAll(GetSafeProjectedClock());
                }
                else if (_isPlayingLevel && inPlayerControl && _currentPlan != null)
                {
                    // Resume safely from current planet's TRUE next tile cursor
                    int seq = GetNextHitTileSeq(ctrl);
                    double clock = GetSafeProjectedClock();
                    bool canResumeAuto = ReseekCurrentPlanSafely(seq, clock);
                    if (canResumeAuto && GetEffectiveMode() == SimHandRunMode.HardwareSendInput && !_sendInputDriver.IsTripped)
                        _sendInputDriver.Arm();
                }
            }

            double speed = LiveChartExtractor.GetCurrentPlaybackSpeed();
            double projectedClock = LiveChartExtractor.GetCurrentProjectedClockSec(speed);
            SimHandRunMode mode = GetEffectiveMode();

            if (_isPlayingLevel && inPlayerControl && !paused && cond.hasSongStarted && _currentPlan != null)
            {
                if (!IsFinite(speed) || speed <= 0.05 || !IsFinite(projectedClock))
                {
                    HaltForNonFiniteRuntime("Update", speed, projectedClock);
                }
                else
                {
                    // Check if playback speed changed dynamically (including small 0.99f / 1.01f practice-speed steps!)
                    if (Math.Abs(speed - _currentPlan.PlaybackSpeed) > 1e-4)
                    {
                        InvalidateAndRebuildPlan(forceReplan: false);
                        mode = GetEffectiveMode();
                    }

                    if (_currentPlan == null)
                    {
                        SafeInternalDriver.SetActive(false);
                    }
                    else if (mode == SimHandRunMode.CoachOverlayOnly)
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
            }
            else
            {
                SafeInternalDriver.SetActive(false);
            }

            int curSeq = GetCurrentStandingSeq(ctrl);
            double hudClock = IsFinite(projectedClock) ? projectedClock : 0.0;
            _hud?.UpdateHudFrame(Main.Settings, mode, hudClock, curSeq, _currentPlan, _scheduler, _coachMatcher, _activeWarning);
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
            if (!IsFinite(speed) || speed <= 0.05)
            {
                HaltForNonFiniteRuntime("UpdateInputSpeed", speed, double.NaN);
                return;
            }
            if (Math.Abs(speed - _currentPlan.PlaybackSpeed) > 1e-4)
            {
                InvalidateAndRebuildPlan(forceReplan: false);
                if (_currentPlan == null)
                {
                    SafeInternalDriver.SetActive(false);
                    return;
                }
                mode = GetEffectiveMode();
                if (mode != SimHandRunMode.SafeInternal && mode != SimHandRunMode.HardwareSendInput)
                {
                    SafeInternalDriver.SetActive(false);
                    return;
                }
            }

            double projectedClock = LiveChartExtractor.GetCurrentProjectedClockSec(speed);
            if (!IsFinite(projectedClock))
            {
                HaltForNonFiniteRuntime("UpdateInputClock", speed, projectedClock);
                return;
            }
            StepAutoDemo(mode, projectedClock);
        }

        private void HaltForNonFiniteRuntime(string source, double speed, double projectedClock)
        {
            ReleaseAllRuntimeInputs(0.0, invalidateScheduler: true);
            SafeInternalDriver.SetActive(false);
            _sendInputDriver.DisarmForPause();
            _activeWarning = "检测到非有限倍速或运行时钟（NaN/Infinity），已停止自动执行并释放全部按键。";
            AppendTimingEvent($"[NONFINITE:{source}] Speed={speed} ProjClock={projectedClock} -> halted & released all keys");
        }

        private void StepAutoDemo(SimHandRunMode mode, double projectedClock)
        {
            _lastAutoStepFrame = Time.frameCount;
            if (!IsFinite(projectedClock))
            {
                HaltForNonFiniteRuntime("StepAutoDemo", _currentPlan?.PlaybackSpeed ?? double.NaN, projectedClock);
                return;
            }
            if (Main.Settings.HasConfigErrors || !IsFinite(Main.Settings.MaxLateDispatchMs) || Main.Settings.MaxLateDispatchMs < 0.0)
            {
                ReleaseAllRuntimeInputs(projectedClock, invalidateScheduler: true);
                SafeInternalDriver.SetActive(false);
                _sendInputDriver.DisarmForPause();
                UpdateWarningMessage();
                return;
            }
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
            if (!useSafeInternal)
            {
                if (_sendInputDriver.HasUnconfirmedReleasedKeys)
                {
                    _activeWarning = _sendInputDriver.TripReason;
                    return;
                }
                if (!_sendInputDriver.IsArmed && !_sendInputDriver.IsTripped && _sendInputDriver.IsAdofaiForeground())
                    _sendInputDriver.Arm();
            }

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
                bool canContinueAuto = ReseekCurrentPlanSafely(reseekSeq, projectedClock);
                _lastRawProjectedClock = projectedClock;
                if (!canContinueAuto)
                    return;
            }
            _lastRawProjectedClock = projectedClock;

            double rawDt = Time.unscaledDeltaTime;
            double safeDt = (IsFinite(rawDt) && rawDt >= 0.0) ? rawDt : 0.0;
            double leadSec = (useSafeInternal && asyncActive)
                ? 0.0
                : Math.Min(0.010, 0.5 * safeDt);
            double rawStepClock = projectedClock + leadSec;
            double stepClock = double.IsNaN(_lastStepClock) ? rawStepClock : Math.Max(_lastStepClock, rawStepClock);
            _lastStepClock = stepClock;
            double effectiveLeadMs = Math.Max(0.0, (stepClock - projectedClock) * 1000.0);

            var sendItems = !useSafeInternal ? new List<PendingSendInputItem>(8) : null;
            float minFlashSec = GetSafeMinFlashSec();

            // Flush any mandatory hold releases that waited 1 frame for scrPlanet.Update() to update currFloor.holdCompletion >= _holdMargin!
            if (_pendingMandatoryHoldReleases.Count > 0)
            {
                double planetSong1x = ADOBase.conductor != null ? ADOBase.conductor.songposition_minusi : LiveChartExtractor.GetLiveSongPosition1xSec();
                var ctrl = ADOBase.controller;
                var currF = ctrl != null ? ctrl.currFloor : null;

                for (int i = _pendingMandatoryHoldReleases.Count - 1; i >= 0; i--)
                {
                    var pr = _pendingMandatoryHoldReleases[i];
                    if (!ShouldDeferMandatoryHoldRelease(ctrl, pr.TileIndex, pr.ChartHoldEnd1xSec, planetSong1x))
                    {
                        _pendingMandatoryHoldReleases.RemoveAt(i);
                        float compVal = currF != null ? currF.holdCompletion : -1f;
                        if (useSafeInternal)
                        {
                            double emit1x = Math.Max(pr.TargetTime1xSec, _lastSafeInternalTime1xSec);
                            DispatchSafeInternalRelease(pr.PhysicalKey, emit1x, pr.PlannedTimeSec, projectedClock, pr.SlotIndex, minFlashSec);
                            AppendTimingEvent($"[HOLD-UP] Tile#{pr.TileIndex} Key={pr.KeyLabel} Plan1x={emit1x * 1000:F2}ms Tail1x={pr.ChartHoldEnd1xSec * 1000:F2}ms PlanetSong1x={planetSong1x * 1000:F2}ms Comp={compVal:F3}");
                        }
                        else
                        {
                            sendItems.Add(new PendingSendInputItem
                            {
                                Key = pr.PhysicalKey,
                                IsDown = false,
                                SlotIndex = pr.SlotIndex,
                                TileIndex = pr.TileIndex,
                                ActionIndex = pr.ActionIndex,
                                KeyLabel = pr.KeyLabel,
                                Hand = pr.Hand,
                                TargetTime1xSec = pr.TargetTime1xSec,
                                PlannedTimeSec = pr.PlannedTimeSec,
                                IsMandatoryHold = true,
                                IsDeferredHoldRelease = true,
                                DeferredPlanetSong1x = planetSong1x,
                                DeferredHoldCompletion = compVal
                            });
                        }
                    }
                }
            }

            // Pass lead-compensated stepClock for due check, and UNCOMPENSATED projectedClock as actualClockSec so
            // DispatchedTimeSec & MaxLateDispatchMs strictly reflect real song clock without hiding lead bias!
            var dueEvents = _scheduler.Step(stepClock, enforceAutoExecutableGate: true, actualClockSec: projectedClock);

            foreach (var ev in dueEvents)
            {
                if (ev.Status == DispatchStatus.BlockedInfeasible || ev.Status == DispatchStatus.DroppedLate)
                {
                    AppendTimingEvent($"[SKIP:{ev.Status}] Tile#{ev.SourceEvent.TileIndex} {ev.SourceEvent.Kind} Key={ev.SourceEvent.KeyLabel} Plan1x={ev.SourceEvent.TargetTime1xSec * 1000:F1}ms CurProj={projectedClock * 1000:F1}ms");
                    continue;
                }

                bool pressed = ev.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown;
                var vk = ev.SourceEvent.PhysicalKey;

                // If a new KeyDown reuses a key whose mandatory hold release is still queued, force-flush that release FIRST
                // so KeyUp can never fire AFTER the new KeyDown!
                if (pressed && _pendingMandatoryHoldReleases.Count > 0)
                {
                    for (int i = _pendingMandatoryHoldReleases.Count - 1; i >= 0; i--)
                    {
                        if (_pendingMandatoryHoldReleases[i].PhysicalKey == vk)
                        {
                            var pr = _pendingMandatoryHoldReleases[i];
                            _pendingMandatoryHoldReleases.RemoveAt(i);
                            if (useSafeInternal)
                            {
                                double emit1x = Math.Min(ev.SourceEvent.TargetTime1xSec, Math.Max(pr.TargetTime1xSec, _lastSafeInternalTime1xSec));
                                DispatchSafeInternalRelease(pr.PhysicalKey, emit1x, pr.PlannedTimeSec, projectedClock, pr.SlotIndex, minFlashSec);
                            }
                            else
                            {
                                sendItems.Add(new PendingSendInputItem
                                {
                                    Key = pr.PhysicalKey,
                                    IsDown = false,
                                    SlotIndex = pr.SlotIndex,
                                    TileIndex = pr.TileIndex,
                                    ActionIndex = pr.ActionIndex,
                                    KeyLabel = pr.KeyLabel,
                                    Hand = pr.Hand,
                                    TargetTime1xSec = pr.TargetTime1xSec,
                                    PlannedTimeSec = pr.PlannedTimeSec,
                                    IsMandatoryHold = true
                                });
                            }
                        }
                    }
                }

                // For mandatory Hold KeyUp, ensure scrPlanet.Update() has already advanced THIS hold tile's holdCompletion >= _holdMargin
                // (prevents premature release death in UpdateHoldBehavior, especially on long holds where _holdMargin > 0.95!).
                if (!pressed && ev.SourceEvent.IsMandatoryHold)
                {
                    double planetSong1x = ADOBase.conductor != null ? ADOBase.conductor.songposition_minusi : LiveChartExtractor.GetLiveSongPosition1xSec();
                    double chartHoldEnd1x = ev.SourceEvent.ChartHoldEnd1xSec ?? ev.SourceEvent.TargetTime1xSec;
                    if (ShouldDeferMandatoryHoldRelease(ADOBase.controller, ev.SourceEvent.TileIndex, chartHoldEnd1x, planetSong1x))
                    {
                        _pendingMandatoryHoldReleases.Add(new PendingHoldRelease
                        {
                            PhysicalKey = vk,
                            TargetTime1xSec = ev.SourceEvent.TargetTime1xSec,
                            ChartHoldEnd1xSec = chartHoldEnd1x,
                            PlannedTimeSec = ev.PlannedTimeSec,
                            SlotIndex = ev.SourceEvent.SlotIndex,
                            TileIndex = ev.SourceEvent.TileIndex,
                            ActionIndex = ev.SourceEvent.ActionIndex,
                            KeyLabel = ev.SourceEvent.KeyLabel,
                            Hand = ev.SourceEvent.Hand
                        });
                        continue;
                    }
                }

                if (useSafeInternal)
                {
                    if (pressed)
                    {
                        double emit1x = ev.SourceEvent.TargetTime1xSec;
                        SafeInternalDriver.EmitPress(vk, emit1x, ev.PlannedTimeSec, projectedClock);
                        if (IsFinite(emit1x) && emit1x > _lastSafeInternalTime1xSec)
                            _lastSafeInternalTime1xSec = emit1x;
                        _coachMatcher.RecordSimulatedPress();
                        _hud?.NotifyKeyEdge(ev.SourceEvent.SlotIndex, true, minFlashSec, Main.Settings.EnableHudRain);
                        if (Main.Settings.EnableJipperResourcePackBridge)
                        {
                            _jrpAdapter?.EnsureBound();
                            _jrpAdapter?.OnVirtualKeyEdge(vk, true);
                        }
                        if (Main.Settings.EnableStandaloneKeyViewerBridge)
                            _standaloneKvAdapter?.OnVirtualKeyEdge(vk, true);

                        double liveSong1x = LiveChartExtractor.GetLiveSongPosition1xSec();
                        double err1xMs = (liveSong1x - ev.SourceEvent.TargetTime1xSec) * 1000.0;
                        string leadInfo = effectiveLeadMs > 0.01 ? $" Lead={effectiveLeadMs:F2}ms" : "";
                        string extra = (asyncActive && _runTimingTotalEvents < 12) ? $" | {SafeInternalDriver.LastEnqueueDebugInfo}" : "";
                        AppendTimingEvent($"[DOWN] Tile#{ev.SourceEvent.TileIndex} Key={ev.SourceEvent.KeyLabel}({ev.SourceEvent.Hand}) Plan1x={ev.SourceEvent.TargetTime1xSec * 1000:F2}ms Live1x={liveSong1x * 1000:F2}ms Diff={err1xMs:+0.00;-0.00}ms{leadInfo} Hold={ev.SourceEvent.IsMandatoryHold} Mode={mode}{extra}");
                    }
                    else
                    {
                        DispatchSafeInternalRelease(vk, ev.SourceEvent.TargetTime1xSec, ev.PlannedTimeSec, projectedClock, ev.SourceEvent.SlotIndex, minFlashSec);
                    }
                }
                else
                {
                    // Defer accounting, HUD lighting, and [DOWN] logging until Win32 SendInput confirms actual delivery!
                    sendItems.Add(new PendingSendInputItem
                    {
                        Key = vk,
                        IsDown = pressed,
                        SlotIndex = ev.SourceEvent.SlotIndex,
                        TileIndex = ev.SourceEvent.TileIndex,
                        ActionIndex = ev.SourceEvent.ActionIndex,
                        KeyLabel = ev.SourceEvent.KeyLabel,
                        Hand = ev.SourceEvent.Hand,
                        TargetTime1xSec = ev.SourceEvent.TargetTime1xSec,
                        PlannedTimeSec = ev.PlannedTimeSec,
                        IsMandatoryHold = ev.SourceEvent.IsMandatoryHold
                    });
                }
            }

            if (sendItems != null && sendItems.Count > 0)
            {
                var sendBatch = new List<(VirtualKeyCode, bool)>(sendItems.Count);
                for (int i = 0; i < sendItems.Count; i++)
                    sendBatch.Add((sendItems[i].Key, sendItems[i].IsDown));

                var res = _sendInputDriver.DispatchBatch(sendBatch);
                int sentCount = (int)Math.Min(res.Sent, (uint)sendItems.Count);
                double liveSong1x = LiveChartExtractor.GetLiveSongPosition1xSec();
                string leadInfo = effectiveLeadMs > 0.01 ? $" Lead={effectiveLeadMs:F2}ms" : "";

                // Account ONLY the exact prefix actually accepted by Win32 SendInput!
                for (int i = 0; i < sentCount; i++)
                {
                    var item = sendItems[i];
                    _hud?.NotifyKeyEdge(item.SlotIndex, item.IsDown, minFlashSec, Main.Settings.EnableHudRain);
                    if (item.IsDown)
                    {
                        _coachMatcher.RecordSimulatedPress();
                        double err1xMs = (liveSong1x - item.TargetTime1xSec) * 1000.0;
                        AppendTimingEvent($"[DOWN] Tile#{item.TileIndex} Key={item.KeyLabel}({item.Hand}) Plan1x={item.TargetTime1xSec * 1000:F2}ms Live1x={liveSong1x * 1000:F2}ms Diff={err1xMs:+0.00;-0.00}ms{leadInfo} Hold={item.IsMandatoryHold} Mode={mode} Sent={i + 1}/{sendItems.Count}");
                    }
                    else if (item.IsDeferredHoldRelease)
                    {
                        AppendTimingEvent($"[HOLD-UP] Tile#{item.TileIndex} Key={item.KeyLabel} Plan1x={item.TargetTime1xSec * 1000:F2}ms PlanetSong1x={item.DeferredPlanetSong1x * 1000:F2}ms Comp={item.DeferredHoldCompletion:F3}");
                    }
                }

                // Mark any rejected/unsent items as SendFailed in scheduler & timing log (never over-report!)
                for (int i = sentCount; i < sendItems.Count; i++)
                {
                    var item = sendItems[i];
                    _scheduler.MarkSendFailed(item.ActionIndex, item.IsDown);
                    string kindStr = item.IsDown ? "KeyDown" : "KeyUp";
                    AppendTimingEvent($"[SEND-REJECTED] Tile#{item.TileIndex} {kindStr} Key={item.KeyLabel}({item.Hand}) Plan1x={item.TargetTime1xSec * 1000:F2}ms TempPause={res.IsTemporaryPause} Reason={res.FailureReason}");
                }

                if (!res.Succeeded)
                {
                    _activeWarning = res.FailureReason;
                    _hud?.ReleaseAllVisualHeld();
                    AppendTimingEvent($"[SEND-ERR] Sent={sentCount}/{sendItems.Count} TempPause={res.IsTemporaryPause} Reason={res.FailureReason}");
                    if (_sendInputDriver.HasUnconfirmedReleasedKeys)
                        ArmStuckReleaseRetry();

                    if (!res.IsTemporaryPause)
                    {
                        Main.Settings.RunMode = SimHandRunMode.CoachOverlayOnly;
                        Main.Settings.Save(Main.ModDir);
                        InvalidateAndRebuildPlan(forceReplan: false);
                        _activeWarning = _sendInputDriver.HasUnconfirmedReleasedKeys ? _sendInputDriver.TripReason : res.FailureReason;
                    }
                }
            }
        }

        private float GetSafeMinFlashSec()
        {
            double flashMs = (Main.Settings != null && IsFinite(Main.Settings.MinVisualFlashMs) && Main.Settings.MinVisualFlashMs >= 0.0)
                ? Math.Min(Main.Settings.MinVisualFlashMs, 500.0)
                : 45.0;
            return (float)(flashMs / 1000.0);
        }

        private void DispatchSafeInternalRelease(VirtualKeyCode vk, double targetTime1xSec, double plannedTimeSec, double projectedClock, int slotIndex, float minFlashSec)
        {
            SafeInternalDriver.EmitRelease(vk, targetTime1xSec, plannedTimeSec, projectedClock);
            if (IsFinite(targetTime1xSec) && targetTime1xSec > _lastSafeInternalTime1xSec)
                _lastSafeInternalTime1xSec = targetTime1xSec;
            _hud?.NotifyKeyEdge(slotIndex, false, minFlashSec, Main.Settings.EnableHudRain);
            if (Main.Settings.EnableJipperResourcePackBridge)
            {
                _jrpAdapter?.EnsureBound();
                _jrpAdapter?.OnVirtualKeyEdge(vk, false);
            }
            if (Main.Settings.EnableStandaloneKeyViewerBridge)
                _standaloneKvAdapter?.OnVirtualKeyEdge(vk, false);
        }

        private void PollRealPlayerKeysForCoach(double projectedClock)
        {
            if (_activeLayout == null || !IsFinite(projectedClock)) return;
            float minFlashSec = GetSafeMinFlashSec();

            _coachFrameDownKeys.Clear();
            _coachFrameDownSlots.Clear();

            for (int slot = 0; slot < 16; slot++)
            {
                var vk = _activeLayout.Slots[slot].PhysicalKey;
                var kc = KeyCodeBridge.ToUnityKeyCode(vk);
                if (kc == KeyCode.None) continue;

                if (UnityEngine.Input.GetKeyDown(kc))
                {
                    _hud?.NotifyKeyEdge(slot, true, minFlashSec, Main.Settings.EnableHudRain);
                    _coachFrameDownKeys.Add(vk);
                    _coachFrameDownSlots.Add(slot);
                }
                if (UnityEngine.Input.GetKeyUp(kc))
                {
                    _hud?.NotifyKeyEdge(slot, false, minFlashSec, Main.Settings.EnableHudRain);
                }
            }

            if (_coachFrameDownKeys.Count > 0)
            {
                var feedbacks = _coachMatcher.RecordRealPlayerFramePresses(_coachFrameDownKeys, projectedClock);
                for (int i = 0; i < feedbacks.Count && i < _coachFrameDownSlots.Count; i++)
                {
                    if (feedbacks[i].Matched)
                        _hud?.NotifyCoachPlayerFeedback(_coachFrameDownSlots[i], feedbacks[i].ExactKeyMatched);
                }
            }
        }

        private void HandleHotkeys()
        {
            // Emergency stop ALWAYS takes precedence — even during 16K key-capture mode!
            if (Main.Settings.HotkeyEmergencyStop != KeyCode.None && UnityEngine.Input.GetKeyDown(Main.Settings.HotkeyEmergencyStop))
            {
                TriggerEmergencyStopFromHotkey();
                return;
            }

            if (ModSettingsGui.IsCapturingKey)
                return;

            bool ctrlShift = (UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl))
                          && (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift));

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
            if (Main.Settings != null && Main.Settings.HasConfigErrors)
            {
                var firstErr = Main.Settings.ValidateModSettings().Find(i => i.IsError);
                _activeWarning = $"配置存在异常数值（已禁止自动执行，仅保留提示）：{firstErr?.Message ?? "请检查 settings.json"}";
                return;
            }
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
            if (_currentPlan != null && !_currentPlan.CanAutoExecute)
            {
                string firstMsg = "存在配置错误";
                for (int i = 0; i < _currentPlan.ConfigIssues.Count; i++)
                {
                    if (_currentPlan.ConfigIssues[i].IsError)
                    {
                        firstMsg = _currentPlan.ConfigIssues[i].Message;
                        break;
                    }
                }
                _activeWarning = $"计划配置校验未通过（已禁止自动执行）：{firstMsg}";
                return;
            }
            if (_currentPlan != null && _currentPlan.UnsupportedSegments.Count > 0)
            {
                _activeWarning = $"含 {_currentPlan.UnsupportedSegments.Count} 段自由拍（FreeRoam），入段时请手动操作。";
                return;
            }
            if (Main.Settings != null && !string.IsNullOrEmpty(Main.Settings.LoadWarning))
            {
                _activeWarning = Main.Settings.LoadWarning;
                return;
            }
            if (!string.IsNullOrEmpty(_overrideLoadWarning))
            {
                _activeWarning = _overrideLoadWarning;
                return;
            }
            _activeWarning = "";
        }

        private double GetSafeProjectedClock()
        {
            double sp = LiveChartExtractor.GetCurrentPlaybackSpeed();
            if (!IsFinite(sp) || sp <= 0.05) sp = 1.0;
            double clk = LiveChartExtractor.GetCurrentProjectedClockSec(sp);
            return IsFinite(clk) ? clk : 0.0;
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
            if (_sendInputDriver.HasUnconfirmedReleasedKeys)
                ArmStuckReleaseRetry();
            _jrpAdapter?.ReleaseAll();
            _standaloneKvAdapter?.ReleaseAll();
            _hud?.ReleaseAllVisualHeld();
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
            double callbackObsProjectedSec = LiveChartExtractor.GetCurrentProjectedClockSec(speed);
            double callbackObs1x = LiveChartExtractor.GetLiveSongPosition1xSec();
            double obsDiffMs = (callbackObs1x - targetFloor.entryTime) * 1000.0;

            // Derive true judged input offset strictly from ADOFAI's own judged planet angle (matching scrController.UpdateHitErrorMeter IL).
            // When unavailable (e.g. midspin / missing planet / invalid BPM / out-of-range angle), leave Clock 3 as Unknown (null)
            // instead of substituting callback execution time!
            double? trueJudgedProjectedSec = null;
            double? trueJudgedErrMs = null;
            try
            {
                var cond = ADOBase.conductor;
                bool isMidspin = hitFloor.midSpin || (player != null && player.midspinInfiniteMargin);
                if (!isMidspin && priorChosenPlanet != null && cond != null && cond.bpm > 1e-3f)
                {
                    double rawDiffRad = priorChosenPlanet.cachedAngle - priorChosenPlanet.targetExitAngle;
                    if (hitFloor.isCCW) rawDiffRad = -rawDiffRad;
                    if (!double.IsNaN(rawDiffRad) && !double.IsInfinity(rawDiffRad) && Math.Abs(rawDiffRad) < Math.PI)
                    {
                        // Early -> rawDiffRad > 0 -> signedLateRad < 0; Late -> rawDiffRad < 0 -> signedLateRad > 0
                        double signedLateRad = -rawDiffRad;
                        double effectiveBpm = cond.bpm * (hitFloor.speed > 1e-4f ? hitFloor.speed : 1.0) * speed;
                        if (effectiveBpm > 1e-3)
                        {
                            double secPerRad = (60.0 / effectiveBpm) / Math.PI;
                            double judgedOffsetSec = signedLateRad * secPerRad;
                            trueJudgedErrMs = judgedOffsetSec * 1000.0;
                            trueJudgedProjectedSec = (targetFloor.entryTime / speed) + judgedOffsetSec;
                        }
                    }
                }
            }
            catch { }

            string marginStr = "Unknown";
            try
            {
                if (player != null && player.marginTracker != null && player.marginTracker.lastAddedHitMargin.HasValue)
                    marginStr = player.marginTracker.lastAddedHitMargin.Value.ToString();
            }
            catch { }
            string judgedErrStr = trueJudgedErrMs.HasValue ? $"{trueJudgedErrMs.Value:+0.00;-0.00}ms" : "Unknown";
            AppendTimingEvent($"[JUDGED] TargetTile#{targetFloor.seqID}(from#{hitFloor.seqID}) Margin={marginStr} Entry1x={targetFloor.entryTime * 1000:F2}ms AngleEstErr={judgedErrStr} | CallbackObs1x={callbackObs1x * 1000:F2}ms (ObsDiff={obsDiffMs:+0.00;-0.00}ms)");

            // Binary-search hits belonging to this target tile and record BOTH true judged input timestamp (or null=Unknown)
            // and separate callback observation timestamp (handles Multitap tiles too!)
            int firstIdx = FindFirstHitIndexAtOrAfter(_currentPlan.Hits, targetFloor.seqID);
            for (int i = firstIdx; i < _currentPlan.Hits.Count && _currentPlan.Hits[i].TileIndex == targetFloor.seqID; i++)
            {
                if (_scheduler.RecordGameJudgmentObservation(_currentPlan.Hits[i].ActionIndex, trueJudgedProjectedSec, callbackObsProjectedSec))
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
