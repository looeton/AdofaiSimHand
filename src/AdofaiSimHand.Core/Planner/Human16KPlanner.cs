using System;
using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Core.Planner
{
    public enum KeyTier
    {
        K2 = 2,
        K4 = 4,
        K8 = 8,
        K16 = 16
    }

    public sealed class ConflictDiagnostic
    {
        public int TileIndex { get; init; }
        public int ActionIndex { get; init; }
        public string Code { get; init; }
        public string Message { get; init; }
    }

    public sealed class PlannedHit
    {
        public int ActionIndex { get; init; }
        public int TileIndex { get; init; }
        public int ChordGroupId { get; init; }
        public int ChordSize { get; init; }
        public int TabubId { get; init; }
        public int TabubLength { get; init; }
        public int IndexInTabub { get; init; }
        public ExpandedActionKind Kind { get; init; }

        /// <summary>1.0x nominal target press time (seconds).</summary>
        public double TargetTime1xSec { get; init; }
        /// <summary>Projected playback-speed press time (seconds).</summary>
        public double PressTimeSec { get; init; }
        /// <summary>1.0x nominal release time (seconds), synchronized with ReleaseTimeSec * PlaybackSpeed.</summary>
        public double ReleaseTime1xSec { get; init; }
        /// <summary>Projected playback-speed release time (seconds).</summary>
        public double ReleaseTimeSec { get; init; }
        /// <summary>Chart-nominal 1.0x hold end time for mandatory holds (null for ordinary taps); distinct from physical ReleaseTime1xSec when MinHoldMs clamps release.</summary>
        public double? ChartHoldEnd1xSec { get; init; }

        public bool IsMandatoryHold { get; init; }
        public HandSide AssignedHand { get; init; }
        public int SlotIndex { get; init; }
        public VirtualKeyCode PhysicalKey { get; init; }
        public string KeyLabel { get; init; }
        public ActuatorId ResolvedActuator { get; init; }
        public KeyTier ActiveTier { get; init; }

        /// <summary>False when hard physical constraints could not be satisfied; auto-input MUST NOT execute infeasible hits.</summary>
        public bool IsExecutable { get; init; } = true;
        public string SelectionReason { get; init; }
        public string DiagnosticWarning { get; init; }
    }

    public enum ScheduledKeyEventKind
    {
        KeyUp = 0,   // Ordered BEFORE KeyDown at identical timestamps!
        KeyDown = 1
    }

    public sealed class ScheduledKeyEvent
    {
        public int EventId { get; init; }
        public int ActionIndex { get; init; }
        public int TileIndex { get; init; }
        public int ChordGroupId { get; init; }
        public int TabubId { get; init; }
        public ScheduledKeyEventKind Kind { get; init; }
        public double TargetTimeSec { get; init; }
        public double TargetTime1xSec { get; init; }
        /// <summary>Chart-nominal 1.0x hold end time for mandatory holds (null for ordinary taps).</summary>
        public double? ChartHoldEnd1xSec { get; init; }
        public HandSide Hand { get; init; }
        public int SlotIndex { get; init; }
        public VirtualKeyCode PhysicalKey { get; init; }
        public string KeyLabel { get; init; }
        public ActuatorId Actuator { get; init; }
        public bool IsMandatoryHold { get; init; }
        public bool IsExecutable { get; init; } = true;
    }

    public sealed class FingeringPlan
    {
        public PlanCacheKey CacheKey { get; init; }
        public string ChartName { get; init; }
        public string LayoutPresetId { get; init; }
        public double PlaybackSpeed { get; init; }
        public IReadOnlyList<PlannedHit> Hits { get; init; } = Array.Empty<PlannedHit>();
        public IReadOnlyList<ScheduledKeyEvent> Events { get; init; } = Array.Empty<ScheduledKeyEvent>();
        public IReadOnlyList<UnsupportedSegment> UnsupportedSegments { get; init; } = Array.Empty<UnsupportedSegment>();
        public IReadOnlyList<ConflictDiagnostic> Diagnostics { get; init; } = Array.Empty<ConflictDiagnostic>();
        public IReadOnlyList<ConfigValidationIssue> ConfigIssues { get; init; } = Array.Empty<ConfigValidationIssue>();
        public int DistinctKeysUsedCount { get; init; }
        public bool HasInfeasibleActions => Diagnostics.Count > 0 || Hits.Any(h => !h.IsExecutable);
        public bool CanAutoExecute => !HasInfeasibleActions && ConfigIssues.All(i => !i.IsError);
    }

    /// <summary>
    /// Joint biomechanical 16K human fingering planner with hard feasibility gating,
    /// actuator occupancy tracking, explicit double-press/slide whitelists, global key-budget conservation,
    /// release wave physics, and PlanCacheKey caching.
    /// </summary>
    public sealed class Human16KPlanner
    {
        public const int DefaultMaxCacheEntries = 8;

        private readonly Dictionary<string, FingeringPlan> _cache = new Dictionary<string, FingeringPlan>(StringComparer.Ordinal);
        private readonly LinkedList<string> _cacheOrder = new LinkedList<string>();
        private readonly Dictionary<string, LinkedListNode<string>> _cacheNodes = new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
        private int _maxCacheEntries = DefaultMaxCacheEntries;

        public int MaxCacheEntries
        {
            get => _maxCacheEntries;
            set
            {
                _maxCacheEntries = Math.Max(1, value);
                TrimCacheIfNeeded();
            }
        }

        public void ClearCache()
        {
            _cache.Clear();
            _cacheOrder.Clear();
            _cacheNodes.Clear();
        }

        private bool TryGetCachedPlan(string keyStr, out FingeringPlan cached)
        {
            if (!_cache.TryGetValue(keyStr, out cached))
                return false;

            if (_cacheNodes.TryGetValue(keyStr, out var node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
            }
            return true;
        }

        private void PutCachedPlan(string keyStr, FingeringPlan plan)
        {
            if (_cacheNodes.TryGetValue(keyStr, out var existing))
            {
                _cacheOrder.Remove(existing);
                _cacheOrder.AddFirst(existing);
                _cache[keyStr] = plan;
                return;
            }

            var node = _cacheOrder.AddFirst(keyStr);
            _cacheNodes[keyStr] = node;
            _cache[keyStr] = plan;
            TrimCacheIfNeeded();
        }

        private void TrimCacheIfNeeded()
        {
            while (_cache.Count > _maxCacheEntries && _cacheOrder.Last != null)
            {
                string evictKey = _cacheOrder.Last.Value;
                _cacheOrder.RemoveLast();
                _cacheNodes.Remove(evictKey);
                _cache.Remove(evictKey);
            }
        }

        public FingeringPlan Plan(
            ChartTimeline chart,
            Key16Layout layout,
            PlannerSettings settings,
            EffectiveGameRules gameRules = null,
            KeyBudgetConfig budgetConfig = null)
        {
            if (chart == null) throw new ArgumentNullException(nameof(chart));
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            settings = settings ?? new PlannerSettings();
            gameRules = gameRules ?? new EffectiveGameRules();
            budgetConfig = budgetConfig ?? new KeyBudgetConfig();

            var currentConfigIssues = ValidateSettingsAndLayout(settings, layout, overridePlaybackSpeed: null);
            var budget = KeyBudgetResolver.Resolve(layout, budgetConfig);

            if (HasNonFiniteNumericSettings(settings))
            {
                if (!currentConfigIssues.Any(i => i.IsError))
                {
                    currentConfigIssues.Add(new ConfigValidationIssue
                    {
                        IsError = true,
                        Code = "NON_FINITE_SETTINGS",
                        Message = "规划参数包含 NaN 或 Infinity，已阻止生成自动执行计划。"
                    });
                }
                return new FingeringPlan
                {
                    CacheKey = null,
                    ChartName = chart.ChartName,
                    LayoutPresetId = layout.PresetId,
                    PlaybackSpeed = IsFinite(settings.PlaybackSpeed) ? settings.PlaybackSpeed : 1.0,
                    Hits = Array.Empty<PlannedHit>(),
                    Events = Array.Empty<ScheduledKeyEvent>(),
                    UnsupportedSegments = Array.Empty<UnsupportedSegment>(),
                    Diagnostics = Array.Empty<ConflictDiagnostic>(),
                    ConfigIssues = currentConfigIssues,
                    DistinctKeysUsedCount = 0
                };
            }

            var cacheKey = new PlanCacheKey(chart, budget, layout, gameRules, settings);
            string keyStr = cacheKey.ToKeyString();

            // Check cached 1.0x structural plan when LockOriginal1x; ALWAYS rebind current ChartName & config validation!
            if (TryGetCachedPlan(keyStr, out var cached))
            {
                if (Math.Abs(cached.PlaybackSpeed - settings.PlaybackSpeed) < 1e-6)
                    return AttachConfigIssuesAndChartName(cached, chart.ChartName, currentConfigIssues);
                return ProjectSpeedFromCached1x(cached, chart.ChartName, settings, layout, currentConfigIssues);
            }

            var expanded = TileToActionExpander.Expand(chart, gameRules);
            double planningScale = settings.SpeedMode == SpeedPlanningMode.ReplanForCurrentSpeed
                ? settings.PlaybackSpeed
                : 1.0;

            // Never bake a transient invalid PlaybackSpeed (e.g. 6.0x) into the reusable 1.0x LockOriginal1x cache entry!
            var baseConfigIssues = settings.SpeedMode == SpeedPlanningMode.LockOriginal1x
                ? ValidateSettingsAndLayout(settings, layout, overridePlaybackSpeed: 1.0)
                : currentConfigIssues;

            var tabubs = PatternAndTabubSegmenter.Segment(expanded.Actions, settings, planningScale);
            var built = SolveJointly(chart, expanded, tabubs, layout, budget, settings, cacheKey, baseConfigIssues, planningScale);

            // Cache clean base plan at planningScale (1.0x for LockOriginal1x); project & rebind ChartName/currentConfigIssues if needed!
            PutCachedPlan(keyStr, built);
            if (settings.SpeedMode == SpeedPlanningMode.LockOriginal1x && Math.Abs(settings.PlaybackSpeed - 1.0) > 1e-6)
                return ProjectSpeedFromCached1x(built, chart.ChartName, settings, layout, currentConfigIssues);

            return AttachConfigIssuesAndChartName(built, chart.ChartName, currentConfigIssues);
        }

        private static List<ConfigValidationIssue> ValidateSettingsAndLayout(
            PlannerSettings settings,
            Key16Layout layout,
            double? overridePlaybackSpeed)
        {
            var issues = settings.ValidateConfig(overridePlaybackSpeed);
            if (layout.HasDuplicatePhysicalKeys(out var dupes))
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "DUPLICATE_LAYOUT_KEYS",
                    Message = "16 键布局存在重复物理按键: " + string.Join(", ", dupes)
                });
            }
            return issues;
        }

        private static FingeringPlan AttachConfigIssuesAndChartName(
            FingeringPlan plan,
            string chartName,
            IReadOnlyList<ConfigValidationIssue> currentIssues)
        {
            bool sameChartName = string.Equals(plan.ChartName, chartName, StringComparison.Ordinal);
            if (sameChartName && ConfigIssuesEqual(plan.ConfigIssues, currentIssues))
                return plan;

            return new FingeringPlan
            {
                CacheKey = plan.CacheKey,
                ChartName = chartName,
                LayoutPresetId = plan.LayoutPresetId,
                PlaybackSpeed = plan.PlaybackSpeed,
                Hits = plan.Hits,
                Events = plan.Events,
                UnsupportedSegments = plan.UnsupportedSegments,
                Diagnostics = plan.Diagnostics,
                ConfigIssues = currentIssues,
                DistinctKeysUsedCount = plan.DistinctKeysUsedCount
            };
        }

        private static bool ConfigIssuesEqual(IReadOnlyList<ConfigValidationIssue> a, IReadOnlyList<ConfigValidationIssue> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].IsError != b[i].IsError || !string.Equals(a[i].Code, b[i].Code, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private sealed class ActiveOccupant
        {
            public int HitListIndex;
            public int SlotIndex;
            public VirtualKeyCode PhysicalKey;
            public ActuatorId Actuator;
            public double PressTimeSec;
            public double ReleaseTimeSec;
            public bool IsMandatoryHold;
            public int TabubId;
        }

        private sealed class KeyBudgetReservations
        {
            public HashSet<VirtualKeyCode> ForcedLeftKeys;
            public HashSet<VirtualKeyCode> ForcedRightKeys;
            public int MinRequiredLeft;
            public int MinRequiredRight;
        }

        private sealed class UpcomingForcedHit
        {
            public int ActionIndex;
            public double PressTimeSec;
            public double MinBusyEndSec;
            public HandSide DesiredHand;
            public bool HandLocked;
            public VirtualKeyCode? ForcedKey;
        }

        private static FingeringPlan SolveJointly(
            ChartTimeline chart,
            ExpandedActionStream expanded,
            List<TabubSegment> tabubs,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            PlannerSettings settings,
            PlanCacheKey cacheKey,
            List<ConfigValidationIssue> configIssues,
            double planningScale)
        {
            var hits = new List<PlannedHit>(expanded.Actions.Count);
            var diagnostics = new List<ConflictDiagnostic>();
            var usedDistinctKeys = new HashSet<VirtualKeyCode>();
            int usedLeftKeys = 0;
            int usedRightKeys = 0;

            // Active / recent key & actuator history for joint feasibility + hold-shortening adjustments
            var keyHistory = new Dictionary<VirtualKeyCode, List<ActiveOccupant>>();
            var actuatorHistory = new Dictionary<ActuatorId, List<ActiveOccupant>>();

            double minHoldSec = settings.MinHoldMs / 1000.0;
            double nomHoldSec = settings.NominalHoldMs / 1000.0;
            double maxHoldSec = settings.MaxHoldMs / 1000.0;
            double keyCooldownSec = settings.MinKeyResetCooldownMs / 1000.0;
            double actSwitchSec = settings.MinActuatorSwitchMs / 1000.0;

            var reservations = ComputeKeyBudgetReservations(
                tabubs, layout, budget, settings,
                nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, planningScale);
            var upcomingForced = BuildUpcomingForcedHits(
                tabubs, layout, settings, minHoldSec, keyCooldownSec, planningScale);
            int upcomingForcedCursor = 0;

            var rng = settings.EnableHumanJitter ? new Random(settings.JitterSeed) : null;
            double lastNonChordPressSec = double.NegativeInfinity;

            for (int tIdx = 0; tIdx < tabubs.Count; tIdx++)
            {
                var tab = tabubs[tIdx];
                if (tab.Groups.Count == 0) continue;

                double nextTabubStartSec = double.PositiveInfinity;
                for (int nt = tIdx + 1; nt < tabubs.Count; nt++)
                {
                    if (tabubs[nt].Groups.Count > 0)
                    {
                        nextTabubStartSec = tabubs[nt].Groups[0].TimeSec;
                        break;
                    }
                }

                int tabMemberCount = 0;
                for (int gi = 0; gi < tab.Groups.Count; gi++)
                    tabMemberCount += tab.Groups[gi].Members.Count;

                RollingOrder order = tab.ActiveOverride?.OverrideRollingOrder ?? settings.RollingOrder;
                RollDirection dir = tab.ActiveOverride?.OverrideRollDirection ?? settings.RollDirection;

                int tabSeqCap = tab.ActiveOverride?.MaxKeysPerHand != null
                    ? Math.Max(1, Math.Min(8, tab.ActiveOverride.MaxKeysPerHand.Value))
                    : 8;
                int primaryDesiredLen = Math.Max(1, Math.Min(tabSeqCap, tabMemberCount));
                int altDesiredLen = Math.Max(1, Math.Min(tabSeqCap, Math.Max(1, tabMemberCount - primaryDesiredLen)));

                // Build preferred slot order for the assigned hand (and fallback opposite hand if not locked).
                int[] primarySeq = layout.GetRollSequence(tab.AssignedHand, primaryDesiredLen, order, dir, settings.AdaptiveTierMode);
                int[] fullPrimarySeq = layout.GetRollSequence(tab.AssignedHand, 8, order, dir, false);
                HandSide altHand = PatternAndTabubSegmenter.Opposite(tab.AssignedHand);
                int[] altSeq = layout.GetRollSequence(altHand, altDesiredLen, order, dir, settings.AdaptiveTierMode);
                int[] fullAltSeq = layout.GetRollSequence(altHand, 8, order, dir, false);

                var tabOccupants = new List<ActiveOccupant>(tabMemberCount);
                int memberCursor = 0;
                int leftUsedInTabub = 0;
                int rightUsedInTabub = 0;

                for (int gi = 0; gi < tab.Groups.Count; gi++)
                {
                    var grp = tab.Groups[gi];
                    var usedSlotsThisChord = new HashSet<int>();
                    var usedActuatorsThisChord = new HashSet<ActuatorId>();
                    double groupMaxPressSec = lastNonChordPressSec;

                    for (int mi = 0; mi < grp.Members.Count; mi++)
                    {
                        var act = grp.Members[mi];
                        double pressTimeSec = grp.TimeSec;
                        double pressTime1xSec = act.TargetTime1xSec;

                        if (rng != null && !act.IsMandatoryHold)
                        {
                            double jitterSec = SampleGaussian(rng, settings.JitterSigmaMs) / 1000.0;
                            double minAllowedSec = double.IsNegativeInfinity(lastNonChordPressSec) ? 0.0 : lastNonChordPressSec + 0.0005;
                            double nextGrpSec = (gi + 1 < tab.Groups.Count) ? tab.Groups[gi + 1].TimeSec : nextTabubStartSec;
                            double maxAllowedSec = double.IsInfinity(nextGrpSec) ? double.PositiveInfinity : Math.Max(minAllowedSec, nextGrpSec - 0.0005);
                            pressTimeSec = Math.Min(maxAllowedSec, Math.Max(minAllowedSec, pressTimeSec + jitterSec));
                            pressTime1xSec = pressTimeSec * planningScale;
                        }
                        if (pressTimeSec > groupMaxPressSec)
                            groupMaxPressSec = pressTimeSec;

                        // Compute initial planned release time for this hit BEFORE checking occupancy.
                        double plannedReleaseSec = ComputeInitialReleaseTimeSec(
                            act, pressTimeSec, nextTabubStartSec, memberCursor, tabMemberCount,
                            settings, nomHoldSec, minHoldSec, maxHoldSec, planningScale);

                        // Determine candidate slots respecting hard feasibility FIRST!
                        var tileOv = FindTileOverride(settings, act.TileIndex);
                        bool handLocked = tab.HandLockedByOverride || tileOv?.ForceHand != null;
                        HandSide desiredHand = tileOv?.ForceHand ?? tab.AssignedHand;
                        VirtualKeyCode? forcedKey = tileOv?.ForcePhysicalKey;
                        int? rawExplicitCap = tileOv?.MaxKeysPerHand ?? tab.ActiveOverride?.MaxKeysPerHand;
                        int? explicitHandCap = rawExplicitCap.HasValue
                            ? Math.Max(1, Math.Min(8, rawExplicitCap.Value))
                            : (int?)null;

                        int preferredSlot = memberCursor < primarySeq.Length
                            ? primarySeq[memberCursor]
                            : fullPrimarySeq[memberCursor % fullPrimarySeq.Length];

                        if (desiredHand != tab.AssignedHand)
                        {
                            preferredSlot = memberCursor < altSeq.Length
                                ? altSeq[memberCursor]
                                : fullAltSeq[memberCursor % fullAltSeq.Length];
                        }

                        var candidatePool = BuildOrderedCandidateSlots(
                            layout, desiredHand, altHand, preferredSlot,
                            desiredHand == tab.AssignedHand ? primarySeq : altSeq,
                            desiredHand == tab.AssignedHand ? fullPrimarySeq : fullAltSeq,
                            desiredHand == tab.AssignedHand ? altSeq : primarySeq,
                            desiredHand == tab.AssignedHand ? fullAltSeq : fullPrimarySeq,
                            forcedKey, handLocked);

                        if (upcomingForced != null)
                        {
                            while (upcomingForcedCursor < upcomingForced.Count &&
                                   upcomingForced[upcomingForcedCursor].ActionIndex <= act.ActionIndex)
                            {
                                upcomingForcedCursor++;
                            }
                        }

                        double currentMinReleaseSec = act.IsMandatoryHold
                            ? Math.Max(pressTimeSec + minHoldSec, act.MandatoryHoldEnd1xSec / planningScale)
                            : (settings.AllowHoldShorteningForFeasibility ? pressTimeSec + minHoldSec : plannedReleaseSec);

                        bool found = TrySelectFeasibleCandidate(
                            candidatePool,
                            layout,
                            budget,
                            reservations,
                            upcomingForced,
                            upcomingForcedCursor,
                            act.IsMandatoryHold,
                            currentMinReleaseSec,
                            usedDistinctKeys,
                            usedLeftKeys,
                            usedRightKeys,
                            usedSlotsThisChord,
                            usedActuatorsThisChord,
                            keyHistory,
                            actuatorHistory,
                            hits,
                            pressTimeSec,
                            keyCooldownSec,
                            actSwitchSec,
                            minHoldSec,
                            planningScale,
                            settings.AllowHoldShorteningForFeasibility,
                            explicitHandCap,
                            leftUsedInTabub,
                            rightUsedInTabub,
                            out Key16Slot chosenSlot,
                            out ActuatorId chosenActuator,
                            out string resolutionNote);

                        if (found)
                        {
                            if (usedDistinctKeys.Add(chosenSlot.PhysicalKey))
                            {
                                if (chosenSlot.Hand == HandSide.Left) usedLeftKeys++;
                                else usedRightKeys++;
                            }
                            usedSlotsThisChord.Add(chosenSlot.SlotIndex);
                            usedActuatorsThisChord.Add(chosenActuator);
                            if (chosenSlot.Hand == HandSide.Left) leftUsedInTabub++;
                            else rightUsedInTabub++;

                            var tier = ClassifyTier(tabMemberCount, chosenSlot, usedDistinctKeys.Count, tab.Groups.Count, settings.AdaptiveTierMode);
                            double release1xSec = plannedReleaseSec * planningScale;
                            double? chartHoldEnd1xSec = act.IsMandatoryHold ? act.MandatoryHoldEnd1xSec : (double?)null;

                            string reason = $"{tab.SegmentationReason} | {resolutionNote}";
                            int hitIdx = hits.Count;
                            hits.Add(new PlannedHit
                            {
                                ActionIndex = act.ActionIndex,
                                TileIndex = act.TileIndex,
                                ChordGroupId = act.ChordGroupId,
                                ChordSize = act.ChordSize,
                                TabubId = tab.TabubId,
                                TabubLength = tabMemberCount,
                                IndexInTabub = memberCursor,
                                Kind = act.Kind,
                                TargetTime1xSec = pressTime1xSec,
                                PressTimeSec = pressTimeSec,
                                ReleaseTime1xSec = release1xSec,
                                ReleaseTimeSec = plannedReleaseSec,
                                ChartHoldEnd1xSec = chartHoldEnd1xSec,
                                IsMandatoryHold = act.IsMandatoryHold,
                                AssignedHand = chosenSlot.Hand,
                                SlotIndex = chosenSlot.SlotIndex,
                                PhysicalKey = chosenSlot.PhysicalKey,
                                KeyLabel = chosenSlot.DisplayLabel,
                                ResolvedActuator = chosenActuator,
                                ActiveTier = tier,
                                IsExecutable = true,
                                SelectionReason = reason,
                                DiagnosticWarning = null
                            });

                            var occ = new ActiveOccupant
                            {
                                HitListIndex = hitIdx,
                                SlotIndex = chosenSlot.SlotIndex,
                                PhysicalKey = chosenSlot.PhysicalKey,
                                Actuator = chosenActuator,
                                PressTimeSec = pressTimeSec,
                                ReleaseTimeSec = plannedReleaseSec,
                                IsMandatoryHold = act.IsMandatoryHold,
                                TabubId = tab.TabubId
                            };
                            AddOccupant(keyHistory, chosenSlot.PhysicalKey, occ);
                            AddOccupant(actuatorHistory, chosenActuator, occ);
                            tabOccupants.Add(occ);
                        }
                        else
                        {
                            // NO feasible solution exists -> record explicit Infeasible diagnostic & IsExecutable = false!
                            Key16Slot diagSlot = forcedKey.HasValue
                                ? (layout.FindSlotByPhysicalKey(forcedKey.Value) ?? layout.GetSlot(preferredSlot))
                                : layout.GetSlot(preferredSlot);

                            string diagCode;
                            string diagMsg;
                            bool hitCapConflict = explicitHandCap.HasValue
                                && (desiredHand == HandSide.Left ? leftUsedInTabub : rightUsedInTabub) >= explicitHandCap.Value;
                            if (forcedKey.HasValue)
                            {
                                var forcedSlot = layout.FindSlotByPhysicalKey(forcedKey.Value);
                                if (handLocked && forcedSlot != null && forcedSlot.Hand != desiredHand)
                                {
                                    diagCode = "OVERRIDE_KEY_HAND_CONFLICT";
                                    diagMsg = $"砖 #{act.TileIndex} 局部覆写冲突：强制手 ({desiredHand}) 与强制键 {VirtualKeyCodeInfo.ToShortLabel(forcedKey.Value)}（所属 {forcedSlot.Hand}）互相矛盾，已禁止自动执行。";
                                }
                                else
                                {
                                    diagCode = "OVERRIDE_KEY_CONFLICT";
                                    diagMsg = $"砖 #{act.TileIndex} 局部覆写键 {VirtualKeyCodeInfo.ToShortLabel(forcedKey.Value)} 在 {pressTimeSec * 1000:F1}ms 与长按/冷却/有效键池硬约束冲突，无可行解。";
                                }
                            }
                            else if (hitCapConflict)
                            {
                                diagCode = "OVERRIDE_HAND_CAP_CONFLICT";
                                diagMsg = handLocked
                                    ? $"砖 #{act.TileIndex} 触发局部覆写冲突：强制手 ({desiredHand}) 与单手键上限 ({explicitHandCap.Value}) 无法同时满足（本串共 {tabMemberCount} 击），已禁止自动执行。"
                                    : $"砖 #{act.TileIndex} 超出局部单手键上限 ({explicitHandCap.Value}) 且无可用对侧手键位，已禁止自动执行。";
                            }
                            else
                            {
                                diagCode = "BIOMECHANICAL_INFEASIBLE";
                                diagMsg = $"砖 #{act.TileIndex} 在 {pressTimeSec * 1000:F1}ms 触发物理容量极限（所有合法键位/施力部位均被占满或处于冷却，且禁止违反硬约束），标记为不可自动执行。";
                            }

                            diagnostics.Add(new ConflictDiagnostic
                            {
                                TileIndex = act.TileIndex,
                                ActionIndex = act.ActionIndex,
                                Code = diagCode,
                                Message = diagMsg
                            });

                            hits.Add(new PlannedHit
                            {
                                ActionIndex = act.ActionIndex,
                                TileIndex = act.TileIndex,
                                ChordGroupId = act.ChordGroupId,
                                ChordSize = act.ChordSize,
                                TabubId = tab.TabubId,
                                TabubLength = tabMemberCount,
                                IndexInTabub = memberCursor,
                                Kind = act.Kind,
                                TargetTime1xSec = pressTime1xSec,
                                PressTimeSec = pressTimeSec,
                                ReleaseTime1xSec = plannedReleaseSec * planningScale,
                                ReleaseTimeSec = plannedReleaseSec,
                                ChartHoldEnd1xSec = act.IsMandatoryHold ? act.MandatoryHoldEnd1xSec : (double?)null,
                                IsMandatoryHold = act.IsMandatoryHold,
                                AssignedHand = diagSlot.Hand,
                                SlotIndex = diagSlot.SlotIndex,
                                PhysicalKey = diagSlot.PhysicalKey,
                                KeyLabel = diagSlot.DisplayLabel,
                                ResolvedActuator = diagSlot.DefaultActuator,
                                ActiveTier = KeyTier.K16,
                                IsExecutable = false,
                                SelectionReason = $"{tab.SegmentationReason} | INFEASIBLE({diagCode})",
                                DiagnosticWarning = diagMsg
                            });
                        }

                        memberCursor++;
                    }
                    lastNonChordPressSec = groupMaxPressSec;
                }

                // Refine wave release timing across ordinary keys of this tabub (never touching mandatory Holds or violating future presses)
                RefineTabubReleaseWave(tabOccupants, hits, settings, nextTabubStartSec, minHoldSec, maxHoldSec, planningScale);
            }

            // Fast path: greedy succeeded with zero infeasible actions -> zero overhead on normal 16K charts!
            // Only when greedy fails do we invoke the exact component-aware bounded backtracking repair solver.
            if (diagnostics.Count > 0 && TryRepairInfeasiblePlan(
                tabubs, hits, layout, budget, settings,
                nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, actSwitchSec, planningScale,
                out var repairedHits, out int repairedDistinctCount))
            {
                EnforceFinalKeyPairingInvariants(repairedHits, minHoldSec, keyCooldownSec, planningScale);
                var repairedEvents = BuildScheduledEvents(repairedHits);

                return new FingeringPlan
                {
                    CacheKey = cacheKey,
                    ChartName = chart.ChartName,
                    LayoutPresetId = layout.PresetId,
                    PlaybackSpeed = planningScale,
                    Hits = repairedHits,
                    Events = repairedEvents,
                    UnsupportedSegments = expanded.UnsupportedSegments,
                    Diagnostics = Array.Empty<ConflictDiagnostic>(),
                    ConfigIssues = configIssues,
                    DistinctKeysUsedCount = repairedDistinctCount
                };
            }

            // Final pass: guarantee strict non-overlapping key press/release intervals for every executable hit,
            // and build sorted ScheduledKeyEvent[] with KeyUp STRICTLY before KeyDown at equal timestamps.
            EnforceFinalKeyPairingInvariants(hits, minHoldSec, keyCooldownSec, planningScale);
            var events = BuildScheduledEvents(hits);

            return new FingeringPlan
            {
                CacheKey = cacheKey,
                ChartName = chart.ChartName,
                LayoutPresetId = layout.PresetId,
                PlaybackSpeed = planningScale,
                Hits = hits,
                Events = events,
                UnsupportedSegments = expanded.UnsupportedSegments,
                Diagnostics = diagnostics,
                ConfigIssues = configIssues,
                DistinctKeysUsedCount = usedDistinctKeys.Count
            };
        }

        private static KeyBudgetReservations ComputeKeyBudgetReservations(
            List<TabubSegment> tabubs,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            PlannerSettings settings,
            double nomHoldSec,
            double minHoldSec,
            double maxHoldSec,
            double keyCooldownSec,
            double planningScale)
        {
            if (budget.TotalDistinctKeyLimit >= 16 || budget.TotalDistinctKeyLimit <= 0)
                return null;
            if (settings.TileOverrides == null || settings.TileOverrides.Count == 0)
                return null;

            var forcedLeftKeys = new HashSet<VirtualKeyCode>();
            var forcedRightKeys = new HashSet<VirtualKeyCode>();
            var leftForcedIntervals = new List<(double Start, double End)>();
            var rightForcedIntervals = new List<(double Start, double End)>();
            int minRequiredLeft = 0;
            int minRequiredRight = 0;

            for (int tIdx = 0; tIdx < tabubs.Count; tIdx++)
            {
                var tab = tabubs[tIdx];
                if (tab.Groups.Count == 0) continue;

                double nextTabubStartSec = double.PositiveInfinity;
                int tabMemberCount = 0;
                List<(double Start, double End)> lockedTabNoShortenIntervals = null;
                if (tab.HandLockedByOverride && !settings.AllowHoldShorteningForFeasibility)
                {
                    for (int nt = tIdx + 1; nt < tabubs.Count; nt++)
                    {
                        if (tabubs[nt].Groups.Count > 0)
                        {
                            nextTabubStartSec = tabubs[nt].Groups[0].TimeSec;
                            break;
                        }
                    }
                    for (int gi = 0; gi < tab.Groups.Count; gi++)
                        tabMemberCount += tab.Groups[gi].Members.Count;
                    lockedTabNoShortenIntervals = new List<(double Start, double End)>(tabMemberCount);
                }

                int memberCursor = 0;
                for (int gi = 0; gi < tab.Groups.Count; gi++)
                {
                    var grp = tab.Groups[gi];
                    double pressSec = grp.TimeSec;

                    for (int mi = 0; mi < grp.Members.Count; mi++)
                    {
                        var act = grp.Members[mi];
                        var tileOv = FindTileOverride(settings, act.TileIndex);
                        bool handLocked = tab.HandLockedByOverride || tileOv?.ForceHand != null;
                        HandSide desiredHand = tileOv?.ForceHand ?? tab.AssignedHand;
                        VirtualKeyCode? forcedKey = tileOv?.ForcePhysicalKey;

                        double minBusyEndSec = act.IsMandatoryHold
                            ? Math.Max(pressSec + minHoldSec, act.MandatoryHoldEnd1xSec / planningScale) + keyCooldownSec
                            : pressSec + minHoldSec + keyCooldownSec;

                        if (forcedKey.HasValue)
                        {
                            var forcedSlot = layout.FindSlotByPhysicalKey(forcedKey.Value);
                            if (forcedSlot != null
                                && budget.IsSlotAllowed(forcedSlot.SlotIndex)
                                && (!handLocked || forcedSlot.Hand == desiredHand))
                            {
                                if (forcedSlot.Hand == HandSide.Left)
                                {
                                    forcedLeftKeys.Add(forcedSlot.PhysicalKey);
                                    leftForcedIntervals.Add((pressSec, minBusyEndSec));
                                }
                                else
                                {
                                    forcedRightKeys.Add(forcedSlot.PhysicalKey);
                                    rightForcedIntervals.Add((pressSec, minBusyEndSec));
                                }

                                if (lockedTabNoShortenIntervals != null && forcedSlot.Hand == tab.AssignedHand)
                                {
                                    double plannedRel = ComputeInitialReleaseTimeSec(
                                        act, pressSec, nextTabubStartSec, memberCursor, tabMemberCount,
                                        settings, nomHoldSec, minHoldSec, maxHoldSec, planningScale);
                                    lockedTabNoShortenIntervals.Add((pressSec, plannedRel + keyCooldownSec));
                                }
                            }
                            memberCursor++;
                            continue;
                        }

                        if (handLocked)
                        {
                            if (desiredHand == HandSide.Left)
                                leftForcedIntervals.Add((pressSec, minBusyEndSec));
                            else
                                rightForcedIntervals.Add((pressSec, minBusyEndSec));

                            if (lockedTabNoShortenIntervals != null && desiredHand == tab.AssignedHand)
                            {
                                double plannedRel = ComputeInitialReleaseTimeSec(
                                    act, pressSec, nextTabubStartSec, memberCursor, tabMemberCount,
                                    settings, nomHoldSec, minHoldSec, maxHoldSec, planningScale);
                                lockedTabNoShortenIntervals.Add((pressSec, plannedRel + keyCooldownSec));
                            }
                        }

                        memberCursor++;
                    }
                }

                if (lockedTabNoShortenIntervals != null && lockedTabNoShortenIntervals.Count > 0)
                {
                    int tabOverlap = ComputeMaxOverlappingIntervals(lockedTabNoShortenIntervals);
                    if (tab.AssignedHand == HandSide.Left)
                        minRequiredLeft = Math.Max(minRequiredLeft, tabOverlap);
                    else
                        minRequiredRight = Math.Max(minRequiredRight, tabOverlap);
                }
            }

            minRequiredLeft = Math.Max(minRequiredLeft, Math.Max(forcedLeftKeys.Count, ComputeMaxOverlappingIntervals(leftForcedIntervals)));
            minRequiredRight = Math.Max(minRequiredRight, Math.Max(forcedRightKeys.Count, ComputeMaxOverlappingIntervals(rightForcedIntervals)));

            if (minRequiredLeft == 0 && minRequiredRight == 0)
                return null;

            // Ensure reservations are jointly satisfiable within both total budget and per-hand allowed keys.
            var allowedLeftKeys = new HashSet<VirtualKeyCode>();
            var allowedRightKeys = new HashSet<VirtualKeyCode>();
            foreach (int slotIdx in budget.AllowedSlotIndices)
            {
                if (slotIdx < 0 || slotIdx >= layout.Slots.Length) continue;
                var s = layout.Slots[slotIdx];
                if (s.Hand == HandSide.Left) allowedLeftKeys.Add(s.PhysicalKey);
                else allowedRightKeys.Add(s.PhysicalKey);
            }

            if (minRequiredLeft > allowedLeftKeys.Count
                || minRequiredRight > allowedRightKeys.Count
                || minRequiredLeft + minRequiredRight > budget.TotalDistinctKeyLimit)
            {
                return null;
            }

            return new KeyBudgetReservations
            {
                ForcedLeftKeys = forcedLeftKeys,
                ForcedRightKeys = forcedRightKeys,
                MinRequiredLeft = minRequiredLeft,
                MinRequiredRight = minRequiredRight
            };
        }

        private static int ComputeMaxOverlappingIntervals(List<(double Start, double End)> intervals)
        {
            if (intervals == null || intervals.Count == 0)
                return 0;

            var events = new List<(double Time, int Delta)>(intervals.Count * 2);
            for (int i = 0; i < intervals.Count; i++)
            {
                double start = intervals[i].Start;
                double end = Math.Max(start + 1e-9, intervals[i].End - 1e-6);
                events.Add((start, 1));
                events.Add((end, -1));
            }

            events.Sort((a, b) =>
            {
                int cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : a.Delta.CompareTo(b.Delta); // -1 (end) strictly before +1 (start) at equal timestamp
            });

            int current = 0;
            int maxOverlap = 0;
            for (int i = 0; i < events.Count; i++)
            {
                current += events[i].Delta;
                if (current > maxOverlap) maxOverlap = current;
            }
            return maxOverlap;
        }

        private static List<UpcomingForcedHit> BuildUpcomingForcedHits(
            List<TabubSegment> tabubs,
            Key16Layout layout,
            PlannerSettings settings,
            double minHoldSec,
            double keyCooldownSec,
            double planningScale)
        {
            if (settings.TileOverrides == null || settings.TileOverrides.Count == 0)
                return null;

            List<UpcomingForcedHit> list = null;
            for (int tIdx = 0; tIdx < tabubs.Count; tIdx++)
            {
                var tab = tabubs[tIdx];
                for (int gi = 0; gi < tab.Groups.Count; gi++)
                {
                    var grp = tab.Groups[gi];
                    double pressSec = grp.TimeSec;
                    for (int mi = 0; mi < grp.Members.Count; mi++)
                    {
                        var act = grp.Members[mi];
                        var tileOv = FindTileOverride(settings, act.TileIndex);
                        bool handLocked = tab.HandLockedByOverride || tileOv?.ForceHand != null;
                        VirtualKeyCode? forcedKey = tileOv?.ForcePhysicalKey;
                        if (!handLocked && !forcedKey.HasValue)
                            continue;

                        HandSide desiredHand = tileOv?.ForceHand ?? tab.AssignedHand;
                        if (forcedKey.HasValue)
                        {
                            var forcedSlot = layout.FindSlotByPhysicalKey(forcedKey.Value);
                            if (forcedSlot != null)
                            {
                                if (handLocked && forcedSlot.Hand != desiredHand)
                                    continue;
                                desiredHand = forcedSlot.Hand;
                            }
                        }

                        double minRelSec = act.IsMandatoryHold
                            ? Math.Max(pressSec + minHoldSec, act.MandatoryHoldEnd1xSec / planningScale)
                            : pressSec + minHoldSec;

                        if (list == null) list = new List<UpcomingForcedHit>();
                        list.Add(new UpcomingForcedHit
                        {
                            ActionIndex = act.ActionIndex,
                            PressTimeSec = pressSec,
                            MinBusyEndSec = minRelSec + keyCooldownSec,
                            DesiredHand = desiredHand,
                            HandLocked = handLocked,
                            ForcedKey = forcedKey
                        });
                    }
                }
            }

            return list;
        }

        private static bool TrySelectFeasibleCandidate(
            List<(Key16Slot Slot, bool IsPreferredHand, bool IsPreferredSlot)> candidates,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            KeyBudgetReservations reservations,
            List<UpcomingForcedHit> upcomingForced,
            int upcomingForcedStartIdx,
            bool currentIsMandatoryHold,
            double currentMinReleaseSec,
            HashSet<VirtualKeyCode> usedDistinctKeys,
            int usedLeftKeys,
            int usedRightKeys,
            HashSet<int> usedSlotsThisChord,
            HashSet<ActuatorId> usedActuatorsThisChord,
            Dictionary<VirtualKeyCode, List<ActiveOccupant>> keyHistory,
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            List<PlannedHit> hits,
            double pressTimeSec,
            double keyCooldownSec,
            double actSwitchSec,
            double minHoldSec,
            double planningScale,
            bool allowHoldShortening,
            int? explicitHandCap,
            int leftUsedInTabub,
            int rightUsedInTabub,
            out Key16Slot chosenSlot,
            out ActuatorId chosenActuator,
            out string resolutionNote)
        {
            bool hasUpcomingForced = upcomingForced != null && upcomingForcedStartIdx < upcomingForced.Count;

            if (hasUpcomingForced)
            {
                // Pass 1a: Strict feasibility with zero hold shortening, avoiding preemption of upcoming forced hits
                if (SearchCandidates(false, true, out chosenSlot, out chosenActuator, out resolutionNote))
                    return true;

                // Pass 1b: Allow shortening earlier ordinary keys while still avoiding preemption of upcoming forced hits
                if (allowHoldShortening && SearchCandidates(true, true, out chosenSlot, out chosenActuator, out resolutionNote))
                    return true;
            }

            // Pass 2a: Strict feasibility with zero hold shortening (fallback if every feasible choice preempts a forced hit)
            if (SearchCandidates(false, false, out chosenSlot, out chosenActuator, out resolutionNote))
                return true;

            // Pass 2b: If enabled, allow shortening earlier ORDINARY (non-Hold!) keys down to MinHoldMs to free keys/actuators
            if (allowHoldShortening && SearchCandidates(true, false, out chosenSlot, out chosenActuator, out resolutionNote))
                return true;

            chosenSlot = null;
            chosenActuator = default;
            resolutionNote = "NoFeasibleCandidate";
            return false;

            bool SearchCandidates(bool permitShortening, bool avoidForcedPreemption, out Key16Slot outSlot, out ActuatorId outAct, out string outNote)
            {
                foreach (var cand in candidates)
                {
                    var slot = cand.Slot;
                    if (!budget.IsSlotAllowed(slot.SlotIndex)) continue;
                    if (usedSlotsThisChord.Contains(slot.SlotIndex)) continue;

                    // Enforce explicit per-hand cap from TileOverrideRule even when hand is locked or chord exceeds cap!
                    if (explicitHandCap.HasValue)
                    {
                        int usedForHand = slot.Hand == HandSide.Left ? leftUsedInTabub : rightUsedInTabub;
                        if (usedForHand >= explicitHandCap.Value)
                            continue;
                    }

                    // Global total distinct key conservation check (no forced 2+2!) + downstream forced-override reservation check
                    if (!usedDistinctKeys.Contains(slot.PhysicalKey))
                    {
                        if (usedDistinctKeys.Count >= budget.TotalDistinctKeyLimit)
                            continue;

                        if (reservations != null)
                        {
                            int remSlotsAfter = budget.TotalDistinctKeyLimit - (usedDistinctKeys.Count + 1);
                            int unusedForcedLeftAfter = 0;
                            foreach (var fk in reservations.ForcedLeftKeys)
                            {
                                if (fk != slot.PhysicalKey && !usedDistinctKeys.Contains(fk))
                                    unusedForcedLeftAfter++;
                            }
                            int unusedForcedRightAfter = 0;
                            foreach (var fk in reservations.ForcedRightKeys)
                            {
                                if (fk != slot.PhysicalKey && !usedDistinctKeys.Contains(fk))
                                    unusedForcedRightAfter++;
                            }

                            int usedLeftAfter = usedLeftKeys + (slot.Hand == HandSide.Left ? 1 : 0);
                            int usedRightAfter = usedRightKeys + (slot.Hand == HandSide.Right ? 1 : 0);
                            int extraLeftNeeded = Math.Max(0, reservations.MinRequiredLeft - (usedLeftAfter + unusedForcedLeftAfter));
                            int extraRightNeeded = Math.Max(0, reservations.MinRequiredRight - (usedRightAfter + unusedForcedRightAfter));
                            int stillNeededReservedAfter = unusedForcedLeftAfter + unusedForcedRightAfter + extraLeftNeeded + extraRightNeeded;

                            if (remSlotsAfter < stillNeededReservedAfter)
                                continue;
                        }
                    }

                    // Check physical key cooldown feasibility across all active occupants of this physical key
                    if (!CheckKeyFeasible(keyHistory, slot.PhysicalKey, pressTimeSec, keyCooldownSec, minHoldSec, permitShortening, out List<ActiveOccupant> keyShortenTargets))
                        continue;

                    // Check each candidate actuator of this slot
                    foreach (var actuator in slot.GetEffectiveCandidates())
                    {
                        if (usedActuatorsThisChord.Contains(actuator))
                        {
                            // Only allowed within the same chord if an explicit SimultaneousDoublePress pair rule authorizes it!
                            bool chordPairOk = false;
                            int pairedSlot = -1;
                            foreach (int sIdx in usedSlotsThisChord)
                            {
                                if (layout.AllowedActuatorPairs.Any(r => r.Matches(actuator, sIdx, slot.SlotIndex, allowSimultaneousOnly: true)))
                                {
                                    chordPairOk = true;
                                    pairedSlot = sIdx;
                                    break;
                                }
                            }
                            if (!chordPairOk) continue;

                            if (avoidForcedPreemption && WouldPreemptUpcomingForcedHit(
                                slot, actuator, pressTimeSec, currentIsMandatoryHold, currentMinReleaseSec,
                                upcomingForced, upcomingForcedStartIdx,
                                layout, budget, reservations, usedDistinctKeys, usedLeftKeys, usedRightKeys,
                                keyHistory, actuatorHistory, keyCooldownSec, actSwitchSec, minHoldSec, allowHoldShortening))
                            {
                                continue;
                            }

                            if (keyShortenTargets != null)
                            {
                                foreach (var kt in keyShortenTargets)
                                    ApplyShorteningIfNeeded(kt, pressTimeSec - keyCooldownSec, hits, planningScale);
                            }
                            outSlot = slot;
                            outAct = actuator;
                            outNote = $"DoublePress({actuator}:{layout.GetSlot(pairedSlot).DisplayLabel}+{slot.DisplayLabel})";
                            return true;
                        }

                        if (!CheckActuatorFeasible(actuatorHistory, layout, actuator, slot.SlotIndex, pressTimeSec, actSwitchSec, minHoldSec, permitShortening, out List<ActiveOccupant> actShortenTargets, out string pairNote))
                            continue;

                        if (avoidForcedPreemption && WouldPreemptUpcomingForcedHit(
                            slot, actuator, pressTimeSec, currentIsMandatoryHold, currentMinReleaseSec,
                            upcomingForced, upcomingForcedStartIdx,
                            layout, budget, reservations, usedDistinctKeys, usedLeftKeys, usedRightKeys,
                            keyHistory, actuatorHistory, keyCooldownSec, actSwitchSec, minHoldSec, allowHoldShortening))
                        {
                            continue;
                        }

                        // Commit any required ordinary-key shortening
                        bool shortenedAny = false;
                        if (keyShortenTargets != null)
                        {
                            foreach (var kt in keyShortenTargets)
                            {
                                ApplyShorteningIfNeeded(kt, pressTimeSec - keyCooldownSec, hits, planningScale);
                                shortenedAny = true;
                            }
                        }
                        if (actShortenTargets != null)
                        {
                            foreach (var at in actShortenTargets)
                            {
                                ApplyShorteningIfNeeded(at, pressTimeSec - actSwitchSec, hits, planningScale);
                                shortenedAny = true;
                            }
                        }

                        outSlot = slot;
                        outAct = actuator;

                        string tag = cand.IsPreferredSlot ? $"Pref({slot.DisplayLabel})"
                            : cand.IsPreferredHand ? $"AltFinger({slot.DisplayLabel})"
                            : $"HandOverflow({slot.Hand}:{slot.DisplayLabel})";
                        if (!string.IsNullOrEmpty(pairNote)) tag += "+" + pairNote;
                        if (shortenedAny) tag += "+ShortenedHold";
                        outNote = tag;
                        return true;
                    }
                }

                outSlot = null;
                outAct = default;
                outNote = "";
                return false;
            }
        }

        private static bool WouldPreemptUpcomingForcedHit(
            Key16Slot candidateSlot,
            ActuatorId candidateActuator,
            double pressTimeSec,
            bool currentIsMandatoryHold,
            double currentMinReleaseSec,
            List<UpcomingForcedHit> upcomingForced,
            int upcomingStartIdx,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            KeyBudgetReservations reservations,
            HashSet<VirtualKeyCode> usedDistinctKeys,
            int usedLeftKeys,
            int usedRightKeys,
            Dictionary<VirtualKeyCode, List<ActiveOccupant>> keyHistory,
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            double keyCooldownSec,
            double actSwitchSec,
            double minHoldSec,
            bool allowHoldShortening)
        {
            double minKeyBusyEndSec = currentMinReleaseSec + keyCooldownSec;
            double minActBusyEndSec = currentMinReleaseSec + actSwitchSec;
            double candidateHorizonSec = Math.Max(minKeyBusyEndSec, minActBusyEndSec);

            bool consumesNewBudgetKey = !usedDistinctKeys.Contains(candidateSlot.PhysicalKey);
            double maxScanHorizonSec = candidateHorizonSec;
            if (consumesNewBudgetKey && budget.TotalDistinctKeyLimit < 16)
            {
                // If taking a new key consumes tight total budget while an opposite-hand key is currently held/cooling,
                // extend the scan through that opposite-hand occupant's minimum busy end so we never starve its upcoming forced hit.
                HandSide otherHand = PatternAndTabubSegmenter.Opposite(candidateSlot.Hand);
                foreach (int sIdx in budget.AllowedSlotIndices)
                {
                    if (sIdx < 0 || sIdx >= layout.Slots.Length) continue;
                    var s = layout.Slots[sIdx];
                    if (s.Hand != otherHand || !usedDistinctKeys.Contains(s.PhysicalKey)) continue;
                    if (!keyHistory.TryGetValue(s.PhysicalKey, out var occs)) continue;
                    for (int oi = occs.Count - 1; oi >= 0; oi--)
                    {
                        var occ = occs[oi];
                        double occMinRel = (occ.IsMandatoryHold || !allowHoldShortening)
                            ? occ.ReleaseTimeSec
                            : Math.Min(occ.ReleaseTimeSec, occ.PressTimeSec + minHoldSec);
                        double occBusyEnd = occMinRel + keyCooldownSec;
                        if (occBusyEnd > maxScanHorizonSec)
                            maxScanHorizonSec = occBusyEnd;
                    }
                }
            }

            for (int uIdx = upcomingStartIdx; uIdx < upcomingForced.Count; uIdx++)
            {
                var u = upcomingForced[uIdx];
                if (u.PressTimeSec >= maxScanHorizonSec - 1e-6)
                    break;

                bool withinCandidateHorizon = u.PressTimeSec < candidateHorizonSec - 1e-6;

                // 1) Direct ForcePhysicalKey preemption
                if (u.ForcedKey.HasValue && withinCandidateHorizon)
                {
                    if (u.ForcedKey.Value == candidateSlot.PhysicalKey && u.PressTimeSec < minKeyBusyEndSec - 1e-6)
                        return true;

                    var forcedSlot = layout.FindSlotByPhysicalKey(u.ForcedKey.Value);
                    if (forcedSlot != null && u.PressTimeSec < minActBusyEndSec - 1e-6)
                    {
                        bool anyActFree = false;
                        foreach (var actCand in forcedSlot.GetEffectiveCandidates())
                        {
                            if (IsCandidateActuatorFreeAtFuture(
                                actCand, forcedSlot.SlotIndex, u.PressTimeSec,
                                candidateSlot, candidateActuator, pressTimeSec, currentIsMandatoryHold, minActBusyEndSec,
                                layout, actuatorHistory, actSwitchSec, minHoldSec, allowHoldShortening))
                            {
                                anyActFree = true;
                                break;
                            }
                        }
                        if (!anyActFree)
                            return true;
                    }
                    continue;
                }

                // 2) Forced-hand capacity preemption (same-hand cooldown/actuator exhaustion OR tight-budget starvation)
                if (!u.HandLocked)
                    continue;
                if (u.DesiredHand == candidateSlot.Hand && !withinCandidateHorizon)
                    continue;
                if (u.DesiredHand != candidateSlot.Hand && !consumesNewBudgetKey)
                    continue;

                HandSide targetHand = u.DesiredHand;

                // Count forced hits on targetHand whose minimum busy intervals overlap u.PressTimeSec (including u itself)
                int demandAtU = 0;
                for (int vIdx = upcomingStartIdx; vIdx < upcomingForced.Count; vIdx++)
                {
                    var v = upcomingForced[vIdx];
                    if (v.PressTimeSec > u.PressTimeSec + 1e-6)
                        break;
                    if (v.DesiredHand == targetHand && v.MinBusyEndSec > u.PressTimeSec + 1e-6)
                        demandAtU++;
                }
                if (demandAtU <= 0) continue;

                int availableOnHand = CountAvailableKeysOnHandAfterCandidate(
                    targetHand, u.PressTimeSec,
                    candidateSlot, candidateActuator, pressTimeSec, currentIsMandatoryHold, minKeyBusyEndSec, minActBusyEndSec,
                    layout, budget, reservations, usedDistinctKeys, usedLeftKeys, usedRightKeys,
                    keyHistory, actuatorHistory, keyCooldownSec, actSwitchSec, minHoldSec, allowHoldShortening);

                if (availableOnHand < demandAtU)
                    return true;
            }

            return false;
        }

        private static int CountAvailableKeysOnHandAfterCandidate(
            HandSide targetHand,
            double futureTimeSec,
            Key16Slot candidateSlot,
            ActuatorId candidateActuator,
            double candidatePressSec,
            bool candidateIsMandatoryHold,
            double candidateMinKeyBusyEndSec,
            double candidateMinActBusyEndSec,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            KeyBudgetReservations reservations,
            HashSet<VirtualKeyCode> usedDistinctKeys,
            int usedLeftKeys,
            int usedRightKeys,
            Dictionary<VirtualKeyCode, List<ActiveOccupant>> keyHistory,
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            double keyCooldownSec,
            double actSwitchSec,
            double minHoldSec,
            bool allowHoldShortening)
        {
            bool candidateIsNew = !usedDistinctKeys.Contains(candidateSlot.PhysicalKey);
            int usedCountAfter = usedDistinctKeys.Count + (candidateIsNew ? 1 : 0);
            int remTotalBudgetAfter = Math.Max(0, budget.TotalDistinctKeyLimit - usedCountAfter);

            // Subtract remaining slots reserved for the opposite hand so we don't double-count budget across hands
            int reservedForOppositeHand = 0;
            if (reservations != null)
            {
                HandSide oppositeHand = PatternAndTabubSegmenter.Opposite(targetHand);
                var oppForcedSet = oppositeHand == HandSide.Left ? reservations.ForcedLeftKeys : reservations.ForcedRightKeys;
                int oppMinReq = oppositeHand == HandSide.Left ? reservations.MinRequiredLeft : reservations.MinRequiredRight;
                int oppUsedAfter = (oppositeHand == HandSide.Left ? usedLeftKeys : usedRightKeys)
                    + (candidateIsNew && candidateSlot.Hand == oppositeHand ? 1 : 0);

                int unusedForcedOpp = 0;
                foreach (var fk in oppForcedSet)
                {
                    if (fk != candidateSlot.PhysicalKey && !usedDistinctKeys.Contains(fk))
                        unusedForcedOpp++;
                }
                int extraOpp = Math.Max(0, oppMinReq - (oppUsedAfter + unusedForcedOpp));
                reservedForOppositeHand = unusedForcedOpp + extraOpp;
            }

            int remBudgetForTargetHand = Math.Max(0, remTotalBudgetAfter - reservedForOppositeHand);
            int alreadyUsedFree = 0;
            int unusedFeasible = 0;

            foreach (int slotIdx in budget.AllowedSlotIndices)
            {
                if (slotIdx < 0 || slotIdx >= layout.Slots.Length) continue;
                var s = layout.Slots[slotIdx];
                if (s.Hand != targetHand) continue;

                bool isUsedAfter = usedDistinctKeys.Contains(s.PhysicalKey) || s.PhysicalKey == candidateSlot.PhysicalKey;

                // Key feasibility at futureTimeSec (including candidateSlot's own busy interval!)
                if (s.PhysicalKey == candidateSlot.PhysicalKey && futureTimeSec < candidateMinKeyBusyEndSec - 1e-6)
                    continue;
                if (!IsKeyFeasibleReadOnly(keyHistory, s.PhysicalKey, futureTimeSec, keyCooldownSec, minHoldSec, allowHoldShortening))
                    continue;

                // Actuator feasibility at futureTimeSec (including candidateActuator's own busy interval!)
                bool hasFreeActuator = false;
                foreach (var actCand in s.GetEffectiveCandidates())
                {
                    if (IsCandidateActuatorFreeAtFuture(
                        actCand, s.SlotIndex, futureTimeSec,
                        candidateSlot, candidateActuator, candidatePressSec, candidateIsMandatoryHold, candidateMinActBusyEndSec,
                        layout, actuatorHistory, actSwitchSec, minHoldSec, allowHoldShortening))
                    {
                        hasFreeActuator = true;
                        break;
                    }
                }
                if (!hasFreeActuator)
                    continue;

                if (isUsedAfter) alreadyUsedFree++;
                else unusedFeasible++;
            }

            return alreadyUsedFree + Math.Min(remBudgetForTargetHand, unusedFeasible);
        }

        private static bool IsCandidateActuatorFreeAtFuture(
            ActuatorId actuator,
            int targetSlotIndex,
            double futureTimeSec,
            Key16Slot candidateSlot,
            ActuatorId candidateActuator,
            double candidatePressSec,
            bool candidateIsMandatoryHold,
            double candidateMinActBusyEndSec,
            Key16Layout layout,
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            double actSwitchSec,
            double minHoldSec,
            bool allowHoldShortening)
        {
            if (actuator == candidateActuator && futureTimeSec < candidateMinActBusyEndSec - 1e-6)
            {
                bool pairedWithCandidate = false;
                if (candidateSlot.SlotIndex != targetSlotIndex)
                {
                    foreach (var rule in layout.AllowedActuatorPairs)
                    {
                        if (candidateIsMandatoryHold && rule.Kind == ActuatorPairKind.RollSlide)
                            continue;
                        if (rule.Matches(actuator, candidateSlot.SlotIndex, targetSlotIndex) &&
                            (futureTimeSec - candidatePressSec) * 1000.0 >= rule.MinTransitionMs - 1e-4)
                        {
                            pairedWithCandidate = true;
                            break;
                        }
                    }
                }
                if (!pairedWithCandidate)
                    return false;
            }

            return IsActuatorFeasibleReadOnly(actuatorHistory, layout, actuator, targetSlotIndex, futureTimeSec, actSwitchSec, minHoldSec, allowHoldShortening);
        }

        private static bool IsKeyFeasibleReadOnly(
            Dictionary<VirtualKeyCode, List<ActiveOccupant>> keyHistory,
            VirtualKeyCode key,
            double pressTimeSec,
            double keyCooldownSec,
            double minHoldSec,
            bool permitShortening)
        {
            if (!keyHistory.TryGetValue(key, out var list) || list.Count == 0)
                return true;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var occ = list[i];
                if (pressTimeSec >= occ.ReleaseTimeSec + keyCooldownSec - 1e-6)
                    continue;
                if (occ.IsMandatoryHold || !permitShortening)
                    return false;
                if (pressTimeSec - keyCooldownSec < occ.PressTimeSec + minHoldSec - 1e-6)
                    return false;
            }
            return true;
        }

        private static bool IsActuatorFeasibleReadOnly(
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            Key16Layout layout,
            ActuatorId actuator,
            int targetSlotIndex,
            double pressTimeSec,
            double actSwitchSec,
            double minHoldSec,
            bool permitShortening)
        {
            if (!actuatorHistory.TryGetValue(actuator, out var list) || list.Count == 0)
                return true;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var occ = list[i];
                if (pressTimeSec >= occ.ReleaseTimeSec + actSwitchSec - 1e-6)
                    continue;

                bool pairedOk = false;
                if (occ.SlotIndex != targetSlotIndex)
                {
                    foreach (var rule in layout.AllowedActuatorPairs)
                    {
                        if (occ.IsMandatoryHold && rule.Kind == ActuatorPairKind.RollSlide)
                            continue;
                        if (rule.Matches(actuator, occ.SlotIndex, targetSlotIndex) &&
                            (pressTimeSec - occ.PressTimeSec) * 1000.0 >= rule.MinTransitionMs - 1e-4)
                        {
                            pairedOk = true;
                            break;
                        }
                    }
                }
                if (pairedOk) continue;

                if (occ.IsMandatoryHold || !permitShortening)
                    return false;
                if (pressTimeSec - actSwitchSec < occ.PressTimeSec + minHoldSec - 1e-6)
                    return false;
            }
            return true;
        }

        private static bool CheckKeyFeasible(
            Dictionary<VirtualKeyCode, List<ActiveOccupant>> keyHistory,
            VirtualKeyCode key,
            double pressTimeSec,
            double keyCooldownSec,
            double minHoldSec,
            bool permitShortening,
            out List<ActiveOccupant> shortenTargets)
        {
            shortenTargets = null;
            if (!keyHistory.TryGetValue(key, out var list) || list.Count == 0)
                return true;

            // Prune long-expired entries (keeps list O(1) while preserving any active long holds)
            double pruneBefore = pressTimeSec - keyCooldownSec - 0.100;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].ReleaseTimeSec < pruneBefore)
                    list.RemoveAt(i);
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var occ = list[i];
                if (pressTimeSec >= occ.ReleaseTimeSec + keyCooldownSec - 1e-6)
                    continue;

                // Mandatory holds MUST NEVER be truncated!
                if (occ.IsMandatoryHold || !permitShortening)
                    return false;

                double maxAllowedRelease = pressTimeSec - keyCooldownSec;
                if (maxAllowedRelease >= occ.PressTimeSec + minHoldSec - 1e-6)
                {
                    if (shortenTargets == null) shortenTargets = new List<ActiveOccupant>(2);
                    shortenTargets.Add(occ);
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CheckActuatorFeasible(
            Dictionary<ActuatorId, List<ActiveOccupant>> actuatorHistory,
            Key16Layout layout,
            ActuatorId actuator,
            int targetSlotIndex,
            double pressTimeSec,
            double actSwitchSec,
            double minHoldSec,
            bool permitShortening,
            out List<ActiveOccupant> shortenTargets,
            out string pairNote)
        {
            shortenTargets = null;
            pairNote = null;
            if (!actuatorHistory.TryGetValue(actuator, out var list) || list.Count == 0)
                return true;

            // Prune long-expired occupants while retaining ALL still-active holds (fixes hidden-hold bug when a
            // shorter double-press/slide occupant was appended after an ongoing mandatory hold!).
            double pruneBefore = pressTimeSec - actSwitchSec - 0.100;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].ReleaseTimeSec < pruneBefore)
                    list.RemoveAt(i);
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var occ = list[i];

                // Already released with sufficient actuator switch clearance
                if (pressTimeSec >= occ.ReleaseTimeSec + actSwitchSec - 1e-6)
                    continue;

                // Check explicit directed ActuatorPairRule whitelist:
                // Never allow RollSlide away from an active Mandatory Hold (only SimultaneousDoublePress can share a held actuator!).
                bool pairedOk = false;
                if (occ.SlotIndex != targetSlotIndex)
                {
                    foreach (var rule in layout.AllowedActuatorPairs)
                    {
                        if (occ.IsMandatoryHold && rule.Kind == ActuatorPairKind.RollSlide)
                            continue;
                        if (rule.Matches(actuator, occ.SlotIndex, targetSlotIndex) &&
                            (pressTimeSec - occ.PressTimeSec) * 1000.0 >= rule.MinTransitionMs - 1e-4)
                        {
                            pairNote = $"{rule.Kind}({actuator}:{layout.GetSlot(occ.SlotIndex).DisplayLabel}->{layout.GetSlot(targetSlotIndex).DisplayLabel})";
                            pairedOk = true;
                            break;
                        }
                    }
                }
                if (pairedOk) continue;

                // Mandatory holds MUST NEVER be shortened!
                if (occ.IsMandatoryHold || !permitShortening)
                    return false;

                double maxAllowedRelease = pressTimeSec - actSwitchSec;
                if (maxAllowedRelease >= occ.PressTimeSec + minHoldSec - 1e-6)
                {
                    if (shortenTargets == null) shortenTargets = new List<ActiveOccupant>(2);
                    shortenTargets.Add(occ);
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        private static void ApplyShorteningIfNeeded(ActiveOccupant target, double newReleaseSec, List<PlannedHit> hits, double planningScale)
        {
            if (target == null || target.IsMandatoryHold) return;
            if (newReleaseSec >= target.ReleaseTimeSec) return;

            target.ReleaseTimeSec = newReleaseSec;
            var old = hits[target.HitListIndex];
            hits[target.HitListIndex] = new PlannedHit
            {
                ActionIndex = old.ActionIndex,
                TileIndex = old.TileIndex,
                ChordGroupId = old.ChordGroupId,
                ChordSize = old.ChordSize,
                TabubId = old.TabubId,
                TabubLength = old.TabubLength,
                IndexInTabub = old.IndexInTabub,
                Kind = old.Kind,
                TargetTime1xSec = old.TargetTime1xSec,
                PressTimeSec = old.PressTimeSec,
                ReleaseTime1xSec = newReleaseSec * planningScale,
                ReleaseTimeSec = newReleaseSec,
                ChartHoldEnd1xSec = old.ChartHoldEnd1xSec,
                IsMandatoryHold = old.IsMandatoryHold,
                AssignedHand = old.AssignedHand,
                SlotIndex = old.SlotIndex,
                PhysicalKey = old.PhysicalKey,
                KeyLabel = old.KeyLabel,
                ResolvedActuator = old.ResolvedActuator,
                ActiveTier = old.ActiveTier,
                IsExecutable = old.IsExecutable,
                SelectionReason = old.SelectionReason + " [HoldShortenedForNext]",
                DiagnosticWarning = old.DiagnosticWarning
            };
        }

        private static List<(Key16Slot Slot, bool IsPreferredHand, bool IsPreferredSlot)> BuildOrderedCandidateSlots(
            Key16Layout layout,
            HandSide primaryHand,
            HandSide altHand,
            int preferredSlot,
            int[] primaryShortSeq,
            int[] primaryFullSeq,
            int[] altShortSeq,
            int[] altFullSeq,
            VirtualKeyCode? forcedKey,
            bool handLocked)
        {
            var result = new List<(Key16Slot, bool, bool)>(16);
            var added = new HashSet<int>();

            if (forcedKey.HasValue)
            {
                var forcedSlot = layout.FindSlotByPhysicalKey(forcedKey.Value);
                if (forcedSlot != null && (!handLocked || forcedSlot.Hand == primaryHand))
                {
                    result.Add((forcedSlot, forcedSlot.Hand == primaryHand, true));
                }
                // Hard override on a specific physical key: never silently swap keys or violate ForceHand!
                return result;
            }

            void AddIdx(int idx, bool isPrefHand, bool isPrefSlot)
            {
                if (idx >= 0 && idx < layout.Slots.Length && added.Add(idx))
                    result.Add((layout.Slots[idx], isPrefHand, isPrefSlot));
            }

            AddIdx(preferredSlot, true, true);
            foreach (int s in primaryShortSeq) AddIdx(s, true, false);
            foreach (int s in primaryFullSeq) AddIdx(s, true, false);

            if (!handLocked)
            {
                foreach (int s in altShortSeq) AddIdx(s, false, false);
                foreach (int s in altFullSeq) AddIdx(s, false, false);
            }
            return result;
        }

        private static double ComputeInitialReleaseTimeSec(
            ExpandedInputAction act,
            double pressTimeSec,
            double nextTabubStartSec,
            int indexInTabub,
            int tabubLen,
            PlannerSettings settings,
            double nomHoldSec,
            double minHoldSec,
            double maxHoldSec,
            double planningScale)
        {
            if (act.IsMandatoryHold)
                return Math.Max(pressTimeSec + minHoldSec, act.MandatoryHoldEnd1xSec / planningScale);

            switch (settings.ReleaseMode)
            {
                case ReleaseMode.HandSwitchTogether:
                    double target = pressTimeSec + nomHoldSec;
                    if (!double.IsInfinity(nextTabubStartSec) && nextTabubStartSec > pressTimeSec + minHoldSec)
                        target = Math.Min(pressTimeSec + maxHoldSec, Math.Max(pressTimeSec + minHoldSec, nextTabubStartSec));
                    return target;

                case ReleaseMode.ModernReverse:
                    double step = settings.ReverseReleaseStepMs / 1000.0;
                    double extra = (tabubLen - 1 - indexInTabub) * step;
                    return Math.Min(pressTimeSec + maxHoldSec, pressTimeSec + nomHoldSec + extra);

                case ReleaseMode.FixedAdaptive:
                default:
                    return pressTimeSec + nomHoldSec;
            }
        }

        private static void RefineTabubReleaseWave(
            List<ActiveOccupant> tabOccupants,
            List<PlannedHit> hits,
            PlannerSettings settings,
            double nextTabubStartSec,
            double minHoldSec,
            double maxHoldSec,
            double planningScale)
        {
            if (tabOccupants.Count <= 1) return;
            if (settings.ReleaseMode == ReleaseMode.FixedAdaptive) return;

            var ordinary = tabOccupants.Where(o => !o.IsMandatoryHold).ToList();
            if (ordinary.Count <= 1) return;

            double firstPress = ordinary[0].PressTimeSec;
            double lastPress = ordinary[ordinary.Count - 1].PressTimeSec;

            if (settings.ReleaseMode == ReleaseMode.HandSwitchTogether)
            {
                double waveRelease = Math.Min(firstPress + maxHoldSec, Math.Max(lastPress + minHoldSec, firstPress + settings.NominalHoldMs / 1000.0));
                if (!double.IsInfinity(nextTabubStartSec))
                {
                    double clampedToSwitch = Math.Max(lastPress + minHoldSec, nextTabubStartSec);
                    waveRelease = Math.Min(waveRelease, clampedToSwitch);
                }

                double spreadStep = settings.TogetherReleaseSpreadMs / 1000.0;
                for (int i = 0; i < ordinary.Count; i++)
                {
                    var occ = ordinary[i];
                    // Never extend beyond a previously shortened constraint!
                    double desired = Math.Min(occ.ReleaseTimeSec, Math.Max(occ.PressTimeSec + minHoldSec, waveRelease + i * spreadStep));
                    if (desired < occ.ReleaseTimeSec - 1e-6)
                        ApplyShorteningIfNeeded(occ, desired, hits, planningScale);
                }
            }
            else if (settings.ReleaseMode == ReleaseMode.ModernReverse)
            {
                // Reverse LIFO wave: last pressed releases first, first pressed releases last!
                double baseRel = lastPress + minHoldSec;
                double step = settings.ReverseReleaseStepMs / 1000.0;
                for (int i = ordinary.Count - 1; i >= 0; i--)
                {
                    var occ = ordinary[i];
                    int reverseRank = (ordinary.Count - 1) - i;
                    double desired = Math.Min(occ.PressTimeSec + maxHoldSec, baseRel + reverseRank * step);
                    desired = Math.Max(occ.PressTimeSec + minHoldSec, desired);
                    // Only shorten or adjust if it stays below already-clamped ceiling
                    if (desired < occ.ReleaseTimeSec - 1e-6)
                        ApplyShorteningIfNeeded(occ, desired, hits, planningScale);
                }
            }
        }

        private static void EnforceFinalKeyPairingInvariants(
            List<PlannedHit> hits,
            double minHoldSec,
            double keyCooldownSec,
            double planningScale)
        {
            var lastByKey = new Dictionary<VirtualKeyCode, int>();
            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                if (!h.IsExecutable) continue;

                if (lastByKey.TryGetValue(h.PhysicalKey, out int prevIdx))
                {
                    var prev = hits[prevIdx];
                    double maxPrevRel = h.PressTimeSec - Math.Min(keyCooldownSec, 0.002);
                    if (!prev.IsMandatoryHold && prev.ReleaseTimeSec > maxPrevRel)
                    {
                        double upperSafe = Math.Max(prev.PressTimeSec + 0.0005, h.PressTimeSec - 0.0005);
                        double clamped = Math.Min(upperSafe, Math.Max(prev.PressTimeSec + 0.005, maxPrevRel));
                        hits[prevIdx] = new PlannedHit
                        {
                            ActionIndex = prev.ActionIndex,
                            TileIndex = prev.TileIndex,
                            ChordGroupId = prev.ChordGroupId,
                            ChordSize = prev.ChordSize,
                            TabubId = prev.TabubId,
                            TabubLength = prev.TabubLength,
                            IndexInTabub = prev.IndexInTabub,
                            Kind = prev.Kind,
                            TargetTime1xSec = prev.TargetTime1xSec,
                            PressTimeSec = prev.PressTimeSec,
                            ReleaseTime1xSec = clamped * planningScale,
                            ReleaseTimeSec = clamped,
                            ChartHoldEnd1xSec = prev.ChartHoldEnd1xSec,
                            IsMandatoryHold = prev.IsMandatoryHold,
                            AssignedHand = prev.AssignedHand,
                            SlotIndex = prev.SlotIndex,
                            PhysicalKey = prev.PhysicalKey,
                            KeyLabel = prev.KeyLabel,
                            ResolvedActuator = prev.ResolvedActuator,
                            ActiveTier = prev.ActiveTier,
                            IsExecutable = prev.IsExecutable,
                            SelectionReason = prev.SelectionReason,
                            DiagnosticWarning = prev.DiagnosticWarning
                        };
                    }
                }
                lastByKey[h.PhysicalKey] = i;
            }
        }

        private static List<ScheduledKeyEvent> BuildScheduledEvents(IReadOnlyList<PlannedHit> hits)
        {
            var events = new List<ScheduledKeyEvent>(hits.Count * 2);
            int nextId = 0;
            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                events.Add(new ScheduledKeyEvent
                {
                    EventId = nextId++,
                    ActionIndex = h.ActionIndex,
                    TileIndex = h.TileIndex,
                    ChordGroupId = h.ChordGroupId,
                    TabubId = h.TabubId,
                    Kind = ScheduledKeyEventKind.KeyDown,
                    TargetTimeSec = h.PressTimeSec,
                    TargetTime1xSec = h.TargetTime1xSec,
                    ChartHoldEnd1xSec = h.ChartHoldEnd1xSec,
                    Hand = h.AssignedHand,
                    SlotIndex = h.SlotIndex,
                    PhysicalKey = h.PhysicalKey,
                    KeyLabel = h.KeyLabel,
                    Actuator = h.ResolvedActuator,
                    IsMandatoryHold = h.IsMandatoryHold,
                    IsExecutable = h.IsExecutable
                });
                events.Add(new ScheduledKeyEvent
                {
                    EventId = nextId++,
                    ActionIndex = h.ActionIndex,
                    TileIndex = h.TileIndex,
                    ChordGroupId = h.ChordGroupId,
                    TabubId = h.TabubId,
                    Kind = ScheduledKeyEventKind.KeyUp,
                    TargetTimeSec = h.ReleaseTimeSec,
                    TargetTime1xSec = h.ReleaseTime1xSec,
                    ChartHoldEnd1xSec = h.ChartHoldEnd1xSec,
                    Hand = h.AssignedHand,
                    SlotIndex = h.SlotIndex,
                    PhysicalKey = h.PhysicalKey,
                    KeyLabel = h.KeyLabel,
                    Actuator = h.ResolvedActuator,
                    IsMandatoryHold = h.IsMandatoryHold,
                    IsExecutable = h.IsExecutable
                });
            }

            // Deterministic ordering: TargetTimeSec ascending; at EQUAL timestamp, KeyUp STRICTLY precedes KeyDown!
            events.Sort((a, b) =>
            {
                int cmp = a.TargetTimeSec.CompareTo(b.TargetTimeSec);
                if (cmp != 0) return cmp;
                cmp = a.Kind.CompareTo(b.Kind); // KeyUp (0) < KeyDown (1)
                if (cmp != 0) return cmp;
                cmp = a.ActionIndex.CompareTo(b.ActionIndex);
                if (cmp != 0) return cmp;
                return a.EventId.CompareTo(b.EventId);
            });
            return events;
        }

        /// <summary>
        /// Projects a cached 1.0x fingering plan onto a target playback speed (e.g. 0.5x practice or 2.0x speed-trial)
        /// preserving 100% identical Hands, Actuators, and Keys while scaling real-time timestamps
        /// and re-checking BOTH physical key cooldown AND actuator occupancy / slide whitelist / switch-time safety!
        /// </summary>
        private static FingeringPlan ProjectSpeedFromCached1x(
            FingeringPlan base1x,
            string chartName,
            PlannerSettings settings,
            Key16Layout layout,
            IReadOnlyList<ConfigValidationIssue> currentConfigIssues)
        {
            double speed = Math.Max(0.05, settings.PlaybackSpeed);
            double minHoldSec = settings.MinHoldMs / 1000.0;
            double maxHoldSec = settings.MaxHoldMs / 1000.0;
            double keyCooldownSec = settings.MinKeyResetCooldownMs / 1000.0;
            double actSwitchSec = settings.MinActuatorSwitchMs / 1000.0;

            var projectedHits = new List<PlannedHit>(base1x.Hits.Count);
            var diagnostics = new List<ConflictDiagnostic>(base1x.Diagnostics);
            var keyHistory = new Dictionary<VirtualKeyCode, List<ActiveOccupant>>();
            var actuatorHistory = new Dictionary<ActuatorId, List<ActiveOccupant>>();
            int currentChordGroupId = int.MinValue;
            var usedSlotsThisChord = new HashSet<int>();
            var usedActuatorsThisChord = new HashSet<ActuatorId>();

            for (int i = 0; i < base1x.Hits.Count; i++)
            {
                var h = base1x.Hits[i];
                if (h.ChordGroupId != currentChordGroupId)
                {
                    currentChordGroupId = h.ChordGroupId;
                    usedSlotsThisChord.Clear();
                    usedActuatorsThisChord.Clear();
                }

                double pressSec = h.TargetTime1xSec / speed;
                double baseOrdinaryDur = Math.Max(minHoldSec, h.ReleaseTime1xSec - h.TargetTime1xSec);
                double holdEnd1x = h.ChartHoldEnd1xSec ?? h.ReleaseTime1xSec;
                double relSec = h.IsMandatoryHold
                    ? Math.Max(pressSec + minHoldSec, holdEnd1x / speed)
                    : Math.Min(pressSec + maxHoldSec, Math.Max(pressSec + minHoldSec, pressSec + baseOrdinaryDur));

                bool exec = h.IsExecutable;
                string warn = h.DiagnosticWarning;

                if (exec)
                {
                    bool permitShortening = settings.AllowHoldShorteningForFeasibility;
                    List<ActiveOccupant> keyShortenTargets = null;
                    bool keyOk = !usedSlotsThisChord.Contains(h.SlotIndex)
                        && CheckKeyFeasible(keyHistory, h.PhysicalKey, pressSec, keyCooldownSec, minHoldSec, permitShortening, out keyShortenTargets);

                    if (!keyOk)
                    {
                        exec = false;
                        warn = $"在 {speed:F2}x 倍速下键 {h.KeyLabel} 实时冷却冲突（最小回弹冷却 {settings.MinKeyResetCooldownMs:F1}ms，无法安全压缩或受长按占用）。";
                        diagnostics.Add(new ConflictDiagnostic
                        {
                            TileIndex = h.TileIndex,
                            ActionIndex = h.ActionIndex,
                            Code = "SPEED_PROJECTED_COOLDOWN_CONFLICT",
                            Message = warn
                        });
                    }
                    else
                    {
                        bool chordActuatorOk = true;
                        if (usedActuatorsThisChord.Contains(h.ResolvedActuator))
                        {
                            chordActuatorOk = false;
                            foreach (int sIdx in usedSlotsThisChord)
                            {
                                if (layout.AllowedActuatorPairs.Any(r => r.Matches(h.ResolvedActuator, sIdx, h.SlotIndex, allowSimultaneousOnly: true)))
                                {
                                    chordActuatorOk = true;
                                    break;
                                }
                            }
                        }

                        List<ActiveOccupant> actShortenTargets = null;
                        bool actOk = chordActuatorOk
                            && CheckActuatorFeasible(actuatorHistory, layout, h.ResolvedActuator, h.SlotIndex, pressSec, actSwitchSec, minHoldSec, permitShortening, out actShortenTargets, out _);

                        if (!actOk)
                        {
                            exec = false;
                            warn = $"在 {speed:F2}x 倍速下施力部位 {h.ResolvedActuator}（键 {h.KeyLabel}）在 {pressSec * 1000:F1}ms 发生同指重叠或换指冷却不足（最小换指 {settings.MinActuatorSwitchMs:F1}ms），已禁止自动执行。";
                            diagnostics.Add(new ConflictDiagnostic
                            {
                                TileIndex = h.TileIndex,
                                ActionIndex = h.ActionIndex,
                                Code = "SPEED_PROJECTED_ACTUATOR_CONFLICT",
                                Message = warn
                            });
                        }
                        else
                        {
                            // Commit required ordinary-key shortenings ONLY after both key & actuator checks succeed!
                            if (keyShortenTargets != null)
                            {
                                double targetRel = pressSec - keyCooldownSec;
                                foreach (var kt in keyShortenTargets)
                                {
                                    if (!kt.IsMandatoryHold && targetRel < kt.ReleaseTimeSec)
                                    {
                                        kt.ReleaseTimeSec = targetRel;
                                        projectedHits[kt.HitListIndex] = CloneWithNewRelease(projectedHits[kt.HitListIndex], targetRel, speed);
                                    }
                                }
                            }
                            if (actShortenTargets != null)
                            {
                                double targetRel = pressSec - actSwitchSec;
                                foreach (var at in actShortenTargets)
                                {
                                    if (!at.IsMandatoryHold && targetRel < at.ReleaseTimeSec)
                                    {
                                        at.ReleaseTimeSec = targetRel;
                                        projectedHits[at.HitListIndex] = CloneWithNewRelease(projectedHits[at.HitListIndex], targetRel, speed);
                                    }
                                }
                            }
                        }
                    }
                }

                // Enforce universal invariant TargetTime1xSec == TargetTimeSec * speed for ALL hits (mandatory holds & ordinary taps),
                // while preserving ChartHoldEnd1xSec separately for chart hold-tail rules.
                double projectedRel1x = relSec * speed;

                int addedIdx = projectedHits.Count;
                projectedHits.Add(new PlannedHit
                {
                    ActionIndex = h.ActionIndex,
                    TileIndex = h.TileIndex,
                    ChordGroupId = h.ChordGroupId,
                    ChordSize = h.ChordSize,
                    TabubId = h.TabubId,
                    TabubLength = h.TabubLength,
                    IndexInTabub = h.IndexInTabub,
                    Kind = h.Kind,
                    TargetTime1xSec = h.TargetTime1xSec,
                    PressTimeSec = pressSec,
                    ReleaseTime1xSec = projectedRel1x,
                    ReleaseTimeSec = relSec,
                    ChartHoldEnd1xSec = h.ChartHoldEnd1xSec,
                    IsMandatoryHold = h.IsMandatoryHold,
                    AssignedHand = h.AssignedHand,
                    SlotIndex = h.SlotIndex,
                    PhysicalKey = h.PhysicalKey,
                    KeyLabel = h.KeyLabel,
                    ResolvedActuator = h.ResolvedActuator,
                    ActiveTier = h.ActiveTier,
                    IsExecutable = exec,
                    SelectionReason = h.SelectionReason + $" [SpeedProj:{speed:F2}x]",
                    DiagnosticWarning = warn
                });

                if (exec)
                {
                    var occ = new ActiveOccupant
                    {
                        HitListIndex = addedIdx,
                        SlotIndex = h.SlotIndex,
                        PhysicalKey = h.PhysicalKey,
                        Actuator = h.ResolvedActuator,
                        PressTimeSec = pressSec,
                        ReleaseTimeSec = relSec,
                        IsMandatoryHold = h.IsMandatoryHold,
                        TabubId = h.TabubId
                    };
                    AddOccupant(keyHistory, h.PhysicalKey, occ);
                    AddOccupant(actuatorHistory, h.ResolvedActuator, occ);
                    usedSlotsThisChord.Add(h.SlotIndex);
                    usedActuatorsThisChord.Add(h.ResolvedActuator);
                }
            }

            EnforceFinalKeyPairingInvariants(projectedHits, minHoldSec, keyCooldownSec, speed);

            return new FingeringPlan
            {
                CacheKey = base1x.CacheKey,
                ChartName = chartName,
                LayoutPresetId = base1x.LayoutPresetId,
                PlaybackSpeed = speed,
                Hits = projectedHits,
                Events = BuildScheduledEvents(projectedHits),
                UnsupportedSegments = base1x.UnsupportedSegments,
                Diagnostics = diagnostics,
                ConfigIssues = currentConfigIssues ?? base1x.ConfigIssues,
                DistinctKeysUsedCount = base1x.DistinctKeysUsedCount
            };
        }

        private static PlannedHit CloneWithNewRelease(PlannedHit h, double newRelSec, double speed)
            => new PlannedHit
            {
                ActionIndex = h.ActionIndex,
                TileIndex = h.TileIndex,
                ChordGroupId = h.ChordGroupId,
                ChordSize = h.ChordSize,
                TabubId = h.TabubId,
                TabubLength = h.TabubLength,
                IndexInTabub = h.IndexInTabub,
                Kind = h.Kind,
                TargetTime1xSec = h.TargetTime1xSec,
                PressTimeSec = h.PressTimeSec,
                ReleaseTime1xSec = newRelSec * speed,
                ReleaseTimeSec = newRelSec,
                ChartHoldEnd1xSec = h.ChartHoldEnd1xSec,
                IsMandatoryHold = h.IsMandatoryHold,
                AssignedHand = h.AssignedHand,
                SlotIndex = h.SlotIndex,
                PhysicalKey = h.PhysicalKey,
                KeyLabel = h.KeyLabel,
                ResolvedActuator = h.ResolvedActuator,
                ActiveTier = h.ActiveTier,
                IsExecutable = h.IsExecutable,
                SelectionReason = h.SelectionReason,
                DiagnosticWarning = h.DiagnosticWarning
            };

        private static KeyTier ClassifyTier(int tabubLen, Key16Slot slot, int distinctKeysSoFar, int groupsInTabub, bool adaptive)
        {
            if (slot.DisplayRow == 1 || tabubLen >= 5 || !adaptive) return KeyTier.K16;
            if (tabubLen >= 3 || slot.HandCol <= 1) return KeyTier.K8;
            if (tabubLen == 2 || slot.HandCol == 2) return KeyTier.K4;
            return KeyTier.K2;
        }

        private static TileOverrideRule FindTileOverride(PlannerSettings settings, int tileIndex)
        {
            if (settings.TileOverrides == null) return null;
            TileOverrideRule matched = null;
            for (int i = 0; i < settings.TileOverrides.Count; i++)
            {
                var r = settings.TileOverrides[i];
                if (r.AppliesToTile(tileIndex) && (matched == null || r.StartTileIndex >= matched.StartTileIndex))
                    matched = r;
            }
            return matched;
        }

        private static void AddOccupant<TKey>(Dictionary<TKey, List<ActiveOccupant>> dict, TKey key, ActiveOccupant occ)
        {
            if (!dict.TryGetValue(key, out var list))
            {
                list = new List<ActiveOccupant>();
                dict[key] = list;
            }
            list.Add(occ);
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static bool HasNonFiniteNumericSettings(PlannerSettings s)
        {
            return !IsFinite(s.PlaybackSpeed)
                || !IsFinite(s.MaxIndexBpm)
                || !IsFinite(s.FixedIdleResetMs)
                || !IsFinite(s.NeverRollBpm)
                || !IsFinite(s.AlwaysRollBpm)
                || !IsFinite(s.NeverIndexBpm)
                || !IsFinite(s.AlwaysIndexBpm)
                || !IsFinite(s.HoldTimeBpm)
                || !IsFinite(s.MinHoldMs)
                || !IsFinite(s.MaxHoldMs)
                || !IsFinite(s.MinKeyResetCooldownMs)
                || !IsFinite(s.MinActuatorSwitchMs)
                || !IsFinite(s.ReverseReleaseStepMs)
                || !IsFinite(s.TogetherReleaseSpreadMs)
                || !IsFinite(s.JitterSigmaMs);
        }

        private static int PopCount16(int mask)
        {
            int v = mask & 0xFFFF;
            v = v - ((v >> 1) & 0x5555);
            v = (v & 0x3333) + ((v >> 2) & 0x3333);
            v = (v + (v >> 4)) & 0x0F0F;
            return (v + (v >> 8)) & 0x1F;
        }

        private sealed class RepairActionSpec
        {
            public ExpandedInputAction Action;
            public TabubSegment Tabub;
            public int TabubIndex;
            public int TabubId;
            public int TabubMemberCount;
            public int TabubGroupCount;
            public int IndexInTabub;
            public int ChordGroupId;
            public double PressTimeSec;
            public double PressTime1xSec;
            public double InitialReleaseSec;
            public double PostWaveReleaseSec;
            public double MinRelSameTabubSec;
            public double MinRelLaterTabubSec;
            public HandSide DesiredHand;
            public bool HandLocked;
            public VirtualKeyCode? ForcedKey;
            public int? ExplicitHandCap;
            public Key16Slot[] CandidateSlots;
            public bool[] CandidateIsPrefHand;
            public bool[] CandidateIsPrefSlot;
            public bool GreedyExecutable;
            public int GreedySlotIndex;
            public ActuatorId GreedyActuator;
        }

        private sealed class RepairLayoutMeta
        {
            public int SlotCount;
            public int KeyCount;
            public int[] SlotKeyId;
            public ushort AllowedSlotMask;
            public ushort UniqueAllowedKeyMask;
            public int UniqueAllowedKeyCount;
            public ushort AllowedLeftKeyMask;
            public ushort AllowedRightKeyMask;
            public int AllowedLeftKeyCount;
            public int AllowedRightKeyCount;
            public ushort[] SlotActMask;
            public ushort[] CompKeyMask;
            public ushort[] CompActUnionMask;
            public int[] CompSig;
            public int[] AllowedLeftSlots;
            public int[] AllowedRightSlots;
        }

        private readonly struct SearchStateKey : IEquatable<SearchStateKey>
        {
            public readonly int Index;
            public readonly ushort UsedKeyMask;
            public readonly byte TabubLeftUsed;
            public readonly byte TabubRightUsed;
            public readonly ushort ChordSlotsMask;
            public readonly ushort ChordActsMask;
            public readonly int[] ActiveTokens;
            public readonly int HashCode;

            public SearchStateKey(
                int index,
                ushort usedKeyMask,
                byte tabubLeftUsed,
                byte tabubRightUsed,
                ushort chordSlotsMask,
                ushort chordActsMask,
                int[] activeTokens)
            {
                Index = index;
                UsedKeyMask = usedKeyMask;
                TabubLeftUsed = tabubLeftUsed;
                TabubRightUsed = tabubRightUsed;
                ChordSlotsMask = chordSlotsMask;
                ChordActsMask = chordActsMask;
                ActiveTokens = activeTokens;

                unchecked
                {
                    int h = 17;
                    h = h * 31 + index;
                    h = h * 31 + usedKeyMask;
                    h = h * 31 + (tabubLeftUsed | (tabubRightUsed << 8));
                    h = h * 31 + (chordSlotsMask | (chordActsMask << 16));
                    for (int k = 0; k < activeTokens.Length; k++)
                        h = h * 31 + activeTokens[k];
                    HashCode = h;
                }
            }

            public bool Equals(SearchStateKey other)
            {
                if (HashCode != other.HashCode
                    || Index != other.Index
                    || UsedKeyMask != other.UsedKeyMask
                    || TabubLeftUsed != other.TabubLeftUsed
                    || TabubRightUsed != other.TabubRightUsed
                    || ChordSlotsMask != other.ChordSlotsMask
                    || ChordActsMask != other.ChordActsMask
                    || ActiveTokens.Length != other.ActiveTokens.Length)
                {
                    return false;
                }
                for (int k = 0; k < ActiveTokens.Length; k++)
                {
                    if (ActiveTokens[k] != other.ActiveTokens[k])
                        return false;
                }
                return true;
            }

            public override bool Equals(object obj) => obj is SearchStateKey other && Equals(other);
            public override int GetHashCode() => HashCode;
        }

        private sealed class DfsFrame
        {
            public bool Initialized;
            public ushort UsedKeyMask;
            public int LeftUsedInTabub;
            public int RightUsedInTabub;
            public ushort ChordSlotsMask;
            public ushort ChordActsMask;
            public int CandCursor;
            public int ActCursor;
            public bool HasPushedChild;

            public int ChosenKeyId;
            public int ChosenActIdx;
            public int PrevLastActionOnKey;

            public bool CurrentCandIsNewKey;
            public ushort CurrentCandNextUsedMask;
            public bool TriedAnyActForCurrentCand;

            public ushort FutureForcedKeyMask;
            public ushort ActiveActMask;
            public int DisjointLeftCount;
            public int DisjointRightCount;
            public ushort DisjointLeftSlotsMask;
            public ushort DisjointRightSlotsMask;
            public bool TriedDomFreshLeft;
            public bool TriedDomFreshRight;
            public int TriedCompSigCount;
            public readonly int[] TriedCompSigs = new int[16];
            public SearchStateKey StateKey;
        }

        private static bool TryRepairInfeasiblePlan(
            List<TabubSegment> tabubs,
            List<PlannedHit> greedyHits,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            PlannerSettings settings,
            double nomHoldSec,
            double minHoldSec,
            double maxHoldSec,
            double keyCooldownSec,
            double actSwitchSec,
            double planningScale,
            out List<PlannedHit> repairedHits,
            out int repairedDistinctCount)
        {
            repairedHits = null;
            repairedDistinctCount = 0;

            if (layout.Slots == null || layout.Slots.Length == 0 || layout.Slots.Length > 16 || greedyHits.Count == 0)
                return false;
            if (budget.TotalDistinctKeyLimit <= 0 || budget.AllowedSlotIndices.Count == 0)
                return false;

            var meta = BuildRepairLayoutMeta(layout, budget);
            var specs = BuildRepairActionSpecs(
                tabubs, greedyHits, layout, budget, settings,
                nomHoldSec, minHoldSec, maxHoldSec, planningScale);
            if (specs == null || specs.Length != greedyHits.Count)
                return false;

            int n = specs.Length;

            // 1) Fast O(N) global necessary infeasibility pre-check + global suffix reservations
            ComputeSuffixReservations(
                specs, 0, n, meta, keyCooldownSec,
                out ushort[] globalSufForcedL, out ushort[] globalSufForcedR,
                out int[] globalSufMinReqL, out int[] globalSufMinReqR);

            if (!PassesGlobalFeasibilityPreCheck(
                specs, layout, budget, meta, keyCooldownSec, actSwitchSec,
                globalSufForcedL, globalSufForcedR, globalSufMinReqL, globalSufMinReqR))
            {
                return false;
            }

            // Precompute prefix max actuator busy end for O(1) early-stop in actuator stack scans
            var prefixMaxActBusyEnd = new double[n];
            double runMaxAct = double.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                double endSec = specs[i].InitialReleaseSec + actSwitchSec;
                if (endSec > runMaxAct) runMaxAct = endSec;
                prefixMaxActBusyEnd[i] = runMaxAct;
            }

            // 2) Compute clean component boundaries where no prior action can block >= i via cooldown, hold, actuator, chord, or capped tabub
            var isCleanBoundary = ComputeCleanComponentBoundaries(specs, keyCooldownSec, actSwitchSec);

            int firstFailIdx = -1;
            for (int i = 0; i < n; i++)
            {
                if (!specs[i].GreedyExecutable)
                {
                    firstFailIdx = i;
                    break;
                }
            }
            if (firstFailIdx < 0)
                return false;

            GetComponentBounds(isCleanBoundary, n, firstFailIdx, out int firstCompStart, out int firstCompEnd);

            var chosenSlots = new int[n];
            var chosenActs = new ActuatorId[n];
            bool hasTightBudget = budget.TotalDistinctKeyLimit < meta.UniqueAllowedKeyCount;

            // Fast Path 1: Entire chart is one connected component -> single exact explicit-stack DFS
            if (firstCompStart == 0 && firstCompEnd == n)
            {
                int nodes = 0;
                if (!SolveRange(
                    specs, 0, n, layout, budget, meta, prefixMaxActBusyEnd,
                    keyCooldownSec, actSwitchSec, 0,
                    globalSufForcedL, globalSufForcedR, globalSufMinReqL, globalSufMinReqR, 0,
                    250_000, 100_000, ref nodes, chosenSlots, chosenActs))
                {
                    return false;
                }

                return MaterializeRepairedPlan(
                    tabubs, specs, chosenSlots, chosenActs, layout, budget, settings,
                    nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, actSwitchSec, planningScale,
                    out repairedHits, out repairedDistinctCount);
            }

            // Fast Path 2: Unlimited global key budget -> components are 100% decoupled
            if (!hasTightBudget)
            {
                for (int i = 0; i < n; i++)
                {
                    chosenSlots[i] = specs[i].GreedySlotIndex;
                    chosenActs[i] = specs[i].GreedyActuator;
                }

                int compStart = 0;
                int totalNodes = 0;
                while (compStart < n)
                {
                    GetComponentBounds(isCleanBoundary, n, compStart, out int cs, out int ce);
                    bool compHasFailure = false;
                    for (int i = cs; i < ce; i++)
                    {
                        if (!specs[i].GreedyExecutable)
                        {
                            compHasFailure = true;
                            break;
                        }
                    }

                    if (compHasFailure)
                    {
                        ComputeSuffixReservations(
                            specs, cs, ce, meta, keyCooldownSec,
                            out ushort[] locFL, out ushort[] locFR, out int[] locReqL, out int[] locReqR);

                        int localNodes = 0;
                        if (!SolveRange(
                            specs, cs, ce, layout, budget, meta, prefixMaxActBusyEnd,
                            keyCooldownSec, actSwitchSec, 0,
                            locFL, locFR, locReqL, locReqR, cs,
                            50_000, 40_000, ref localNodes, chosenSlots, chosenActs))
                        {
                            return false;
                        }
                        totalNodes += localNodes;
                        if (totalNodes > 250_000)
                            return false;
                    }

                    compStart = ce;
                }

                return MaterializeRepairedPlan(
                    tabubs, specs, chosenSlots, chosenActs, layout, budget, settings,
                    nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, actSwitchSec, planningScale,
                    out repairedHits, out repairedDistinctCount);
            }

            // Fast Path 3: Multi-component + Tight Budget
            // Step A: Test failing component in isolation first (proves genuine local infeasibility in O(|C|) without backtracking prefix!)
            {
                ComputeSuffixReservations(
                    specs, firstCompStart, firstCompEnd, meta, keyCooldownSec,
                    out ushort[] isoFL, out ushort[] isoFR, out int[] isoReqL, out int[] isoReqR);
                int isoNodes = 0;
                if (!SolveRange(
                    specs, firstCompStart, firstCompEnd, layout, budget, meta, prefixMaxActBusyEnd,
                    keyCooldownSec, actSwitchSec, 0,
                    isoFL, isoFR, isoReqL, isoReqR, firstCompStart,
                    50_000, 40_000, ref isoNodes, chosenSlots, chosenActs))
                {
                    return false;
                }
            }

            // Step B (Stage 1): Component-by-component local repair keeping greedy prefix's usedKeyMask
            bool stage1Succeeded = true;
            ushort prefixMask = 0;
            int stage1Repairs = 0;
            int stage1TotalNodes = 0;

            int curStart = 0;
            while (curStart < n)
            {
                GetComponentBounds(isCleanBoundary, n, curStart, out int cs, out int ce);
                bool canReuseGreedy = true;
                ushort greedyCompMask = prefixMask;
                for (int i = cs; i < ce; i++)
                {
                    if (!specs[i].GreedyExecutable || specs[i].GreedySlotIndex < 0 || specs[i].GreedySlotIndex >= meta.SlotCount)
                    {
                        canReuseGreedy = false;
                        break;
                    }
                    greedyCompMask = (ushort)(greedyCompMask | (1 << meta.SlotKeyId[specs[i].GreedySlotIndex]));
                }

                if (canReuseGreedy && cs >= firstCompStart)
                {
                    if (PopCount16(greedyCompMask) > budget.TotalDistinctKeyLimit
                        || !SatisfiesSuffixReservations(greedyCompMask, ce, budget.TotalDistinctKeyLimit, meta, globalSufForcedL, globalSufForcedR, globalSufMinReqL, globalSufMinReqR, 0))
                    {
                        canReuseGreedy = false;
                    }
                }

                if (canReuseGreedy)
                {
                    for (int i = cs; i < ce; i++)
                    {
                        chosenSlots[i] = specs[i].GreedySlotIndex;
                        chosenActs[i] = specs[i].GreedyActuator;
                    }
                    prefixMask = greedyCompMask;
                }
                else
                {
                    stage1Repairs++;
                    if (stage1Repairs > 64 || stage1TotalNodes > 200_000)
                    {
                        stage1Succeeded = false;
                        break;
                    }

                    int localNodes = 0;
                    if (!SolveRange(
                        specs, cs, ce, layout, budget, meta, prefixMaxActBusyEnd,
                        keyCooldownSec, actSwitchSec, prefixMask,
                        globalSufForcedL, globalSufForcedR, globalSufMinReqL, globalSufMinReqR, 0,
                        50_000, 40_000, ref localNodes, chosenSlots, chosenActs))
                    {
                        stage1Succeeded = false;
                        break;
                    }
                    stage1TotalNodes += localNodes;
                    for (int i = cs; i < ce; i++)
                        prefixMask = (ushort)(prefixMask | (1 << meta.SlotKeyId[chosenSlots[i]]));
                }

                curStart = ce;
            }

            if (stage1Succeeded && MaterializeRepairedPlan(
                tabubs, specs, chosenSlots, chosenActs, layout, budget, settings,
                nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, actSwitchSec, planningScale,
                out repairedHits, out repairedDistinctCount))
            {
                return true;
            }

            // Step C (Stage 2): Global explicit-stack backtracking from 0..N (handles global budget reallocation across components)
            // First verify no other failing component is locally impossible in isolation
            int checkStart = firstCompEnd;
            while (checkStart < n)
            {
                GetComponentBounds(isCleanBoundary, n, checkStart, out int cs, out int ce);
                bool hasFail = false;
                for (int i = cs; i < ce; i++)
                {
                    if (!specs[i].GreedyExecutable)
                    {
                        hasFail = true;
                        break;
                    }
                }
                if (hasFail)
                {
                    ComputeSuffixReservations(
                        specs, cs, ce, meta, keyCooldownSec,
                        out ushort[] isoFL, out ushort[] isoFR, out int[] isoReqL, out int[] isoReqR);
                    int isoNodes = 0;
                    if (!SolveRange(
                        specs, cs, ce, layout, budget, meta, prefixMaxActBusyEnd,
                        keyCooldownSec, actSwitchSec, 0,
                        isoFL, isoFR, isoReqL, isoReqR, cs,
                        30_000, 30_000, ref isoNodes, chosenSlots, chosenActs))
                    {
                        return false;
                    }
                }
                checkStart = ce;
            }

            int globalNodes = 0;
            if (!SolveRange(
                specs, 0, n, layout, budget, meta, prefixMaxActBusyEnd,
                keyCooldownSec, actSwitchSec, 0,
                globalSufForcedL, globalSufForcedR, globalSufMinReqL, globalSufMinReqR, 0,
                250_000, 100_000, ref globalNodes, chosenSlots, chosenActs))
            {
                return false;
            }

            return MaterializeRepairedPlan(
                tabubs, specs, chosenSlots, chosenActs, layout, budget, settings,
                nomHoldSec, minHoldSec, maxHoldSec, keyCooldownSec, actSwitchSec, planningScale,
                out repairedHits, out repairedDistinctCount);
        }

        private static RepairLayoutMeta BuildRepairLayoutMeta(Key16Layout layout, EffectiveKeyBudget budget)
        {
            int slotCount = layout.Slots.Length;
            var keyMap = new Dictionary<VirtualKeyCode, int>(slotCount);
            var slotKeyId = new int[slotCount];
            var slotActMask = new ushort[slotCount];
            ushort allowedSlotMask = 0;
            ushort uniqueAllowedKeyMask = 0;
            ushort allowedLeftKeyMask = 0;
            ushort allowedRightKeyMask = 0;
            var leftSlots = new List<int>(8);
            var rightSlots = new List<int>(8);

            for (int s = 0; s < slotCount; s++)
            {
                var slot = layout.Slots[s];
                if (!keyMap.TryGetValue(slot.PhysicalKey, out int kid))
                {
                    kid = keyMap.Count;
                    keyMap[slot.PhysicalKey] = kid;
                }
                slotKeyId[s] = kid;

                ushort am = 0;
                var cands = slot.GetEffectiveCandidates();
                for (int c = 0; c < cands.Count; c++)
                {
                    int ai = (int)cands[c];
                    if (ai >= 0 && ai < 12) am |= (ushort)(1 << ai);
                }
                slotActMask[s] = am;

                if (budget.IsSlotAllowed(s))
                {
                    allowedSlotMask |= (ushort)(1 << s);
                    uniqueAllowedKeyMask |= (ushort)(1 << kid);
                    if (slot.Hand == HandSide.Left)
                    {
                        allowedLeftKeyMask |= (ushort)(1 << kid);
                        leftSlots.Add(s);
                    }
                    else
                    {
                        allowedRightKeyMask |= (ushort)(1 << kid);
                        rightSlots.Add(s);
                    }
                }
            }

            // Build connected components over allowed slots (shared candidate actuators or AllowedActuatorPairs)
            var parent = new int[slotCount];
            for (int s = 0; s < slotCount; s++) parent[s] = s;
            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            void Union(int a, int b)
            {
                int ra = Find(a), rb = Find(b);
                if (ra != rb) parent[rb] = ra;
            }

            for (int a = 0; a < slotCount; a++)
            {
                if (((allowedSlotMask >> a) & 1) == 0) continue;
                for (int b = a + 1; b < slotCount; b++)
                {
                    if (((allowedSlotMask >> b) & 1) == 0) continue;
                    if ((slotActMask[a] & slotActMask[b]) != 0)
                        Union(a, b);
                }
            }
            var slotHasPair = new bool[slotCount];
            for (int r = 0; r < layout.AllowedActuatorPairs.Count; r++)
            {
                var rule = layout.AllowedActuatorPairs[r];
                if (rule.FromSlot >= 0 && rule.FromSlot < slotCount) slotHasPair[rule.FromSlot] = true;
                if (rule.ToSlot >= 0 && rule.ToSlot < slotCount) slotHasPair[rule.ToSlot] = true;
                if (rule.FromSlot >= 0 && rule.FromSlot < slotCount && rule.ToSlot >= 0 && rule.ToSlot < slotCount
                    && ((allowedSlotMask >> rule.FromSlot) & 1) != 0 && ((allowedSlotMask >> rule.ToSlot) & 1) != 0)
                {
                    Union(rule.FromSlot, rule.ToSlot);
                }
            }

            var compKeyMask = new ushort[slotCount];
            var compActUnionMask = new ushort[slotCount];
            var compSig = new int[slotCount];
            for (int s = 0; s < slotCount; s++)
            {
                compSig[s] = -(s + 1);
                if (((allowedSlotMask >> s) & 1) == 0) continue;

                int root = Find(s);
                ushort ck = 0;
                ushort ca = 0;
                int cSlots = 0;
                bool hasPairInComp = false;
                bool allSingleAct = true;
                bool mixedHand = false;
                HandSide h = layout.Slots[s].Hand;

                for (int o = 0; o < slotCount; o++)
                {
                    if (((allowedSlotMask >> o) & 1) == 0 || Find(o) != root) continue;
                    cSlots++;
                    ck |= (ushort)(1 << slotKeyId[o]);
                    ca |= slotActMask[o];
                    if (slotHasPair[o]) hasPairInComp = true;
                    if (layout.Slots[o].GetEffectiveCandidates().Count != 1) allSingleAct = false;
                    if (layout.Slots[o].Hand != h) mixedHand = true;
                }

                compKeyMask[s] = ck;
                compActUnionMask[s] = ca;

                // Strictly sound exact graph automorphism signature: only collapse components with zero pair rules,
                // single-actuator slots, and uniform hand (e.g. QWERTY columns or isolated fingers).
                if (!hasPairInComp && allSingleAct && !mixedHand && PopCount16(ca) == 1)
                {
                    compSig[s] = ((int)h << 8) | cSlots;
                }
            }

            return new RepairLayoutMeta
            {
                SlotCount = slotCount,
                KeyCount = keyMap.Count,
                SlotKeyId = slotKeyId,
                AllowedSlotMask = allowedSlotMask,
                UniqueAllowedKeyMask = uniqueAllowedKeyMask,
                UniqueAllowedKeyCount = PopCount16(uniqueAllowedKeyMask),
                AllowedLeftKeyMask = allowedLeftKeyMask,
                AllowedRightKeyMask = allowedRightKeyMask,
                AllowedLeftKeyCount = PopCount16(allowedLeftKeyMask),
                AllowedRightKeyCount = PopCount16(allowedRightKeyMask),
                SlotActMask = slotActMask,
                CompKeyMask = compKeyMask,
                CompActUnionMask = compActUnionMask,
                CompSig = compSig,
                AllowedLeftSlots = leftSlots.ToArray(),
                AllowedRightSlots = rightSlots.ToArray()
            };
        }

        private static RepairActionSpec[] BuildRepairActionSpecs(
            List<TabubSegment> tabubs,
            List<PlannedHit> greedyHits,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            PlannerSettings settings,
            double nomHoldSec,
            double minHoldSec,
            double maxHoldSec,
            double planningScale)
        {
            var specs = new RepairActionSpec[greedyHits.Count];
            int cursor = 0;

            for (int tIdx = 0; tIdx < tabubs.Count; tIdx++)
            {
                var tab = tabubs[tIdx];
                if (tab.Groups.Count == 0) continue;

                double nextTabubStartSec = double.PositiveInfinity;
                for (int nt = tIdx + 1; nt < tabubs.Count; nt++)
                {
                    if (tabubs[nt].Groups.Count > 0)
                    {
                        nextTabubStartSec = tabubs[nt].Groups[0].TimeSec;
                        break;
                    }
                }

                int tabMemberCount = 0;
                for (int gi = 0; gi < tab.Groups.Count; gi++)
                    tabMemberCount += tab.Groups[gi].Members.Count;

                RollingOrder order = tab.ActiveOverride?.OverrideRollingOrder ?? settings.RollingOrder;
                RollDirection dir = tab.ActiveOverride?.OverrideRollDirection ?? settings.RollDirection;

                int tabSeqCap = tab.ActiveOverride?.MaxKeysPerHand != null
                    ? Math.Max(1, Math.Min(8, tab.ActiveOverride.MaxKeysPerHand.Value))
                    : 8;
                int primaryDesiredLen = Math.Max(1, Math.Min(tabSeqCap, tabMemberCount));
                int altDesiredLen = Math.Max(1, Math.Min(tabSeqCap, Math.Max(1, tabMemberCount - primaryDesiredLen)));

                int[] primarySeq = layout.GetRollSequence(tab.AssignedHand, primaryDesiredLen, order, dir, settings.AdaptiveTierMode);
                int[] fullPrimarySeq = layout.GetRollSequence(tab.AssignedHand, 8, order, dir, false);
                HandSide altHand = PatternAndTabubSegmenter.Opposite(tab.AssignedHand);
                int[] altSeq = layout.GetRollSequence(altHand, altDesiredLen, order, dir, settings.AdaptiveTierMode);
                int[] fullAltSeq = layout.GetRollSequence(altHand, 8, order, dir, false);

                var ordinaryIndices = new List<int>(tabMemberCount);
                int tabStartCursor = cursor;
                int memberCursor = 0;

                for (int gi = 0; gi < tab.Groups.Count; gi++)
                {
                    var grp = tab.Groups[gi];
                    for (int mi = 0; mi < grp.Members.Count; mi++)
                    {
                        if (cursor >= specs.Length)
                            return null;

                        var act = grp.Members[mi];
                        var gh = greedyHits[cursor];
                        double pressTimeSec = gh.PressTimeSec;
                        double pressTime1xSec = gh.TargetTime1xSec;

                        double initialReleaseSec = ComputeInitialReleaseTimeSec(
                            act, pressTimeSec, nextTabubStartSec, memberCursor, tabMemberCount,
                            settings, nomHoldSec, minHoldSec, maxHoldSec, planningScale);

                        var tileOv = FindTileOverride(settings, act.TileIndex);
                        bool handLocked = tab.HandLockedByOverride || tileOv?.ForceHand != null;
                        HandSide desiredHand = tileOv?.ForceHand ?? tab.AssignedHand;
                        VirtualKeyCode? forcedKey = tileOv?.ForcePhysicalKey;
                        int? rawExplicitCap = tileOv?.MaxKeysPerHand ?? tab.ActiveOverride?.MaxKeysPerHand;
                        int? explicitHandCap = rawExplicitCap.HasValue
                            ? Math.Max(1, Math.Min(8, rawExplicitCap.Value))
                            : (int?)null;

                        int preferredSlot = memberCursor < primarySeq.Length
                            ? primarySeq[memberCursor]
                            : fullPrimarySeq[memberCursor % fullPrimarySeq.Length];
                        if (desiredHand != tab.AssignedHand)
                        {
                            preferredSlot = memberCursor < altSeq.Length
                                ? altSeq[memberCursor]
                                : fullAltSeq[memberCursor % fullAltSeq.Length];
                        }

                        var rawPool = BuildOrderedCandidateSlots(
                            layout, desiredHand, altHand, preferredSlot,
                            desiredHand == tab.AssignedHand ? primarySeq : altSeq,
                            desiredHand == tab.AssignedHand ? fullPrimarySeq : fullAltSeq,
                            desiredHand == tab.AssignedHand ? altSeq : primarySeq,
                            desiredHand == tab.AssignedHand ? fullAltSeq : fullPrimarySeq,
                            forcedKey, handLocked);

                        var allowedSlots = new List<Key16Slot>(rawPool.Count);
                        var isPrefHand = new List<bool>(rawPool.Count);
                        var isPrefSlot = new List<bool>(rawPool.Count);
                        for (int ci = 0; ci < rawPool.Count; ci++)
                        {
                            if (!budget.IsSlotAllowed(rawPool[ci].Slot.SlotIndex))
                                continue;
                            allowedSlots.Add(rawPool[ci].Slot);
                            isPrefHand.Add(rawPool[ci].IsPreferredHand);
                            isPrefSlot.Add(rawPool[ci].IsPreferredSlot);
                        }

                        specs[cursor] = new RepairActionSpec
                        {
                            Action = act,
                            Tabub = tab,
                            TabubIndex = tIdx,
                            TabubId = tab.TabubId,
                            TabubMemberCount = tabMemberCount,
                            TabubGroupCount = tab.Groups.Count,
                            IndexInTabub = memberCursor,
                            ChordGroupId = act.ChordGroupId,
                            PressTimeSec = pressTimeSec,
                            PressTime1xSec = pressTime1xSec,
                            InitialReleaseSec = initialReleaseSec,
                            PostWaveReleaseSec = initialReleaseSec,
                            DesiredHand = desiredHand,
                            HandLocked = handLocked,
                            ForcedKey = forcedKey,
                            ExplicitHandCap = explicitHandCap,
                            CandidateSlots = allowedSlots.ToArray(),
                            CandidateIsPrefHand = isPrefHand.ToArray(),
                            CandidateIsPrefSlot = isPrefSlot.ToArray(),
                            GreedyExecutable = gh.IsExecutable,
                            GreedySlotIndex = gh.SlotIndex,
                            GreedyActuator = gh.ResolvedActuator
                        };

                        if (!act.IsMandatoryHold)
                            ordinaryIndices.Add(cursor);

                        cursor++;
                        memberCursor++;
                    }
                }

                // Compute exact PostWaveReleaseSec matching RefineTabubReleaseWave
                if (ordinaryIndices.Count > 1 && settings.ReleaseMode != ReleaseMode.FixedAdaptive)
                {
                    double firstPress = specs[ordinaryIndices[0]].PressTimeSec;
                    double lastPress = specs[ordinaryIndices[ordinaryIndices.Count - 1]].PressTimeSec;

                    if (settings.ReleaseMode == ReleaseMode.HandSwitchTogether)
                    {
                        double waveRelease = Math.Min(firstPress + maxHoldSec, Math.Max(lastPress + minHoldSec, firstPress + nomHoldSec));
                        if (!double.IsInfinity(nextTabubStartSec))
                        {
                            double clampedToSwitch = Math.Max(lastPress + minHoldSec, nextTabubStartSec);
                            waveRelease = Math.Min(waveRelease, clampedToSwitch);
                        }
                        double spreadStep = settings.TogetherReleaseSpreadMs / 1000.0;
                        for (int oi = 0; oi < ordinaryIndices.Count; oi++)
                        {
                            int idx = ordinaryIndices[oi];
                            double desired = Math.Min(specs[idx].InitialReleaseSec, Math.Max(specs[idx].PressTimeSec + minHoldSec, waveRelease + oi * spreadStep));
                            if (desired < specs[idx].InitialReleaseSec - 1e-6)
                                specs[idx].PostWaveReleaseSec = desired;
                        }
                    }
                    else if (settings.ReleaseMode == ReleaseMode.ModernReverse)
                    {
                        double baseRel = lastPress + minHoldSec;
                        double step = settings.ReverseReleaseStepMs / 1000.0;
                        for (int oi = ordinaryIndices.Count - 1; oi >= 0; oi--)
                        {
                            int idx = ordinaryIndices[oi];
                            int reverseRank = (ordinaryIndices.Count - 1) - oi;
                            double desired = Math.Min(specs[idx].PressTimeSec + maxHoldSec, baseRel + reverseRank * step);
                            desired = Math.Max(specs[idx].PressTimeSec + minHoldSec, desired);
                            if (desired < specs[idx].InitialReleaseSec - 1e-6)
                                specs[idx].PostWaveReleaseSec = desired;
                        }
                    }
                }

                for (int idx = tabStartCursor; idx < cursor; idx++)
                {
                    var sp = specs[idx];
                    if (sp.Action.IsMandatoryHold)
                    {
                        sp.MinRelSameTabubSec = sp.InitialReleaseSec;
                        sp.MinRelLaterTabubSec = sp.InitialReleaseSec;
                    }
                    else if (!settings.AllowHoldShorteningForFeasibility)
                    {
                        sp.MinRelSameTabubSec = sp.InitialReleaseSec;
                        sp.MinRelLaterTabubSec = sp.PostWaveReleaseSec;
                    }
                    else
                    {
                        double minFloor = sp.PressTimeSec + minHoldSec;
                        sp.MinRelSameTabubSec = Math.Min(sp.InitialReleaseSec, minFloor);
                        sp.MinRelLaterTabubSec = Math.Min(sp.PostWaveReleaseSec, minFloor);
                    }
                }
            }

            return cursor == greedyHits.Count ? specs : null;
        }

        private static double GetKeyMinBusyEnd(RepairActionSpec[] specs, int prevIdx, int nextIdx, double keyCooldownSec)
        {
            double minRel = specs[prevIdx].TabubId == specs[nextIdx].TabubId
                ? specs[prevIdx].MinRelSameTabubSec
                : specs[prevIdx].MinRelLaterTabubSec;
            return minRel + keyCooldownSec;
        }

        private static double GetActMinBusyEnd(RepairActionSpec[] specs, int prevIdx, int nextIdx, double actSwitchSec)
        {
            double minRel = specs[prevIdx].TabubId == specs[nextIdx].TabubId
                ? specs[prevIdx].MinRelSameTabubSec
                : specs[prevIdx].MinRelLaterTabubSec;
            return minRel + actSwitchSec;
        }

        private static void ComputeSuffixReservations(
            RepairActionSpec[] specs,
            int start,
            int end,
            RepairLayoutMeta meta,
            double keyCooldownSec,
            out ushort[] sufForcedL,
            out ushort[] sufForcedR,
            out int[] sufMinReqL,
            out int[] sufMinReqR)
        {
            int len = end - start;
            sufForcedL = new ushort[len + 1];
            sufForcedR = new ushort[len + 1];
            sufMinReqL = new int[len + 1];
            sufMinReqR = new int[len + 1];

            var leftForced = new List<(int RelIdx, double Start, double End)>();
            var rightForced = new List<(int RelIdx, double Start, double End)>();

            for (int r = len - 1; r >= 0; r--)
            {
                int i = start + r;
                var sp = specs[i];
                ushort fl = sufForcedL[r + 1];
                ushort fr = sufForcedR[r + 1];

                if (sp.ForcedKey.HasValue && sp.CandidateSlots.Length > 0)
                {
                    var slot = sp.CandidateSlots[0];
                    int kid = meta.SlotKeyId[slot.SlotIndex];
                    if (slot.Hand == HandSide.Left)
                        fl = (ushort)(fl | (1 << kid));
                    else
                        fr = (ushort)(fr | (1 << kid));
                }

                sufForcedL[r] = fl;
                sufForcedR[r] = fr;
            }

            for (int r = 0; r < len; r++)
            {
                int i = start + r;
                var sp = specs[i];
                double busyEnd = sp.MinRelLaterTabubSec + keyCooldownSec;

                if (sp.ForcedKey.HasValue && sp.CandidateSlots.Length > 0)
                {
                    if (sp.CandidateSlots[0].Hand == HandSide.Left)
                        leftForced.Add((r, sp.PressTimeSec, busyEnd));
                    else
                        rightForced.Add((r, sp.PressTimeSec, busyEnd));
                }
                else if (sp.HandLocked)
                {
                    if (sp.DesiredHand == HandSide.Left)
                        leftForced.Add((r, sp.PressTimeSec, busyEnd));
                    else
                        rightForced.Add((r, sp.PressTimeSec, busyEnd));
                }
            }

            FillSuffixClusterOverlaps(leftForced, sufMinReqL, len);
            FillSuffixClusterOverlaps(rightForced, sufMinReqR, len);

            for (int r = len - 1; r >= 0; r--)
            {
                int fL = PopCount16(sufForcedL[r]);
                int fR = PopCount16(sufForcedR[r]);
                if (fL > sufMinReqL[r]) sufMinReqL[r] = fL;
                if (fR > sufMinReqR[r]) sufMinReqR[r] = fR;
                if (sufMinReqL[r + 1] > sufMinReqL[r]) sufMinReqL[r] = sufMinReqL[r + 1];
                if (sufMinReqR[r + 1] > sufMinReqR[r]) sufMinReqR[r] = sufMinReqR[r + 1];
            }
        }

        private static void FillSuffixClusterOverlaps(
            List<(int RelIdx, double Start, double End)> forced,
            int[] sufMinReq,
            int len)
        {
            if (forced.Count == 0) return;

            int cStart = 0;
            while (cStart < forced.Count)
            {
                double maxEnd = forced[cStart].End;
                int cEnd = cStart + 1;
                while (cEnd < forced.Count && forced[cEnd].Start < maxEnd - 1e-6)
                {
                    if (forced[cEnd].End > maxEnd) maxEnd = forced[cEnd].End;
                    cEnd++;
                }

                int clusterSize = cEnd - cStart;
                if (clusterSize == 1)
                {
                    int relIdx = forced[cStart].RelIdx;
                    if (1 > sufMinReq[relIdx]) sufMinReq[relIdx] = 1;
                }
                else if (clusterSize <= 64)
                {
                    var sub = new List<(double Start, double End)>(clusterSize);
                    for (int k = cEnd - 1; k >= cStart; k--)
                    {
                        sub.Add((forced[k].Start, forced[k].End));
                        int ov = ComputeMaxOverlappingIntervals(sub);
                        int relIdx = forced[k].RelIdx;
                        if (ov > sufMinReq[relIdx]) sufMinReq[relIdx] = ov;
                    }
                }
                else
                {
                    var sub = new List<(double Start, double End)>(clusterSize);
                    for (int k = cStart; k < cEnd; k++)
                        sub.Add((forced[k].Start, forced[k].End));
                    int ov = ComputeMaxOverlappingIntervals(sub);
                    int headIdx = forced[cStart].RelIdx;
                    if (ov > sufMinReq[headIdx]) sufMinReq[headIdx] = ov;
                    for (int k = cStart + 1; k < cEnd; k++)
                    {
                        int relIdx = forced[k].RelIdx;
                        if (1 > sufMinReq[relIdx]) sufMinReq[relIdx] = 1;
                    }
                }

                cStart = cEnd;
            }
        }

        private static bool SatisfiesSuffixReservations(
            ushort usedKeyMask,
            int nextIndex,
            int totalDistinctKeyLimit,
            RepairLayoutMeta meta,
            ushort[] sufForcedL,
            ushort[] sufForcedR,
            int[] sufMinReqL,
            int[] sufMinReqR,
            int sufBaseIndex)
        {
            int remAfter = totalDistinctKeyLimit - PopCount16(usedKeyMask);
            if (remAfter < 0) return false;
            int sufIdx = nextIndex - sufBaseIndex;
            int unusedForcedL = PopCount16(sufForcedL[sufIdx] & ~usedKeyMask);
            int unusedForcedR = PopCount16(sufForcedR[sufIdx] & ~usedKeyMask);
            int usedL = PopCount16(usedKeyMask & meta.AllowedLeftKeyMask);
            int usedR = PopCount16(usedKeyMask & meta.AllowedRightKeyMask);
            int extraL = Math.Max(0, sufMinReqL[sufIdx] - (usedL + unusedForcedL));
            int extraR = Math.Max(0, sufMinReqR[sufIdx] - (usedR + unusedForcedR));
            return remAfter >= unusedForcedL + unusedForcedR + extraL + extraR;
        }

        private static bool PassesGlobalFeasibilityPreCheck(
            RepairActionSpec[] specs,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            RepairLayoutMeta meta,
            double keyCooldownSec,
            double actSwitchSec,
            ushort[] globalSufForcedL,
            ushort[] globalSufForcedR,
            int[] globalSufMinReqL,
            int[] globalSufMinReqR)
        {
            int n = specs.Length;

            if (globalSufMinReqL[0] > meta.AllowedLeftKeyCount
                || globalSufMinReqR[0] > meta.AllowedRightKeyCount
                || globalSufMinReqL[0] + globalSufMinReqR[0] > budget.TotalDistinctKeyLimit
                || PopCount16(globalSufForcedL[0] | globalSufForcedR[0]) > budget.TotalDistinctKeyLimit)
            {
                return false;
            }

            var lastForcedByKey = new int[meta.KeyCount];
            for (int k = 0; k < lastForcedByKey.Length; k++) lastForcedByKey[k] = -1;

            var allKeyIntervals = new List<(double Start, double End)>(n);
            bool noPairRules = layout.AllowedActuatorPairs == null || layout.AllowedActuatorPairs.Count == 0;
            List<(double Start, double End)> allActIntervals = noPairRules ? new List<(double Start, double End)>(n) : null;
            List<(double Start, double End)> leftActIntervals = noPairRules ? new List<(double Start, double End)>() : null;
            List<(double Start, double End)> rightActIntervals = noPairRules ? new List<(double Start, double End)>() : null;

            int i = 0;
            while (i < n)
            {
                int chordId = specs[i].ChordGroupId;
                int chordStart = i;
                int chordForcedL = 0;
                int chordForcedR = 0;
                ushort chordForcedKeyMask = 0;

                while (i < n && specs[i].ChordGroupId == chordId)
                {
                    var sp = specs[i];
                    if (sp.CandidateSlots.Length == 0)
                        return false;

                    if (sp.ForcedKey.HasValue)
                    {
                        var fSlot = sp.CandidateSlots[0];
                        int kid = meta.SlotKeyId[fSlot.SlotIndex];
                        if (((chordForcedKeyMask >> kid) & 1) != 0)
                            return false;
                        chordForcedKeyMask |= (ushort)(1 << kid);

                        int prevForced = lastForcedByKey[kid];
                        if (prevForced >= 0 && sp.PressTimeSec < GetKeyMinBusyEnd(specs, prevForced, i, keyCooldownSec) - 1e-6)
                            return false;
                        lastForcedByKey[kid] = i;

                        if (fSlot.Hand == HandSide.Left) chordForcedL++;
                        else chordForcedR++;
                    }
                    else if (sp.HandLocked)
                    {
                        if (sp.DesiredHand == HandSide.Left) chordForcedL++;
                        else chordForcedR++;
                    }

                    allKeyIntervals.Add((sp.PressTimeSec, sp.MinRelLaterTabubSec + keyCooldownSec));
                    if (noPairRules)
                    {
                        double actEnd = sp.MinRelLaterTabubSec + actSwitchSec;
                        allActIntervals.Add((sp.PressTimeSec, actEnd));
                        if (sp.ForcedKey.HasValue)
                        {
                            if (sp.CandidateSlots[0].Hand == HandSide.Left) leftActIntervals.Add((sp.PressTimeSec, actEnd));
                            else rightActIntervals.Add((sp.PressTimeSec, actEnd));
                        }
                        else if (sp.HandLocked)
                        {
                            if (sp.DesiredHand == HandSide.Left) leftActIntervals.Add((sp.PressTimeSec, actEnd));
                            else rightActIntervals.Add((sp.PressTimeSec, actEnd));
                        }
                    }

                    i++;
                }

                int chordLen = i - chordStart;
                if (chordLen > budget.TotalDistinctKeyLimit
                    || chordLen > meta.UniqueAllowedKeyCount
                    || chordForcedL > meta.AllowedLeftKeyCount
                    || chordForcedR > meta.AllowedRightKeyCount)
                {
                    return false;
                }
            }

            // Per-tabub ExplicitHandCap necessary feasibility check
            int ti = 0;
            while (ti < n)
            {
                int tabId = specs[ti].TabubId;
                int tabForcedL = 0;
                int tabForcedR = 0;
                int tabCount = 0;
                int? cap = null;
                bool anyHasCap = false;

                while (ti < n && specs[ti].TabubId == tabId)
                {
                    var sp = specs[ti];
                    tabCount++;
                    if (sp.ExplicitHandCap.HasValue)
                    {
                        anyHasCap = true;
                        int c = sp.ExplicitHandCap.Value;
                        cap = cap.HasValue ? Math.Min(cap.Value, c) : c;
                    }
                    if (sp.ForcedKey.HasValue)
                    {
                        if (sp.CandidateSlots[0].Hand == HandSide.Left) tabForcedL++;
                        else tabForcedR++;
                    }
                    else if (sp.HandLocked)
                    {
                        if (sp.DesiredHand == HandSide.Left) tabForcedL++;
                        else tabForcedR++;
                    }
                    ti++;
                }

                if (anyHasCap && cap.HasValue)
                {
                    if (tabForcedL > cap.Value || tabForcedR > cap.Value)
                        return false;
                    int maxCombined = (meta.AllowedLeftKeyCount > 0 ? cap.Value : 0)
                        + (meta.AllowedRightKeyCount > 0 ? cap.Value : 0);
                    if (tabCount > maxCombined)
                        return false;
                }
            }

            if (ComputeMaxOverlappingIntervals(allKeyIntervals) > budget.TotalDistinctKeyLimit)
                return false;

            if (noPairRules)
            {
                ushort allActs = 0, leftActs = 0, rightActs = 0;
                for (int s = 0; s < meta.SlotCount; s++)
                {
                    if (((meta.AllowedSlotMask >> s) & 1) == 0) continue;
                    allActs |= meta.SlotActMask[s];
                    if (layout.Slots[s].Hand == HandSide.Left) leftActs |= meta.SlotActMask[s];
                    else rightActs |= meta.SlotActMask[s];
                }

                if (ComputeMaxOverlappingIntervals(allActIntervals) > PopCount16(allActs))
                    return false;
                if (leftActIntervals.Count > 0 && ComputeMaxOverlappingIntervals(leftActIntervals) > PopCount16(leftActs))
                    return false;
                if (rightActIntervals.Count > 0 && ComputeMaxOverlappingIntervals(rightActIntervals) > PopCount16(rightActs))
                    return false;
            }

            return true;
        }

        private static bool[] ComputeCleanComponentBoundaries(
            RepairActionSpec[] specs,
            double keyCooldownSec,
            double actSwitchSec)
        {
            int n = specs.Length;
            var isBoundary = new bool[n];
            isBoundary[0] = true;

            double maxDelay = Math.Max(keyCooldownSec, actSwitchSec);
            double maxLaterBusyEnd = double.NegativeInfinity;
            double maxSameTabBusyEnd = double.NegativeInfinity;

            for (int i = 1; i < n; i++)
            {
                var prev = specs[i - 1];
                var curr = specs[i];

                double prevLaterEnd = prev.MinRelLaterTabubSec + maxDelay;
                if (prevLaterEnd > maxLaterBusyEnd)
                    maxLaterBusyEnd = prevLaterEnd;

                if (curr.TabubId != prev.TabubId)
                {
                    maxSameTabBusyEnd = double.NegativeInfinity;
                }
                else
                {
                    double prevSameEnd = prev.MinRelSameTabubSec + maxDelay;
                    if (prevSameEnd > maxSameTabBusyEnd)
                        maxSameTabBusyEnd = prevSameEnd;
                }

                double activeBarrier = Math.Max(maxLaterBusyEnd, maxSameTabBusyEnd);
                bool splitsChord = curr.ChordGroupId == prev.ChordGroupId;
                bool splitsCappedTabub = curr.TabubId == prev.TabubId && (curr.ExplicitHandCap.HasValue || prev.ExplicitHandCap.HasValue);

                isBoundary[i] = !splitsChord && !splitsCappedTabub && activeBarrier <= curr.PressTimeSec - 1e-6;
            }

            return isBoundary;
        }

        private static void GetComponentBounds(bool[] isCleanBoundary, int n, int targetIndex, out int compStart, out int compEnd)
        {
            compStart = targetIndex;
            while (compStart > 0 && !isCleanBoundary[compStart])
                compStart--;

            compEnd = targetIndex + 1;
            while (compEnd < n && !isCleanBoundary[compEnd])
                compEnd++;
        }

        private static bool SolveRange(
            RepairActionSpec[] specs,
            int start,
            int end,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            RepairLayoutMeta meta,
            double[] prefixMaxActBusyEnd,
            double keyCooldownSec,
            double actSwitchSec,
            ushort initialUsedKeyMask,
            ushort[] sufForcedL,
            ushort[] sufForcedR,
            int[] sufMinReqL,
            int[] sufMinReqR,
            int sufBaseIndex,
            int maxNodes,
            int maxDeadStates,
            ref int nodesVisited,
            int[] chosenSlots,
            ActuatorId[] chosenActs)
        {
            int len = end - start;
            if (len <= 0) return true;

            bool actSwitchLeqCooldown = actSwitchSec <= keyCooldownSec + 1e-6;
            var lastActionOnKey = new int[meta.KeyCount];
            for (int k = 0; k < lastActionOnKey.Length; k++) lastActionOnKey[k] = -1;

            var actActiveStack = new List<int>[12];
            for (int a = 0; a < 12; a++) actActiveStack[a] = new List<int>(8);

            var deadStates = new HashSet<SearchStateKey>();
            var tokenBuffer = new List<int>(32);

            var frames = new DfsFrame[len];
            for (int d = 0; d < len; d++) frames[d] = new DfsFrame();

            frames[0].Initialized = false;
            frames[0].UsedKeyMask = initialUsedKeyMask;
            frames[0].LeftUsedInTabub = 0;
            frames[0].RightUsedInTabub = 0;
            frames[0].ChordSlotsMask = 0;
            frames[0].ChordActsMask = 0;

            int sp = 0;
            while (sp >= 0)
            {
                var frame = frames[sp];
                int i = start + sp;
                var spec = specs[i];

                if (!frame.Initialized)
                {
                    frame.Initialized = true;
                    frame.CandCursor = 0;
                    frame.ActCursor = 0;
                    frame.HasPushedChild = false;
                    frame.TriedAnyActForCurrentCand = false;
                    frame.TriedDomFreshLeft = false;
                    frame.TriedDomFreshRight = false;
                    frame.TriedCompSigCount = 0;

                    int sufCurIdx = i - sufBaseIndex;
                    frame.FutureForcedKeyMask = (ushort)(sufForcedL[sufCurIdx] | sufForcedR[sufCurIdx]);

                    // Build exact active-occupancy state key & activeActMask
                    tokenBuffer.Clear();
                    double pressNow = spec.PressTimeSec;
                    for (int kid = 0; kid < meta.KeyCount; kid++)
                    {
                        int prevK = lastActionOnKey[kid];
                        if (prevK >= 0 && GetKeyMinBusyEnd(specs, prevK, i, keyCooldownSec) > pressNow + 1e-6)
                            tokenBuffer.Add((kid << 22) | prevK);
                    }

                    ushort activeActMask = 0;
                    for (int a = 0; a < 12; a++)
                    {
                        var st = actActiveStack[a];
                        int startCheck = st.Count;
                        for (int k = st.Count - 1; k >= 0; k--)
                        {
                            int prevA = st[k];
                            if (prefixMaxActBusyEnd[prevA] <= pressNow - 1e-6)
                                break;
                            startCheck = k;
                        }
                        for (int k = startCheck; k < st.Count; k++)
                        {
                            int prevA = st[k];
                            if (GetActMinBusyEnd(specs, prevA, i, actSwitchSec) > pressNow + 1e-6)
                            {
                                activeActMask |= (ushort)(1 << a);
                                tokenBuffer.Add((1 << 30) | (a << 26) | (chosenSlots[prevA] << 22) | prevA);
                            }
                        }
                    }

                    int[] activeTokens = tokenBuffer.Count == 0 ? Array.Empty<int>() : tokenBuffer.ToArray();
                    byte tabL = spec.ExplicitHandCap.HasValue ? (byte)Math.Min(255, frame.LeftUsedInTabub) : (byte)0;
                    byte tabR = spec.ExplicitHandCap.HasValue ? (byte)Math.Min(255, frame.RightUsedInTabub) : (byte)0;
                    frame.StateKey = new SearchStateKey(
                        i, frame.UsedKeyMask, tabL, tabR, frame.ChordSlotsMask, frame.ChordActsMask, activeTokens);

                    if (deadStates.Contains(frame.StateKey))
                    {
                        sp--;
                        continue;
                    }

                    nodesVisited++;
                    if (nodesVisited > maxNodes)
                        return false;

                    frame.ActiveActMask = activeActMask;

                    // Compute pairwise-disjoint free-actuator pool per hand for exact fresh-slot dominance
                    ushort forbiddenActMask = activeActMask;
                    ushort usedOrForcedKeys = (ushort)(frame.UsedKeyMask | frame.FutureForcedKeyMask);
                    for (int s = 0; s < meta.SlotCount; s++)
                    {
                        if (((meta.AllowedSlotMask >> s) & 1) == 0) continue;
                        if (((usedOrForcedKeys >> meta.SlotKeyId[s]) & 1) != 0)
                            forbiddenActMask |= meta.SlotActMask[s];
                    }

                    ComputeDisjointFreshPool(
                        layout, meta, meta.AllowedLeftSlots, usedOrForcedKeys, forbiddenActMask, actSwitchLeqCooldown,
                        out frame.DisjointLeftCount, out frame.DisjointLeftSlotsMask);
                    ComputeDisjointFreshPool(
                        layout, meta, meta.AllowedRightSlots, usedOrForcedKeys, forbiddenActMask, actSwitchLeqCooldown,
                        out frame.DisjointRightCount, out frame.DisjointRightSlotsMask);
                }

                if (frame.HasPushedChild)
                {
                    lastActionOnKey[frame.ChosenKeyId] = frame.PrevLastActionOnKey;
                    var actSt = actActiveStack[frame.ChosenActIdx];
                    actSt.RemoveAt(actSt.Count - 1);
                    frame.HasPushedChild = false;
                    frame.ActCursor++;
                }

                bool pushed = false;
                while (frame.CandCursor < spec.CandidateSlots.Length)
                {
                    var slot = spec.CandidateSlots[frame.CandCursor];
                    int slotIdx = slot.SlotIndex;
                    int keyId = meta.SlotKeyId[slotIdx];
                    var actCands = slot.GetEffectiveCandidates();

                    if (frame.ActCursor == 0)
                    {
                        frame.TriedAnyActForCurrentCand = false;
                        bool isNewKey = ((frame.UsedKeyMask >> keyId) & 1) == 0;
                        bool slotOk = ((frame.ChordSlotsMask >> slotIdx) & 1) == 0;

                        if (slotOk && spec.ExplicitHandCap.HasValue)
                        {
                            int usedForHand = slot.Hand == HandSide.Left ? frame.LeftUsedInTabub : frame.RightUsedInTabub;
                            if (usedForHand >= spec.ExplicitHandCap.Value)
                                slotOk = false;
                        }

                        ushort nextUsedMask = frame.UsedKeyMask;
                        if (slotOk && isNewKey)
                        {
                            int remBudget = budget.TotalDistinctKeyLimit - PopCount16(frame.UsedKeyMask);
                            if (remBudget <= 0)
                            {
                                slotOk = false;
                            }
                            else
                            {
                                bool isFutureForced = ((frame.FutureForcedKeyMask >> keyId) & 1) != 0;
                                if (!isFutureForced)
                                {
                                    if (slot.Hand == HandSide.Left)
                                    {
                                        if (frame.TriedDomFreshLeft && remBudget <= frame.DisjointLeftCount
                                            && (actSwitchLeqCooldown || actCands.Count == 1))
                                        {
                                            slotOk = false;
                                        }
                                    }
                                    else
                                    {
                                        if (frame.TriedDomFreshRight && remBudget <= frame.DisjointRightCount
                                            && (actSwitchLeqCooldown || actCands.Count == 1))
                                        {
                                            slotOk = false;
                                        }
                                    }

                                    if (slotOk)
                                    {
                                        int sig = meta.CompSig[slotIdx];
                                        if (sig >= 0
                                            && (meta.CompKeyMask[slotIdx] & (frame.UsedKeyMask | frame.FutureForcedKeyMask)) == 0
                                            && (meta.CompActUnionMask[slotIdx] & frame.ActiveActMask) == 0)
                                        {
                                            for (int ts = 0; ts < frame.TriedCompSigCount; ts++)
                                            {
                                                if (frame.TriedCompSigs[ts] == sig)
                                                {
                                                    slotOk = false;
                                                    break;
                                                }
                                            }
                                        }
                                    }
                                }

                                if (slotOk)
                                {
                                    nextUsedMask = (ushort)(frame.UsedKeyMask | (1 << keyId));
                                    if (!SatisfiesSuffixReservations(
                                        nextUsedMask, i + 1, budget.TotalDistinctKeyLimit, meta,
                                        sufForcedL, sufForcedR, sufMinReqL, sufMinReqR, sufBaseIndex))
                                    {
                                        slotOk = false;
                                    }
                                }
                            }
                        }
                        else if (slotOk)
                        {
                            int prevK = lastActionOnKey[keyId];
                            if (prevK >= 0 && spec.PressTimeSec < GetKeyMinBusyEnd(specs, prevK, i, keyCooldownSec) - 1e-6)
                                slotOk = false;
                        }

                        if (!slotOk)
                        {
                            frame.CandCursor++;
                            frame.ActCursor = 0;
                            continue;
                        }

                        frame.CurrentCandIsNewKey = isNewKey;
                        frame.CurrentCandNextUsedMask = nextUsedMask;
                    }

                    while (frame.ActCursor < actCands.Count)
                    {
                        var act = actCands[frame.ActCursor];
                        int actIdx = (int)act;

                        if (!IsActuatorFeasibleInSearch(
                            specs, layout, actActiveStack[actIdx], chosenSlots, prefixMaxActBusyEnd,
                            act, slotIdx, i, frame.ChordSlotsMask, frame.ChordActsMask, actSwitchSec))
                        {
                            frame.ActCursor++;
                            continue;
                        }

                        frame.TriedAnyActForCurrentCand = true;
                        chosenSlots[i] = slotIdx;
                        chosenActs[i] = act;

                        if (i + 1 == end)
                            return true;

                        frame.HasPushedChild = true;
                        frame.ChosenKeyId = keyId;
                        frame.ChosenActIdx = actIdx;
                        frame.PrevLastActionOnKey = lastActionOnKey[keyId];

                        lastActionOnKey[keyId] = i;
                        actActiveStack[actIdx].Add(i);

                        var child = frames[sp + 1];
                        child.Initialized = false;
                        child.UsedKeyMask = frame.CurrentCandNextUsedMask;
                        bool sameTab = specs[i + 1].TabubId == spec.TabubId;
                        child.LeftUsedInTabub = sameTab ? (frame.LeftUsedInTabub + (slot.Hand == HandSide.Left ? 1 : 0)) : 0;
                        child.RightUsedInTabub = sameTab ? (frame.RightUsedInTabub + (slot.Hand == HandSide.Right ? 1 : 0)) : 0;
                        bool sameChord = specs[i + 1].ChordGroupId == spec.ChordGroupId;
                        child.ChordSlotsMask = sameChord ? (ushort)(frame.ChordSlotsMask | (1 << slotIdx)) : (ushort)0;
                        child.ChordActsMask = sameChord ? (ushort)(frame.ChordActsMask | (1 << actIdx)) : (ushort)0;

                        sp++;
                        pushed = true;
                        break;
                    }

                    if (pushed)
                        break;

                    if (frame.TriedAnyActForCurrentCand && frame.CurrentCandIsNewKey
                        && ((frame.FutureForcedKeyMask >> keyId) & 1) == 0)
                    {
                        int remBudget = budget.TotalDistinctKeyLimit - PopCount16(frame.UsedKeyMask);
                        if (slot.Hand == HandSide.Left)
                        {
                            if (((frame.DisjointLeftSlotsMask >> slotIdx) & 1) != 0
                                && remBudget <= frame.DisjointLeftCount
                                && (actSwitchLeqCooldown || actCands.Count == 1))
                            {
                                frame.TriedDomFreshLeft = true;
                            }
                        }
                        else
                        {
                            if (((frame.DisjointRightSlotsMask >> slotIdx) & 1) != 0
                                && remBudget <= frame.DisjointRightCount
                                && (actSwitchLeqCooldown || actCands.Count == 1))
                            {
                                frame.TriedDomFreshRight = true;
                            }
                        }

                        int sig = meta.CompSig[slotIdx];
                        if (sig >= 0
                            && (meta.CompKeyMask[slotIdx] & (frame.UsedKeyMask | frame.FutureForcedKeyMask)) == 0
                            && (meta.CompActUnionMask[slotIdx] & frame.ActiveActMask) == 0
                            && frame.TriedCompSigCount < frame.TriedCompSigs.Length)
                        {
                            frame.TriedCompSigs[frame.TriedCompSigCount++] = sig;
                        }
                    }

                    frame.CandCursor++;
                    frame.ActCursor = 0;
                }

                if (!pushed)
                {
                    if (deadStates.Count < maxDeadStates)
                        deadStates.Add(frame.StateKey);
                    sp--;
                }
            }

            return false;
        }

        private static void ComputeDisjointFreshPool(
            Key16Layout layout,
            RepairLayoutMeta meta,
            int[] handSlots,
            ushort usedOrForcedKeys,
            ushort forbiddenActMask,
            bool actSwitchLeqCooldown,
            out int count,
            out ushort slotsMask)
        {
            count = 0;
            slotsMask = 0;
            ushort claimedActs = forbiddenActMask;

            for (int hi = 0; hi < handSlots.Length; hi++)
            {
                int s = handSlots[hi];
                if (((usedOrForcedKeys >> meta.SlotKeyId[s]) & 1) != 0)
                    continue;
                var cands = layout.Slots[s].GetEffectiveCandidates();
                if (!actSwitchLeqCooldown && cands.Count != 1)
                    continue;

                for (int ci = 0; ci < cands.Count; ci++)
                {
                    int ai = (int)cands[ci];
                    if (ai >= 0 && ai < 12 && ((claimedActs >> ai) & 1) == 0)
                    {
                        claimedActs |= (ushort)(1 << ai);
                        slotsMask |= (ushort)(1 << s);
                        count++;
                        break;
                    }
                }
            }
        }

        private static bool IsActuatorFeasibleInSearch(
            RepairActionSpec[] specs,
            Key16Layout layout,
            List<int> activeOnActuator,
            int[] chosenSlots,
            double[] prefixMaxActBusyEnd,
            ActuatorId actuator,
            int targetSlotIndex,
            int currentIndex,
            ushort chordSlotsMask,
            ushort chordActsMask,
            double actSwitchSec)
        {
            int actIdx = (int)actuator;
            double pressTimeSec = specs[currentIndex].PressTimeSec;
            int currentChordId = specs[currentIndex].ChordGroupId;

            if (((chordActsMask >> actIdx) & 1) != 0)
            {
                bool chordPairOk = false;
                for (int s = 0; s < layout.Slots.Length; s++)
                {
                    if (((chordSlotsMask >> s) & 1) == 0) continue;
                    for (int r = 0; r < layout.AllowedActuatorPairs.Count; r++)
                    {
                        if (layout.AllowedActuatorPairs[r].Matches(actuator, s, targetSlotIndex, allowSimultaneousOnly: true))
                        {
                            chordPairOk = true;
                            break;
                        }
                    }
                    if (chordPairOk) break;
                }
                if (!chordPairOk)
                    return false;
            }

            for (int k = activeOnActuator.Count - 1; k >= 0; k--)
            {
                int prevIdx = activeOnActuator[k];
                if (prefixMaxActBusyEnd[prevIdx] <= pressTimeSec - 1e-6)
                    break;
                if (pressTimeSec >= GetActMinBusyEnd(specs, prevIdx, currentIndex, actSwitchSec) - 1e-6)
                    continue;

                int prevSlot = chosenSlots[prevIdx];
                if (prevSlot == targetSlotIndex)
                    return false;

                bool sameChord = specs[prevIdx].ChordGroupId == currentChordId;
                bool prevHold = specs[prevIdx].Action.IsMandatoryHold;
                double deltaMs = (pressTimeSec - specs[prevIdx].PressTimeSec) * 1000.0;

                bool pairedOk = false;
                for (int r = 0; r < layout.AllowedActuatorPairs.Count; r++)
                {
                    var rule = layout.AllowedActuatorPairs[r];
                    if (sameChord && rule.Kind != ActuatorPairKind.SimultaneousDoublePress)
                        continue;
                    if (prevHold && rule.Kind == ActuatorPairKind.RollSlide)
                        continue;
                    if (rule.Matches(actuator, prevSlot, targetSlotIndex, allowSimultaneousOnly: sameChord)
                        && deltaMs >= rule.MinTransitionMs - 1e-4)
                    {
                        pairedOk = true;
                        break;
                    }
                }

                if (!pairedOk)
                    return false;
            }

            return true;
        }

        private static bool MaterializeRepairedPlan(
            List<TabubSegment> tabubs,
            RepairActionSpec[] specs,
            int[] chosenSlots,
            ActuatorId[] chosenActs,
            Key16Layout layout,
            EffectiveKeyBudget budget,
            PlannerSettings settings,
            double nomHoldSec,
            double minHoldSec,
            double maxHoldSec,
            double keyCooldownSec,
            double actSwitchSec,
            double planningScale,
            out List<PlannedHit> hits,
            out int distinctKeysUsedCount)
        {
            hits = new List<PlannedHit>(specs.Length);
            distinctKeysUsedCount = 0;

            var usedDistinctKeys = new HashSet<VirtualKeyCode>();
            var keyHistory = new Dictionary<VirtualKeyCode, List<ActiveOccupant>>();
            var actuatorHistory = new Dictionary<ActuatorId, List<ActiveOccupant>>();

            int cursor = 0;
            for (int tIdx = 0; tIdx < tabubs.Count; tIdx++)
            {
                var tab = tabubs[tIdx];
                if (tab.Groups.Count == 0) continue;

                double nextTabubStartSec = double.PositiveInfinity;
                for (int nt = tIdx + 1; nt < tabubs.Count; nt++)
                {
                    if (tabubs[nt].Groups.Count > 0)
                    {
                        nextTabubStartSec = tabubs[nt].Groups[0].TimeSec;
                        break;
                    }
                }

                int tabMemberCount = 0;
                for (int gi = 0; gi < tab.Groups.Count; gi++)
                    tabMemberCount += tab.Groups[gi].Members.Count;

                var tabOccupants = new List<ActiveOccupant>(tabMemberCount);
                int leftUsedInTabub = 0;
                int rightUsedInTabub = 0;

                for (int gi = 0; gi < tab.Groups.Count; gi++)
                {
                    var grp = tab.Groups[gi];
                    var usedSlotsThisChord = new HashSet<int>();
                    var usedActuatorsThisChord = new HashSet<ActuatorId>();

                    for (int mi = 0; mi < grp.Members.Count; mi++)
                    {
                        var sp = specs[cursor];
                        var act = sp.Action;
                        int slotIdx = chosenSlots[cursor];
                        var chosenActuator = chosenActs[cursor];

                        if (slotIdx < 0 || slotIdx >= layout.Slots.Length || !budget.IsSlotAllowed(slotIdx))
                            return false;

                        var chosenSlot = layout.Slots[slotIdx];
                        if (usedSlotsThisChord.Contains(slotIdx))
                            return false;
                        if (sp.HandLocked && chosenSlot.Hand != sp.DesiredHand)
                            return false;
                        if (sp.ForcedKey.HasValue && chosenSlot.PhysicalKey != sp.ForcedKey.Value)
                            return false;
                        if (sp.ExplicitHandCap.HasValue)
                        {
                            int usedForHand = chosenSlot.Hand == HandSide.Left ? leftUsedInTabub : rightUsedInTabub;
                            if (usedForHand >= sp.ExplicitHandCap.Value)
                                return false;
                        }
                        if (!usedDistinctKeys.Contains(chosenSlot.PhysicalKey)
                            && usedDistinctKeys.Count >= budget.TotalDistinctKeyLimit)
                        {
                            return false;
                        }

                        double pressTimeSec = sp.PressTimeSec;
                        double pressTime1xSec = sp.PressTime1xSec;
                        double plannedReleaseSec = sp.InitialReleaseSec;

                        List<ActiveOccupant> keyShortenTargets = null;
                        bool keyOk = CheckKeyFeasible(
                            keyHistory, chosenSlot.PhysicalKey, pressTimeSec, keyCooldownSec, minHoldSec,
                            permitShortening: false, out keyShortenTargets);
                        if (!keyOk && settings.AllowHoldShorteningForFeasibility)
                        {
                            keyOk = CheckKeyFeasible(
                                keyHistory, chosenSlot.PhysicalKey, pressTimeSec, keyCooldownSec, minHoldSec,
                                permitShortening: true, out keyShortenTargets);
                        }
                        if (!keyOk)
                            return false;

                        string pairNote = null;
                        if (usedActuatorsThisChord.Contains(chosenActuator))
                        {
                            bool chordPairOk = false;
                            int pairedSlot = -1;
                            foreach (int sIdx in usedSlotsThisChord)
                            {
                                if (layout.AllowedActuatorPairs.Any(r => r.Matches(chosenActuator, sIdx, slotIdx, allowSimultaneousOnly: true)))
                                {
                                    chordPairOk = true;
                                    pairedSlot = sIdx;
                                    break;
                                }
                            }
                            if (!chordPairOk)
                                return false;
                            pairNote = $"DoublePress({chosenActuator}:{layout.GetSlot(pairedSlot).DisplayLabel}+{chosenSlot.DisplayLabel})";
                        }

                        List<ActiveOccupant> actShortenTargets = null;
                        string actPairNote = null;
                        bool actOk = CheckActuatorFeasible(
                            actuatorHistory, layout, chosenActuator, slotIdx, pressTimeSec, actSwitchSec, minHoldSec,
                            permitShortening: false, out actShortenTargets, out actPairNote);
                        if (!actOk && settings.AllowHoldShorteningForFeasibility)
                        {
                            actOk = CheckActuatorFeasible(
                                actuatorHistory, layout, chosenActuator, slotIdx, pressTimeSec, actSwitchSec, minHoldSec,
                                permitShortening: true, out actShortenTargets, out actPairNote);
                        }
                        if (!actOk)
                            return false;

                        bool shortenedAny = false;
                        if (keyShortenTargets != null)
                        {
                            foreach (var kt in keyShortenTargets)
                            {
                                ApplyShorteningIfNeeded(kt, pressTimeSec - keyCooldownSec, hits, planningScale);
                                shortenedAny = true;
                            }
                        }
                        if (actShortenTargets != null)
                        {
                            foreach (var at in actShortenTargets)
                            {
                                ApplyShorteningIfNeeded(at, pressTimeSec - actSwitchSec, hits, planningScale);
                                shortenedAny = true;
                            }
                        }

                        usedDistinctKeys.Add(chosenSlot.PhysicalKey);
                        usedSlotsThisChord.Add(slotIdx);
                        usedActuatorsThisChord.Add(chosenActuator);
                        if (chosenSlot.Hand == HandSide.Left) leftUsedInTabub++;
                        else rightUsedInTabub++;

                        bool isPrefHand = chosenSlot.Hand == sp.DesiredHand;
                        bool isPrefSlot = false;
                        for (int ci = 0; ci < sp.CandidateSlots.Length; ci++)
                        {
                            if (sp.CandidateSlots[ci].SlotIndex == slotIdx)
                            {
                                isPrefHand = sp.CandidateIsPrefHand[ci];
                                isPrefSlot = sp.CandidateIsPrefSlot[ci];
                                break;
                            }
                        }

                        string tag = !string.IsNullOrEmpty(pairNote)
                            ? pairNote
                            : (isPrefSlot ? $"Pref({chosenSlot.DisplayLabel})"
                                : isPrefHand ? $"AltFinger({chosenSlot.DisplayLabel})"
                                : $"HandOverflow({chosenSlot.Hand}:{chosenSlot.DisplayLabel})");
                        if (!string.IsNullOrEmpty(actPairNote) && string.IsNullOrEmpty(pairNote))
                            tag += "+" + actPairNote;
                        if (shortenedAny) tag += "+ShortenedHold";
                        tag += "+BacktrackRepaired";

                        var tier = ClassifyTier(tabMemberCount, chosenSlot, usedDistinctKeys.Count, tab.Groups.Count, settings.AdaptiveTierMode);
                        double release1xSec = plannedReleaseSec * planningScale;
                        double? chartHoldEnd1xSec = act.IsMandatoryHold ? act.MandatoryHoldEnd1xSec : (double?)null;

                        int hitIdx = hits.Count;
                        hits.Add(new PlannedHit
                        {
                            ActionIndex = act.ActionIndex,
                            TileIndex = act.TileIndex,
                            ChordGroupId = act.ChordGroupId,
                            ChordSize = act.ChordSize,
                            TabubId = tab.TabubId,
                            TabubLength = tabMemberCount,
                            IndexInTabub = sp.IndexInTabub,
                            Kind = act.Kind,
                            TargetTime1xSec = pressTime1xSec,
                            PressTimeSec = pressTimeSec,
                            ReleaseTime1xSec = release1xSec,
                            ReleaseTimeSec = plannedReleaseSec,
                            ChartHoldEnd1xSec = chartHoldEnd1xSec,
                            IsMandatoryHold = act.IsMandatoryHold,
                            AssignedHand = chosenSlot.Hand,
                            SlotIndex = chosenSlot.SlotIndex,
                            PhysicalKey = chosenSlot.PhysicalKey,
                            KeyLabel = chosenSlot.DisplayLabel,
                            ResolvedActuator = chosenActuator,
                            ActiveTier = tier,
                            IsExecutable = true,
                            SelectionReason = $"{tab.SegmentationReason} | {tag}",
                            DiagnosticWarning = null
                        });

                        var occ = new ActiveOccupant
                        {
                            HitListIndex = hitIdx,
                            SlotIndex = chosenSlot.SlotIndex,
                            PhysicalKey = chosenSlot.PhysicalKey,
                            Actuator = chosenActuator,
                            PressTimeSec = pressTimeSec,
                            ReleaseTimeSec = plannedReleaseSec,
                            IsMandatoryHold = act.IsMandatoryHold,
                            TabubId = tab.TabubId
                        };
                        AddOccupant(keyHistory, chosenSlot.PhysicalKey, occ);
                        AddOccupant(actuatorHistory, chosenActuator, occ);
                        tabOccupants.Add(occ);

                        cursor++;
                    }
                }

                RefineTabubReleaseWave(tabOccupants, hits, settings, nextTabubStartSec, minHoldSec, maxHoldSec, planningScale);
            }

            distinctKeysUsedCount = usedDistinctKeys.Count;
            return cursor == specs.Length && hits.Count == specs.Length;
        }

        private static double SampleGaussian(Random rng, double sigma)
        {
            double u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
            double u2 = 1.0 - rng.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2) * sigma;
        }
    }
}
