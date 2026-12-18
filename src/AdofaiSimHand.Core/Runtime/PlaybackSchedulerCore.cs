using System;
using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;

namespace AdofaiSimHand.Core.Runtime
{
    public enum DispatchStatus
    {
        Dispatched = 0,
        DroppedLate = 1,
        BlockedInfeasible = 2,
        EmergencyReleased = 3,
        SendFailed = 4
    }

    public sealed class DispatchedKeyEvent
    {
        public int GenerationId { get; init; }
        public ScheduledKeyEvent SourceEvent { get; init; }
        public DispatchStatus Status { get; internal set; }
        /// <summary>Clock 1: Theoretical planned target time (seconds).</summary>
        public double PlannedTimeSec { get; init; }
        /// <summary>Clock 2: Actual host dispatch time without lead-compensation bias (seconds).</summary>
        public double DispatchedTimeSec { get; init; }
        /// <summary>Song clock when the game's hit callback ran (distinct from judged input timestamp; null if not observed).</summary>
        public double? CallbackObservedTimeSec { get; set; }
        /// <summary>Clock 3: Game-judged input timestamp (null = Unknown when not derivable from game judgment data).</summary>
        public double? GameJudgedTimeSec { get; set; }

        public double DispatchLatenessMs => (DispatchedTimeSec - PlannedTimeSec) * 1000.0;
        public double? CallbackObservedOffsetMs => CallbackObservedTimeSec.HasValue
            ? (CallbackObservedTimeSec.Value - PlannedTimeSec) * 1000.0
            : (double?)null;
        public double? GameJudgedOffsetMs => GameJudgedTimeSec.HasValue
            ? (GameJudgedTimeSec.Value - PlannedTimeSec) * 1000.0
            : (double?)null;
    }

    public sealed class SeekResult
    {
        public int GenerationId { get; init; }
        public int StartTileIndex { get; init; }
        public int NextEventIndex { get; init; }
        public bool CheckpointInsideActiveHold { get; init; }
        public int ActiveHoldTileIndex { get; init; } = -1;
        public bool RejectedInvalidTiming { get; init; }
        public string RejectionReason { get; init; }
        public IReadOnlyList<DispatchedKeyEvent> EmergencyReleases { get; init; } = Array.Empty<DispatchedKeyEvent>();
    }

    public sealed class SchedulerTelemetrySummary
    {
        public int GenerationId { get; init; }
        public int DispatchedKeyDowns { get; init; }
        public int DispatchedKeyUps { get; init; }
        public int SendFailedKeyDownCount { get; init; }
        public int DroppedLateCount { get; init; }
        public int BlockedInfeasibleCount { get; init; }
        public int DuplicateActionDownCount { get; init; }
        public int OutOfOrderEventCount { get; init; }
        public double DispatchAbsErrorP95Ms { get; init; }
        public double DispatchAbsErrorMaxMs { get; init; }
        public int KnownGameJudgmentCount { get; init; }
        public int UnknownGameJudgmentCount { get; init; }
        public double? GameJudgedAbsErrorP95Ms { get; init; }
        public double? GameJudgedAbsErrorMaxMs { get; init; }
    }

    public sealed class TabubFocusWindow
    {
        public int CurrentTabubId { get; init; } = -1;
        public int NextTabubId { get; init; } = -1;
        public IReadOnlyList<PlannedHit> CurrentTabubHits { get; init; } = Array.Empty<PlannedHit>();
        public IReadOnlyList<PlannedHit> NextTabubHits { get; init; } = Array.Empty<PlannedHit>();
        public bool IsDenseSection { get; init; }
    }

    /// <summary>
    /// Deterministic, Unity-free cursor-driven event scheduler.
    /// Avoids (prevTime, currTime] boundary skips (0 ms / checkpoint 170 ms hits always trigger exactly once),
    /// enforces KeyUp before KeyDown at identical timestamps, invalidates stale queues on pause/rewind/seek,
    /// caps late dispatches cleanly, and separates Planned / Dispatched / GameJudged timestamps.
    /// </summary>
    public sealed class PlaybackSchedulerCore
    {
        private FingeringPlan _plan;
        private int _nextEventIndex;
        private int _generationId;
        private double _lastClockSec = double.NaN;
        private bool _isActive;

        /// <summary>Maximum allowed lateness (ms) for dispatching a KeyDown. 0 disables dropping.</summary>
        public double MaxLateDispatchMs { get; set; } = 45.0;

        /// <summary>Clock backward jump threshold (seconds) that triggers automatic stale-queue invalidation.</summary>
        public double RewindDetectionEpsilonSec { get; set; } = 0.005;

        private readonly Dictionary<VirtualKeyCode, ScheduledKeyEvent> _heldKeys = new Dictionary<VirtualKeyCode, ScheduledKeyEvent>();
        private readonly HashSet<int> _skippedOrBlockedActions = new HashSet<int>();
        private readonly HashSet<int> _dispatchedDownActions = new HashSet<int>();
        private readonly List<DispatchedKeyEvent> _telemetryLog = new List<DispatchedKeyEvent>();
        private double _lastDispatchedPlannedTime = double.NegativeInfinity;
        private int _duplicateActionDowns;
        private int _outOfOrderEvents;
        private int _telemetryRevision;
        private int _cachedSummaryRevision = -1;
        private SchedulerTelemetrySummary _cachedSummary;

        public FingeringPlan CurrentPlan => _plan;
        public int GenerationId => _generationId;
        public int NextEventIndex => _nextEventIndex;
        public bool IsActive => _isActive;
        public IReadOnlyCollection<VirtualKeyCode> ActiveHeldKeys => _heldKeys.Keys;
        public IReadOnlyList<DispatchedKeyEvent> TelemetryLog => _telemetryLog;

        public SeekResult LoadPlan(FingeringPlan plan, int startTileIndex = 0, double? startClockSec = null)
        {
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            return SeekToTile(startTileIndex, startClockSec);
        }

        public SeekResult SeekToTile(int startTileIndex, double? startClockSec = null)
        {
            double releaseClock = (startClockSec.HasValue && PlannerSettings.IsFinite(startClockSec.Value))
                ? startClockSec.Value
                : GetSafeFallbackClockSec();
            var emergency = InvalidateAndReleaseAll(releaseClock);
            _telemetryLog.Clear();
            _telemetryRevision++;
            _skippedOrBlockedActions.Clear();
            _dispatchedDownActions.Clear();
            _lastDispatchedPlannedTime = double.NegativeInfinity;
            _duplicateActionDowns = 0;
            _outOfOrderEvents = 0;

            if (startClockSec.HasValue && !PlannerSettings.IsFinite(startClockSec.Value))
            {
                _nextEventIndex = 0;
                _isActive = false;
                return new SeekResult
                {
                    GenerationId = _generationId,
                    StartTileIndex = startTileIndex,
                    NextEventIndex = 0,
                    RejectedInvalidTiming = true,
                    RejectionReason = "Non-finite startClockSec",
                    EmergencyReleases = emergency
                };
            }

            if (_plan == null || _plan.Events == null || _plan.Events.Count == 0)
            {
                _nextEventIndex = 0;
                _isActive = false;
                return new SeekResult
                {
                    GenerationId = _generationId,
                    StartTileIndex = startTileIndex,
                    NextEventIndex = 0,
                    EmergencyReleases = emergency
                };
            }

            if (!HasOnlyFiniteTimings(_plan, out string timingRejectReason))
            {
                _nextEventIndex = 0;
                _isActive = false;
                return new SeekResult
                {
                    GenerationId = _generationId,
                    StartTileIndex = startTileIndex,
                    NextEventIndex = 0,
                    RejectedInvalidTiming = true,
                    RejectionReason = timingRejectReason,
                    EmergencyReleases = emergency
                };
            }

            // Detect whether checkpoint falls strictly inside a mandatory hold started BEFORE startTileIndex.
            double resumeTimeSec = startClockSec ?? FindTileStartTimeSec(startTileIndex);
            bool insideHold = false;
            int holdTile = -1;
            foreach (var h in _plan.Hits)
            {
                if (h.IsMandatoryHold && h.TileIndex < startTileIndex &&
                    h.PressTimeSec < resumeTimeSec - 1e-4 && h.ReleaseTimeSec > resumeTimeSec + 1e-4)
                {
                    insideHold = true;
                    holdTile = h.TileIndex;
                    break;
                }
            }

            // Position cursor at the FIRST event with TileIndex >= startTileIndex (and if startClockSec given,
            // do NOT drop boundary events whose TargetTimeSec == startClockSec!).
            int idx = _plan.Events.Count;
            for (int i = 0; i < _plan.Events.Count; i++)
            {
                var ev = _plan.Events[i];
                if (ev.TileIndex >= startTileIndex)
                {
                    idx = i;
                    break;
                }
            }

            _nextEventIndex = idx;
            _lastClockSec = double.NaN;
            _isActive = true;

            return new SeekResult
            {
                GenerationId = _generationId,
                StartTileIndex = startTileIndex,
                NextEventIndex = _nextEventIndex,
                CheckpointInsideActiveHold = insideHold,
                ActiveHoldTileIndex = holdTile,
                EmergencyReleases = emergency
            };
        }

        public IReadOnlyList<DispatchedKeyEvent> InvalidateAndReleaseAll(double currentClockSec)
        {
            double safeClock = PlannerSettings.IsFinite(currentClockSec)
                ? currentClockSec
                : GetSafeFallbackClockSec();
            _generationId++;
            _telemetryRevision++;
            _isActive = false;
            _lastClockSec = double.NaN;

            if (_heldKeys.Count == 0)
                return Array.Empty<DispatchedKeyEvent>();

            var releases = new List<DispatchedKeyEvent>(_heldKeys.Count);
            foreach (var kv in _heldKeys.ToList())
            {
                var downEv = kv.Value;
                var synthUp = new ScheduledKeyEvent
                {
                    EventId = -1,
                    ActionIndex = downEv.ActionIndex,
                    TileIndex = downEv.TileIndex,
                    ChordGroupId = downEv.ChordGroupId,
                    TabubId = downEv.TabubId,
                    Kind = ScheduledKeyEventKind.KeyUp,
                    TargetTimeSec = safeClock,
                    TargetTime1xSec = PlannerSettings.IsFinite(downEv.TargetTime1xSec) ? downEv.TargetTime1xSec : safeClock,
                    Hand = downEv.Hand,
                    SlotIndex = downEv.SlotIndex,
                    PhysicalKey = downEv.PhysicalKey,
                    KeyLabel = downEv.KeyLabel,
                    Actuator = downEv.Actuator,
                    IsExecutable = true
                };
                releases.Add(new DispatchedKeyEvent
                {
                    GenerationId = _generationId,
                    SourceEvent = synthUp,
                    Status = DispatchStatus.EmergencyReleased,
                    PlannedTimeSec = safeClock,
                    DispatchedTimeSec = safeClock,
                    GameJudgedTimeSec = null
                });
            }
            _heldKeys.Clear();
            return releases;
        }

        /// <summary>
        /// Advances the scheduler to currentTimeSec and returns ALL due events in strict chronological order
        /// (KeyUp strictly before KeyDown at equal timestamps).
        /// When frame-lead compensation is applied to currentTimeSec, pass the uncompensated song clock as actualClockSec
        /// so DispatchedTimeSec and MaxLateDispatchMs reflect real timing rather than lead-shifted timing.
        /// </summary>
        public IReadOnlyList<DispatchedKeyEvent> Step(
            double currentTimeSec,
            bool enforceAutoExecutableGate = false,
            double? actualClockSec = null)
        {
            if (!_isActive || _plan == null)
                return Array.Empty<DispatchedKeyEvent>();

            // Reject non-finite runtime clocks immediately: halt advancement WITHOUT consuming upcoming events
            // and emergency-release any currently held keys.
            if (!PlannerSettings.IsFinite(currentTimeSec) ||
                (actualClockSec.HasValue && !PlannerSettings.IsFinite(actualClockSec.Value)))
            {
                return InvalidateAndReleaseAll(GetSafeFallbackClockSec());
            }

            // Fail-closed if scheduler guardrail parameters are non-finite or negative.
            if (!PlannerSettings.IsFinite(MaxLateDispatchMs) || MaxLateDispatchMs < 0.0 ||
                !PlannerSettings.IsFinite(RewindDetectionEpsilonSec) || RewindDetectionEpsilonSec < 0.0)
            {
                return InvalidateAndReleaseAll(actualClockSec ?? currentTimeSec);
            }

            double observedClock = actualClockSec ?? currentTimeSec;

            // Block auto-execution when the loaded plan carries any configuration error (e.g. NaN/out-of-range settings).
            if (enforceAutoExecutableGate && HasConfigErrors(_plan))
            {
                return InvalidateAndReleaseAll(observedClock);
            }

            // Detect backward clock jump (pause rewind / scrub / restart) -> invalidate stale queue!
            if (!double.IsNaN(_lastClockSec) && currentTimeSec < _lastClockSec - RewindDetectionEpsilonSec)
            {
                return InvalidateAndReleaseAll(observedClock);
            }
            _lastClockSec = currentTimeSec;

            var emitted = new List<DispatchedKeyEvent>();
            var events = _plan.Events;
            int gen = _generationId;

            while (_nextEventIndex < events.Count)
            {
                var ev = events[_nextEventIndex];
                if (ev.TargetTimeSec > currentTimeSec + 1e-7)
                    break;

                _nextEventIndex++;

                if (ev.TargetTimeSec < _lastDispatchedPlannedTime - 1e-7)
                    _outOfOrderEvents++;
                _lastDispatchedPlannedTime = ev.TargetTimeSec;

                if (ev.Kind == ScheduledKeyEventKind.KeyDown)
                {
                    if (enforceAutoExecutableGate && !ev.IsExecutable)
                    {
                        _skippedOrBlockedActions.Add(ev.ActionIndex);
                        var blocked = new DispatchedKeyEvent
                        {
                            GenerationId = gen,
                            SourceEvent = ev,
                            Status = DispatchStatus.BlockedInfeasible,
                            PlannedTimeSec = ev.TargetTimeSec,
                            DispatchedTimeSec = observedClock,
                            GameJudgedTimeSec = null
                        };
                        _telemetryLog.Add(blocked);
                        _telemetryRevision++;
                        emitted.Add(blocked);
                        continue;
                    }

                    double latenessMs = (observedClock - ev.TargetTimeSec) * 1000.0;
                    if (MaxLateDispatchMs > 0 && latenessMs > MaxLateDispatchMs)
                    {
                        _skippedOrBlockedActions.Add(ev.ActionIndex);
                        var dropped = new DispatchedKeyEvent
                        {
                            GenerationId = gen,
                            SourceEvent = ev,
                            Status = DispatchStatus.DroppedLate,
                            PlannedTimeSec = ev.TargetTimeSec,
                            DispatchedTimeSec = observedClock,
                            GameJudgedTimeSec = null
                        };
                        _telemetryLog.Add(dropped);
                        _telemetryRevision++;
                        emitted.Add(dropped);
                        continue;
                    }

                    if (!_dispatchedDownActions.Add(ev.ActionIndex))
                        _duplicateActionDowns++;

                    // Defensive release if physical key was somehow still held
                    if (_heldKeys.TryGetValue(ev.PhysicalKey, out var prevHeld))
                    {
                        _heldKeys.Remove(ev.PhysicalKey);
                        var safetyUp = new DispatchedKeyEvent
                        {
                            GenerationId = gen,
                            SourceEvent = new ScheduledKeyEvent
                            {
                                EventId = -1,
                                ActionIndex = prevHeld.ActionIndex,
                                TileIndex = prevHeld.TileIndex,
                                ChordGroupId = prevHeld.ChordGroupId,
                                TabubId = prevHeld.TabubId,
                                Kind = ScheduledKeyEventKind.KeyUp,
                                TargetTimeSec = observedClock,
                                TargetTime1xSec = Math.Max(prevHeld.TargetTime1xSec, ev.TargetTime1xSec - 0.001),
                                Hand = prevHeld.Hand,
                                SlotIndex = prevHeld.SlotIndex,
                                PhysicalKey = prevHeld.PhysicalKey,
                                KeyLabel = prevHeld.KeyLabel,
                                Actuator = prevHeld.Actuator,
                                IsExecutable = true
                            },
                            Status = DispatchStatus.EmergencyReleased,
                            PlannedTimeSec = observedClock,
                            DispatchedTimeSec = observedClock,
                            GameJudgedTimeSec = null
                        };
                        emitted.Add(safetyUp);
                    }

                    _heldKeys[ev.PhysicalKey] = ev;
                    var dispatched = new DispatchedKeyEvent
                    {
                        GenerationId = gen,
                        SourceEvent = ev,
                        Status = DispatchStatus.Dispatched,
                        PlannedTimeSec = ev.TargetTimeSec,
                        DispatchedTimeSec = observedClock,
                        GameJudgedTimeSec = null
                    };
                    _telemetryLog.Add(dispatched);
                    _telemetryRevision++;
                    emitted.Add(dispatched);
                }
                else // KeyUp
                {
                    // Strictly pair every dispatched KeyUp with an actually-dispatched KeyDown in this generation
                    // (prevents emitting orphan KeyUps from pre-checkpoint tiles whose release lands after startTileIndex!).
                    if (_skippedOrBlockedActions.Contains(ev.ActionIndex) || !_dispatchedDownActions.Contains(ev.ActionIndex))
                        continue;

                    if (_heldKeys.TryGetValue(ev.PhysicalKey, out var held) && held.ActionIndex == ev.ActionIndex)
                        _heldKeys.Remove(ev.PhysicalKey);

                    var dispatchedUp = new DispatchedKeyEvent
                    {
                        GenerationId = gen,
                        SourceEvent = ev,
                        Status = DispatchStatus.Dispatched,
                        PlannedTimeSec = ev.TargetTimeSec,
                        DispatchedTimeSec = observedClock,
                        GameJudgedTimeSec = null
                    };
                    _telemetryLog.Add(dispatchedUp);
                    _telemetryRevision++;
                    emitted.Add(dispatchedUp);
                }
            }

            return emitted;
        }

        /// <summary>
        /// Reconciles a scheduler-emitted event whose OS input dispatch (e.g. Win32 SendInput) was rejected or failed,
        /// so telemetry never counts failed sends as successful dispatches and future orphan KeyUps are suppressed.
        /// </summary>
        public bool MarkSendFailed(int actionIndex, bool isKeyDown)
        {
            var kind = isKeyDown ? ScheduledKeyEventKind.KeyDown : ScheduledKeyEventKind.KeyUp;
            for (int i = _telemetryLog.Count - 1; i >= 0; i--)
            {
                var item = _telemetryLog[i];
                if (item.SourceEvent.Kind == kind &&
                    item.SourceEvent.ActionIndex == actionIndex &&
                    item.Status == DispatchStatus.Dispatched)
                {
                    item.Status = DispatchStatus.SendFailed;
                    if (isKeyDown)
                    {
                        _skippedOrBlockedActions.Add(actionIndex);
                        if (_heldKeys.TryGetValue(item.SourceEvent.PhysicalKey, out var held) && held.ActionIndex == actionIndex)
                            _heldKeys.Remove(item.SourceEvent.PhysicalKey);
                    }
                    _telemetryRevision++;
                    return true;
                }
            }
            return false;
        }

        public bool RecordGameJudgment(int actionIndex, double gameJudgedTimeSec)
            => RecordGameJudgmentObservation(actionIndex, gameJudgedTimeSec, null);

        public bool RecordGameJudgmentObservation(int actionIndex, double? trueGameJudgedTimeSec, double? callbackObservedTimeSec)
        {
            double? safeJudged = (trueGameJudgedTimeSec.HasValue && PlannerSettings.IsFinite(trueGameJudgedTimeSec.Value))
                ? trueGameJudgedTimeSec
                : (double?)null;
            double? safeCallback = (callbackObservedTimeSec.HasValue && PlannerSettings.IsFinite(callbackObservedTimeSec.Value))
                ? callbackObservedTimeSec
                : (double?)null;
            if (!safeJudged.HasValue && !safeCallback.HasValue)
                return false;

            for (int i = _telemetryLog.Count - 1; i >= 0; i--)
            {
                var item = _telemetryLog[i];
                if (item.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown &&
                    item.SourceEvent.ActionIndex == actionIndex &&
                    item.Status == DispatchStatus.Dispatched)
                {
                    if (!item.GameJudgedTimeSec.HasValue && !item.CallbackObservedTimeSec.HasValue)
                    {
                        item.CallbackObservedTimeSec = safeCallback;
                        item.GameJudgedTimeSec = safeJudged;
                        _telemetryRevision++;
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }

        public SchedulerTelemetrySummary ComputeTelemetrySummary()
        {
            if (_cachedSummary != null && _cachedSummaryRevision == _telemetryRevision)
                return _cachedSummary;

            var dispatchAbsErrors = new List<double>();
            var judgedAbsErrors = new List<double>();
            int downs = 0, ups = 0, sendFailed = 0, dropped = 0, blocked = 0, knownJudged = 0, unknownJudged = 0;

            foreach (var rec in _telemetryLog)
            {
                if (rec.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown)
                {
                    if (rec.Status == DispatchStatus.Dispatched)
                    {
                        downs++;
                        dispatchAbsErrors.Add(Math.Abs(rec.DispatchLatenessMs));
                        if (rec.GameJudgedTimeSec.HasValue)
                        {
                            knownJudged++;
                            judgedAbsErrors.Add(Math.Abs(rec.GameJudgedOffsetMs.Value));
                        }
                        else
                        {
                            unknownJudged++;
                        }
                    }
                    else if (rec.Status == DispatchStatus.SendFailed) sendFailed++;
                    else if (rec.Status == DispatchStatus.DroppedLate) dropped++;
                    else if (rec.Status == DispatchStatus.BlockedInfeasible) blocked++;
                }
                else if (rec.Status == DispatchStatus.Dispatched)
                {
                    ups++;
                }
            }

            _cachedSummary = new SchedulerTelemetrySummary
            {
                GenerationId = _generationId,
                DispatchedKeyDowns = downs,
                DispatchedKeyUps = ups,
                SendFailedKeyDownCount = sendFailed,
                DroppedLateCount = dropped,
                BlockedInfeasibleCount = blocked,
                DuplicateActionDownCount = _duplicateActionDowns,
                OutOfOrderEventCount = _outOfOrderEvents,
                DispatchAbsErrorP95Ms = Percentile(dispatchAbsErrors, 0.95),
                DispatchAbsErrorMaxMs = dispatchAbsErrors.Count > 0 ? dispatchAbsErrors.Max() : 0.0,
                KnownGameJudgmentCount = knownJudged,
                UnknownGameJudgmentCount = unknownJudged,
                GameJudgedAbsErrorP95Ms = judgedAbsErrors.Count > 0 ? Percentile(judgedAbsErrors, 0.95) : (double?)null,
                GameJudgedAbsErrorMaxMs = judgedAbsErrors.Count > 0 ? judgedAbsErrors.Max() : (double?)null
            };
            _cachedSummaryRevision = _telemetryRevision;
            return _cachedSummary;
        }

        public IReadOnlyList<PlannedHit> GetUpcomingHits(double currentTimeSec, double lookaheadSec, int maxCount = 12)
        {
            if (_plan == null || _plan.Hits.Count == 0 || maxCount <= 0 ||
                !PlannerSettings.IsFinite(currentTimeSec) || !PlannerSettings.IsFinite(lookaheadSec))
                return Array.Empty<PlannedHit>();

            var result = new List<PlannedHit>(maxCount);
            double minStart = currentTimeSec - 0.015;
            double end = currentTimeSec + Math.Max(0.05, lookaheadSec);
            int startIdx = FindFirstHitNearTime(_plan.Hits, minStart);
            for (int i = startIdx; i < _plan.Hits.Count && result.Count < maxCount; i++)
            {
                var h = _plan.Hits[i];
                if (h.PressTimeSec < minStart) continue;
                if (h.PressTimeSec > end + 0.050) break;
                if (h.PressTimeSec <= end)
                    result.Add(h);
            }
            return result;
        }

        /// <summary>
        /// Returns Current Tabub + Next Tabub for readable HUD focus during dense high-KPS sections.
        /// </summary>
        public TabubFocusWindow GetCurrentAndNextTabub(double currentTimeSec, double denseWindowSec = 0.25, int denseHitThreshold = 6)
        {
            if (_plan == null || _plan.Hits.Count == 0 ||
                !PlannerSettings.IsFinite(currentTimeSec) || !PlannerSettings.IsFinite(denseWindowSec))
                return new TabubFocusWindow();

            double minStart = currentTimeSec - 0.025;
            int searchStart = FindFirstHitNearTime(_plan.Hits, minStart);
            int firstUpcomingIdx = -1;
            for (int i = searchStart; i < _plan.Hits.Count; i++)
            {
                if (_plan.Hits[i].PressTimeSec >= minStart)
                {
                    firstUpcomingIdx = i;
                    break;
                }
            }
            if (firstUpcomingIdx < 0)
                return new TabubFocusWindow();

            int curTabub = _plan.Hits[firstUpcomingIdx].TabubId;
            int nextTabub = -1;
            var curList = new List<PlannedHit>();
            var nextList = new List<PlannedHit>();

            int denseCount = 0;
            for (int i = firstUpcomingIdx; i < _plan.Hits.Count; i++)
            {
                var h = _plan.Hits[i];
                if (h.PressTimeSec <= currentTimeSec + denseWindowSec) denseCount++;

                if (h.TabubId == curTabub)
                {
                    curList.Add(h);
                }
                else
                {
                    if (nextTabub < 0) nextTabub = h.TabubId;
                    if (h.TabubId == nextTabub)
                        nextList.Add(h);
                    else
                        break;
                }
            }

            return new TabubFocusWindow
            {
                CurrentTabubId = curTabub,
                NextTabubId = nextTabub,
                CurrentTabubHits = curList,
                NextTabubHits = nextList,
                IsDenseSection = denseCount >= denseHitThreshold || curList.Count >= 4
            };
        }

        private static int FindFirstHitNearTime(IReadOnlyList<PlannedHit> hits, double timeSec)
        {
            int lo = 0, hi = hits.Count - 1, ans = hits.Count;
            double searchTarget = timeSec - 0.050; // small safety slack for optional Gaussian jitter
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (hits[mid].PressTimeSec >= searchTarget)
                {
                    ans = mid;
                    hi = mid - 1;
                }
                else lo = mid + 1;
            }
            return ans;
        }

        private double GetSafeFallbackClockSec()
            => PlannerSettings.IsFinite(_lastClockSec) ? _lastClockSec : 0.0;

        private static bool HasConfigErrors(FingeringPlan plan)
        {
            if (plan == null || plan.ConfigIssues == null) return false;
            for (int i = 0; i < plan.ConfigIssues.Count; i++)
            {
                if (plan.ConfigIssues[i] != null && plan.ConfigIssues[i].IsError)
                    return true;
            }
            return false;
        }

        private static bool HasOnlyFiniteTimings(FingeringPlan plan, out string reason)
        {
            reason = null;
            if (!PlannerSettings.IsFinite(plan.PlaybackSpeed))
            {
                reason = "Non-finite plan PlaybackSpeed";
                return false;
            }
            if (plan.Events != null)
            {
                for (int i = 0; i < plan.Events.Count; i++)
                {
                    var ev = plan.Events[i];
                    if (ev == null ||
                        !PlannerSettings.IsFinite(ev.TargetTimeSec) ||
                        !PlannerSettings.IsFinite(ev.TargetTime1xSec))
                    {
                        reason = $"Non-finite event timestamp at index {i}";
                        return false;
                    }
                }
            }
            if (plan.Hits != null)
            {
                for (int i = 0; i < plan.Hits.Count; i++)
                {
                    var h = plan.Hits[i];
                    if (h == null ||
                        !PlannerSettings.IsFinite(h.TargetTime1xSec) ||
                        !PlannerSettings.IsFinite(h.PressTimeSec) ||
                        !PlannerSettings.IsFinite(h.ReleaseTime1xSec) ||
                        !PlannerSettings.IsFinite(h.ReleaseTimeSec))
                    {
                        reason = $"Non-finite hit timestamp at index {i}";
                        return false;
                    }
                }
            }
            return true;
        }

        private double FindTileStartTimeSec(int tileIndex)
        {
            if (_plan == null) return 0.0;
            foreach (var h in _plan.Hits)
            {
                if (h.TileIndex >= tileIndex)
                    return PlannerSettings.IsFinite(h.PressTimeSec) ? h.PressTimeSec : 0.0;
            }
            return 0.0;
        }

        private static double Percentile(List<double> values, double p)
        {
            if (values.Count == 0) return 0.0;
            values.Sort();
            double idx = p * (values.Count - 1);
            int lo = (int)Math.Floor(idx);
            int hi = (int)Math.Ceiling(idx);
            if (lo == hi) return values[lo];
            double frac = idx - lo;
            return values[lo] + (values[hi] - values[lo]) * frac;
        }
    }
}
