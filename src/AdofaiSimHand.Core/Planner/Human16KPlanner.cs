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
        /// <summary>1.0x nominal release time (seconds).</summary>
        public double ReleaseTime1xSec { get; init; }
        /// <summary>Projected playback-speed release time (seconds).</summary>
        public double ReleaseTimeSec { get; init; }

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
                            double release1xSec = act.IsMandatoryHold
                                ? act.MandatoryHoldEnd1xSec
                                : plannedReleaseSec * planningScale;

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
                                ReleaseTime1xSec = act.IsMandatoryHold ? act.MandatoryHoldEnd1xSec : pressTime1xSec + minHoldSec,
                                ReleaseTimeSec = plannedReleaseSec,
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
                ReleaseTime1xSec = Math.Max(old.TargetTime1xSec + 0.005, newReleaseSec * planningScale),
                ReleaseTimeSec = newReleaseSec,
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
                double relSec = h.IsMandatoryHold
                    ? Math.Max(pressSec + minHoldSec, h.ReleaseTime1xSec / speed)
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

                // Keep ReleaseTime1xSec synchronized with projected ReleaseTimeSec for ordinary keys
                // so Async SkyHookEvent KeyReleased timestamps match the exact projected release moment at 0.5x/1.5x/2.0x!
                double projectedRel1x = h.IsMandatoryHold ? h.ReleaseTime1xSec : relSec * speed;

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
                ReleaseTime1xSec = h.IsMandatoryHold ? h.ReleaseTime1xSec : newRelSec * speed,
                ReleaseTimeSec = newRelSec,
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

        private static double SampleGaussian(Random rng, double sigma)
        {
            double u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
            double u2 = 1.0 - rng.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2) * sigma;
        }
    }
}
