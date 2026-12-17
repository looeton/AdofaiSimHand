using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Core.Planner
{
    internal sealed class ChronologicalGroup
    {
        public int GroupIndex;
        public int ChordGroupId;
        public double TimeSec; // planning-clock seconds (1.0x under LockOriginal1x, scaled under ReplanForCurrentSpeed)
        public double Time1xSec;
        public double GapFromPrevMs; // NaN for index 0
        public double GapToNextMs;   // NaN for last
        public double TileBpm;
        public bool IsBeatAccent;
        public List<ExpandedInputAction> Members = new List<ExpandedInputAction>();
    }

    internal enum HandAssignmentMode
    {
        Absolute = 0,
        AlternateFromPrev = 1,
        KeepPrev = 2
    }

    internal sealed class TabubSegment
    {
        public int TabubId;
        public HandSide AssignedHand;
        public HandAssignmentMode HandMode;
        public List<ChronologicalGroup> Groups = new List<ChronologicalGroup>();
        public string SegmentationReason;
        public bool HandLockedByOverride;
        public TileOverrideRule ActiveOverride;
    }

    /// <summary>
    /// Implements the unified strict precedence pipeline for grouping & hand-switching:
    /// P1 TileOverride -> P2 Explicit Never/Always gates -> P3 Repeat Pattern Protection -> P4 True IdleReset -> P5 MaxIndexBpm -> P6 Multi-candidate Burst Split.
    /// </summary>
    internal static class PatternAndTabubSegmenter
    {
        public static List<TabubSegment> Segment(
            IReadOnlyList<ExpandedInputAction> actions,
            PlannerSettings settings,
            double planningTimeScale)
        {
            var chronoGroups = BuildChronologicalGroups(actions, planningTimeScale);
            if (chronoGroups.Count == 0)
                return new List<TabubSegment>();

            // Step 3 (pre-pass): Detect repeating gap patterns BEFORE IdleReset!
            bool[] inProtectedRepeat = settings.EnablePatternDetection
                ? DetectProtectedRepeatGaps(chronoGroups)
                : new bool[chronoGroups.Count];

            // Build preliminary tabubs using strict orthogonal group/hand decisions.
            var rawTabubs = new List<TabubSegment>();
            double stepMs = 60000.0 / Math.Max(1.0, settings.MaxIndexBpm);

            HandSide currentHand = settings.StartingHand;
            TabubSegment current = new TabubSegment
            {
                TabubId = 0,
                AssignedHand = currentHand,
                HandMode = HandAssignmentMode.Absolute,
                SegmentationReason = "StartHand"
            };
            var firstOverride = FindOverride(settings, chronoGroups[0].Members[0].TileIndex);
            if (firstOverride?.ForceHand != null)
            {
                current.AssignedHand = firstOverride.ForceHand.Value;
                currentHand = firstOverride.ForceHand.Value;
                current.HandLockedByOverride = true;
                current.ActiveOverride = firstOverride;
                current.SegmentationReason = $"Override(T{firstOverride.StartTileIndex}:Hand={currentHand})";
            }
            else if (firstOverride != null)
            {
                current.ActiveOverride = firstOverride;
            }
            current.Groups.Add(chronoGroups[0]);

            for (int i = 1; i < chronoGroups.Count; i++)
            {
                var g = chronoGroups[i];
                var prev = chronoGroups[i - 1];
                double gapMs = g.GapFromPrevMs;
                double gapBpm = gapMs > 1e-4 ? 60000.0 / gapMs : 999999.0;
                double refBpm = settings.BpmReference == BpmReferenceMode.TileTbpm ? g.TileBpm : gapBpm;

                var ov = FindOverride(settings, g.Members[0].TileIndex);
                bool protectedRepeatGap = inProtectedRepeat[i]; // gap entering group i

                // --- Decision A: CanMerge into same Tabub? ---
                bool merge;
                string mergeReason;

                // P1: Override forces reset, hand lock boundary, per-hand cap boundary, or explicit tabub size reached
                if (ov != null && ov.ForceResetToStartHand && ov.StartTileIndex == g.Members[0].TileIndex)
                {
                    merge = false;
                    mergeReason = $"OverrideReset(T{ov.StartTileIndex})";
                }
                else if (ov?.ForceHand != null && (!current.HandLockedByOverride || ov.ForceHand.Value != current.AssignedHand))
                {
                    merge = false;
                    mergeReason = $"OverrideHandSwitch({ov.ForceHand.Value})";
                }
                else if (current.HandLockedByOverride && (ov?.ForceHand == null || ov.ForceHand.Value != current.AssignedHand))
                {
                    merge = false;
                    mergeReason = "OverrideHandEnd";
                }
                else if ((ov?.MaxKeysPerHand ?? -1) != (current.ActiveOverride?.MaxKeysPerHand ?? -1))
                {
                    merge = false;
                    mergeReason = "OverrideCapBoundary";
                }
                else if (current.ActiveOverride?.ForceTabubSize != null && current.Groups.Count >= current.ActiveOverride.ForceTabubSize.Value)
                {
                    merge = false;
                    mergeReason = $"OverrideTabubCap({current.ActiveOverride.ForceTabubSize.Value})";
                }
                // P2: Explicit NeverRoll / AlwaysRoll gates
                else if (settings.NeverRollBpm > 0 && refBpm <= settings.NeverRollBpm)
                {
                    merge = false;
                    mergeReason = $"NeverRoll({refBpm:F0}<={settings.NeverRollBpm:F0})";
                }
                else if (settings.AlwaysRollBpm > 0 && refBpm >= settings.AlwaysRollBpm)
                {
                    merge = true;
                    mergeReason = $"AlwaysRoll({refBpm:F0}>={settings.AlwaysRollBpm:F0})";
                }
                // P4: True IdleReset (ONLY outside protected repeat cycles!)
                else if (!protectedRepeatGap && IsTrueIdlePause(gapMs, prev.GapFromPrevMs, g.GapToNextMs, stepMs, settings.FixedIdleResetMs))
                {
                    merge = false;
                    mergeReason = $"TrueIdleReset({gapMs:F0}ms)";
                }
                // P5: Baseline MaxIndexBpm single threshold
                else if (gapMs < stepMs)
                {
                    merge = true;
                    mergeReason = protectedRepeatGap
                        ? $"PatternRoll({gapMs:F1}ms<{stepMs:F1}ms)"
                        : $"Roll({gapMs:F1}ms<{stepMs:F1}ms)";
                }
                else
                {
                    merge = false;
                    mergeReason = protectedRepeatGap
                        ? $"PatternSplit({gapMs:F1}ms)"
                        : $"Index({gapMs:F1}ms>={stepMs:F1}ms)";
                }

                if (merge)
                {
                    current.Groups.Add(g);
                    if (ov != null && current.ActiveOverride == null)
                        current.ActiveOverride = ov;
                    continue;
                }

                // Close current tabub and record hand-transition rule for next tabub (Decision B: HandSwitch orthogonal to Merge!)
                rawTabubs.Add(current);

                HandSide nextHand;
                HandAssignmentMode nextHandMode;
                bool handLocked = false;
                string handReason;

                if (ov?.ForceHand != null)
                {
                    nextHand = ov.ForceHand.Value;
                    nextHandMode = HandAssignmentMode.Absolute;
                    handLocked = true;
                    handReason = $"OverrideHand({nextHand})";
                }
                else if (ov != null && ov.ForceResetToStartHand && ov.StartTileIndex == g.Members[0].TileIndex)
                {
                    nextHand = settings.StartingHand;
                    nextHandMode = HandAssignmentMode.Absolute;
                    handReason = "OverrideResetStart";
                }
                else if (protectedRepeatGap)
                {
                    if (settings.RepeatPatternPolicy == RepeatPatternHandPolicy.ResetToStartHand)
                    {
                        nextHand = settings.StartingHand;
                        nextHandMode = HandAssignmentMode.Absolute;
                        handReason = "RepeatPolicy:ResetStart";
                    }
                    else
                    {
                        nextHand = Opposite(current.AssignedHand);
                        nextHandMode = HandAssignmentMode.AlternateFromPrev;
                        handReason = "RepeatPolicy:Alternate";
                    }
                }
                else if (IsTrueIdlePause(gapMs, prev.GapFromPrevMs, g.GapToNextMs, stepMs, settings.FixedIdleResetMs))
                {
                    nextHand = settings.StartingHand;
                    nextHandMode = HandAssignmentMode.Absolute;
                    handReason = $"IdleReset({gapMs:F0}ms->Start:{nextHand})";
                }
                else if (settings.AlwaysIndexBpm > 0 && refBpm >= settings.AlwaysIndexBpm)
                {
                    nextHand = Opposite(current.AssignedHand);
                    nextHandMode = HandAssignmentMode.AlternateFromPrev;
                    handReason = $"AlwaysIndex({refBpm:F0}>={settings.AlwaysIndexBpm:F0})";
                }
                else if (settings.NeverIndexBpm > 0 && refBpm <= settings.NeverIndexBpm)
                {
                    nextHand = current.AssignedHand;
                    nextHandMode = HandAssignmentMode.KeepPrev;
                    handReason = $"NeverIndex({refBpm:F0}<={settings.NeverIndexBpm:F0})";
                }
                else
                {
                    nextHand = Opposite(current.AssignedHand);
                    nextHandMode = HandAssignmentMode.AlternateFromPrev;
                    handReason = "Alternate";
                }

                currentHand = nextHand;
                current = new TabubSegment
                {
                    TabubId = rawTabubs.Count,
                    AssignedHand = currentHand,
                    HandMode = nextHandMode,
                    HandLockedByOverride = handLocked,
                    ActiveOverride = ov,
                    SegmentationReason = $"{mergeReason} | {handReason}"
                };
                current.Groups.Add(g);
            }

            rawTabubs.Add(current);

            // Step 6: Split ultra-long single-hand bursts first, THEN resolve relative hand alternation from the ACTUAL
            // last emitted hand of the previous split segment (preserving Absolute rules like IdleReset & ForceHand!).
            var splitTabubs = new List<TabubSegment>(rawTabubs.Count);
            HandSide? lastFinalHand = null;
            for (int t = 0; t < rawTabubs.Count; t++)
            {
                var tab = rawTabubs[t];
                HandSide startHand = tab.AssignedHand;
                if (lastFinalHand.HasValue)
                {
                    if (tab.HandMode == HandAssignmentMode.AlternateFromPrev)
                        startHand = Opposite(lastFinalHand.Value);
                    else if (tab.HandMode == HandAssignmentMode.KeepPrev)
                        startHand = lastFinalHand.Value;
                }
                tab.AssignedHand = startHand;

                int maxCap = tab.ActiveOverride?.MaxKeysPerHand ?? 8;
                maxCap = Math.Max(1, Math.Min(8, maxCap));

                int totalMembers = CountMembers(tab.Groups);
                bool canSplitGroups = tab.Groups.Count >= 2;
                bool shouldConsiderSplit = canSplitGroups && !tab.HandLockedByOverride
                    && (totalMembers > maxCap
                        || (settings.EnableBeatAccentSplitting && tab.Groups.Count >= 6 && HasClearInternalBeatAccents(tab.Groups) && tab.ActiveOverride?.ForceTabubSize == null));

                if (!shouldConsiderSplit)
                {
                    tab.TabubId = splitTabubs.Count;
                    splitTabubs.Add(tab);
                    lastFinalHand = tab.AssignedHand;
                    continue;
                }

                var chunks = ChooseBestBurstSplit(tab.Groups, maxCap, settings.EnableBeatAccentSplitting);
                string burstSplitLabel = chunks.Count > 1 ? FormatBurstSplitLabel(chunks) : null;
                HandSide h = startHand;
                for (int c = 0; c < chunks.Count; c++)
                {
                    if (chunks[c].Count == 0) continue;
                    var sub = new TabubSegment
                    {
                        TabubId = splitTabubs.Count,
                        AssignedHand = h,
                        HandMode = c == 0 ? tab.HandMode : HandAssignmentMode.AlternateFromPrev,
                        HandLockedByOverride = false,
                        ActiveOverride = tab.ActiveOverride,
                        SegmentationReason = chunks.Count == 1
                            ? tab.SegmentationReason
                            : $"{tab.SegmentationReason} | {burstSplitLabel}[{c + 1}/{chunks.Count}]"
                    };
                    sub.Groups.AddRange(chunks[c]);
                    splitTabubs.Add(sub);
                    lastFinalHand = h;
                    h = Opposite(h);
                }
            }

            return splitTabubs;
        }

        /// <summary>
        /// Deterministic IdleReset condition (only invoked when !inProtectedRepeatCycle).
        /// Steady slow beats (e.g. 500ms or 1263ms where gapMs ≈ prevGapMs) MUST NOT reset to one finger;
        /// IdleReset only fires on genuine musical rests/phrase breaks or explicit fixed thresholds.
        /// </summary>
        public static bool IsTrueIdlePause(double gapMs, double prevGapMs, double nextGapMs, double stepMs, double fixedIdleResetMs)
        {
            if (double.IsNaN(gapMs)) return false;
            if (fixedIdleResetMs > 0)
                return gapMs >= fixedIdleResetMs;

            // Genuine long musical silence (>= 1.5s) always resets to starting hand
            if (gapMs >= 1500.0)
                return true;

            double longThreshold = Math.Max(225.0, 3.0 * stepMs);
            if (gapMs >= longThreshold && !double.IsNaN(prevGapMs) && prevGapMs > 1e-3 && gapMs >= 1.5 * prevGapMs)
                return true;

            if (gapMs >= 90.0 && !double.IsNaN(nextGapMs) && nextGapMs > 1e-3 && gapMs >= 2.0 * nextGapMs)
                return true;

            if (gapMs >= 150.0 && !double.IsNaN(prevGapMs) && prevGapMs > 1e-3 && gapMs >= 3.0 * prevGapMs)
                return true;

            return false;
        }

        /// <summary>
        /// Detects periodic gap cycles (periods 2..6) spanning at least 2 repetitions and marks internal gaps
        /// as protected so IdleReset does not break repeating rhythms (e.g. [0, 20, 170, 190, 340, 360 ms]).
        /// </summary>
        private static bool[] DetectProtectedRepeatGaps(List<ChronologicalGroup> groups)
        {
            int n = groups.Count;
            bool[] protectedEntering = new bool[n];
            if (n < 4) return protectedEntering;

            // gaps[k] = gap entering group k+1 (k = 0 .. n-2)
            int m = n - 1;
            double[] gaps = new double[m];
            for (int k = 0; k < m; k++)
                gaps[k] = groups[k + 1].GapFromPrevMs;

            for (int period = 2; period <= 6; period++)
            {
                if (m < period + 2) continue;
                int k = 0;
                while (k + period < m)
                {
                    // Pre-check seed period BEFORE scanning forward: if any gap in [k..k+period-1] exceeds 400ms (or NaN),
                    // jump directly past the last oversized gap so long uniform slow streams stay strictly O(N) instead of O(N^2)!
                    int badIdx = -1;
                    for (int c = period - 1; c >= 0; c--)
                    {
                        double g = gaps[k + c];
                        if (double.IsNaN(g) || g > 400.0)
                        {
                            badIdx = k + c;
                            break;
                        }
                    }
                    if (badIdx >= 0)
                    {
                        k = badIdx + 1;
                        continue;
                    }

                    int matches = 0;
                    while (k + period + matches < m && GapsMatch(gaps[k + matches], gaps[k + period + matches]))
                        matches++;

                    // Require at least one full period of consecutive matched gaps (i.e. >= 2 full cycles of gaps).
                    // Seed cycle already passed maxCycleGap <= 400ms, so we ALWAYS advance k = spanEnd!
                    if (matches >= period)
                    {
                        int spanEnd = k + period + matches; // exclusive in gap array
                        for (int gIdx = k; gIdx < spanEnd; gIdx++)
                            protectedEntering[gIdx + 1] = true;
                        k = spanEnd;
                        continue;
                    }
                    k++;
                }
            }

            return protectedEntering;
        }

        private static bool GapsMatch(double a, double b)
        {
            if (double.IsNaN(a) || double.IsNaN(b)) return false;
            double diff = Math.Abs(a - b);
            double tol = Math.Max(4.0, 0.08 * Math.Max(a, b));
            return diff <= tol;
        }

        private static bool HasClearInternalBeatAccents(List<ChronologicalGroup> groups)
        {
            int accentCount = 0;
            for (int i = 1; i < groups.Count - 1; i++)
            {
                if (groups[i].IsBeatAccent) accentCount++;
            }
            return accentCount >= 2;
        }

        private static List<List<ChronologicalGroup>> ChooseBestBurstSplit(
            List<ChronologicalGroup> groups,
            int maxHandCap,
            bool enableBeatAccent)
        {
            int n = groups.Count;
            if (n <= 1)
                return new List<List<ChronologicalGroup>> { new List<ChronologicalGroup>(groups) };

            var candidates = new List<List<int>>();

            // Candidate 1: Keep whole if feasible under maxHandCap
            if (CountMembers(groups) <= maxHandCap)
                candidates.Add(new List<int> { n });

            // Candidate 2: Exact beat-accent-aligned split
            if (enableBeatAccent)
            {
                var accentSplit = BuildAccentSplit(groups, maxHandCap);
                if (accentSplit != null)
                    candidates.Add(accentSplit);
            }

            // Candidate 3: Uniform equal splits (e.g. 9 -> 3+3+3, 12 -> 4+4+4 or 6+6, 16 -> 8+8 or 4+4+4+4)
            for (int parts = 2; parts <= 6; parts++)
            {
                if (n % parts == 0)
                {
                    int sz = n / parts;
                    if (sz >= 2 && sz <= maxHandCap)
                    {
                        var list = new List<int>(parts);
                        for (int p = 0; p < parts; p++) list.Add(sz);
                        candidates.Add(list);
                    }
                }
            }

            // Candidate 4: Balanced minimum-hand-switch splits (only when minParts <= n so zero-sized chunks can NEVER exist!)
            int minParts = Math.Max(2, (int)Math.Ceiling((double)n / maxHandCap));
            if (minParts <= n)
            {
                int baseSz = n / minParts;
                int rem = n % minParts;
                if (baseSz >= 1 && baseSz + (rem > 0 ? 1 : 0) <= maxHandCap)
                {
                    var frontHeavy = new List<int>(minParts);
                    for (int p = 0; p < minParts; p++) frontHeavy.Add(baseSz + (p < rem ? 1 : 0));
                    candidates.Add(frontHeavy);

                    if (rem > 0)
                    {
                        var backHeavy = new List<int>(minParts);
                        for (int p = 0; p < minParts; p++) backHeavy.Add(baseSz + (p >= minParts - rem ? 1 : 0));
                        candidates.Add(backHeavy);
                    }
                }
            }

            // Always include member-count-aware greedy split (guaranteed strictly positive chunk sizes; isolates oversized chords cleanly).
            var greedyFallback = new List<int>();
            {
                int acc = 0;
                int cnt = 0;
                for (int i = 0; i < n; i++)
                {
                    int mc = groups[i].Members.Count;
                    if (cnt > 0 && acc + mc > maxHandCap)
                    {
                        greedyFallback.Add(cnt);
                        acc = 0;
                        cnt = 0;
                    }
                    acc += mc;
                    cnt++;
                    if (mc > maxHandCap)
                    {
                        // Isolate an oversized simultaneous chord group in its own chunk so SolveJointly can split it across hands or report conflict.
                        greedyFallback.Add(cnt);
                        acc = 0;
                        cnt = 0;
                    }
                }
                if (cnt > 0) greedyFallback.Add(cnt);
                candidates.Add(greedyFallback);
            }

            // Score feasible candidates transparently
            List<int> bestSizes = null;
            double bestScore = double.NegativeInfinity;

            foreach (var sizes in candidates)
            {
                if (!ValidateSplitRespectsMemberCap(groups, sizes, maxHandCap))
                    continue;

                double score = ScoreSplitCandidate(groups, sizes, enableBeatAccent);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestSizes = sizes;
                }
            }

            if (bestSizes == null)
                bestSizes = greedyFallback;

            var result = new List<List<ChronologicalGroup>>(bestSizes.Count);
            int offset = 0;
            foreach (int sz in bestSizes)
            {
                if (sz <= 0) continue;
                result.Add(groups.GetRange(offset, sz));
                offset += sz;
            }
            return result;
        }

        private static List<int> BuildAccentSplit(List<ChronologicalGroup> groups, int maxHandCap)
        {
            var boundaries = new List<int> { 0 };
            for (int i = 1; i < groups.Count; i++)
            {
                if (groups[i].IsBeatAccent)
                    boundaries.Add(i);
            }
            boundaries.Add(groups.Count);
            if (boundaries.Count <= 2) return null;

            var sizes = new List<int>(boundaries.Count - 1);
            for (int i = 0; i < boundaries.Count - 1; i++)
            {
                int sz = boundaries[i + 1] - boundaries[i];
                if (sz <= 0 || sz > maxHandCap) return null;
                sizes.Add(sz);
            }
            return sizes;
        }

        private static bool ValidateSplitRespectsMemberCap(List<ChronologicalGroup> groups, List<int> sizes, int maxHandCap)
        {
            if (sizes == null || sizes.Count == 0) return false;
            int offset = 0;
            foreach (int sz in sizes)
            {
                if (sz <= 0 || offset + sz > groups.Count) return false;
                int members = 0;
                for (int i = 0; i < sz; i++)
                    members += groups[offset + i].Members.Count;
                if (members > maxHandCap) return false;
                offset += sz;
            }
            return offset == groups.Count;
        }

        private static double ScoreSplitCandidate(List<ChronologicalGroup> groups, List<int> sizes, bool enableBeatAccent)
        {
            double score = 0.0;
            int offset = 0;
            int minSz = int.MaxValue;
            int maxSz = 0;

            for (int c = 0; c < sizes.Count; c++)
            {
                int sz = sizes[c];
                if (sz < minSz) minSz = sz;
                if (sz > maxSz) maxSz = sz;

                // Internal split boundary checks
                if (c > 0)
                {
                    bool onAccent = groups[offset].IsBeatAccent;
                    if (enableBeatAccent && onAccent)
                        score += 45.0;
                    else if (enableBeatAccent)
                        score -= 6.0;
                }

                // Penalize awkward single-note trailing tails unless musically accented
                if (sz == 1 && sizes.Count > 1 && !(enableBeatAccent && groups[offset].IsBeatAccent))
                    score -= 35.0;

                // Ergonomic comfort sweet spot (3..5 notes per hand feels cleaner than 7..8 when accent-aligned)
                if (sz >= 2 && sz <= 5)
                    score += 6.0;

                offset += sz;
            }

            // Consistency bonus for equal chunk sizes (e.g. 3+3+3, 4+4, 5+5)
            if (minSz == maxSz)
                score += 18.0;
            else
                score -= (maxSz - minSz) * 5.0;

            // Slight preference for fewer switches when everything else is equal (so unaccented 9 prefers 5+4 over 3+3+3)
            score -= sizes.Count * 8.0;

            return score;
        }

        private static List<ChronologicalGroup> BuildChronologicalGroups(IReadOnlyList<ExpandedInputAction> actions, double scale)
        {
            var list = new List<ChronologicalGroup>();
            ChronologicalGroup last = null;

            for (int i = 0; i < actions.Count; i++)
            {
                var a = actions[i];
                if (last != null && last.ChordGroupId == a.ChordGroupId)
                {
                    last.Members.Add(a);
                    continue;
                }

                double scaledTime = a.TargetTime1xSec / scale;
                var g = new ChronologicalGroup
                {
                    GroupIndex = list.Count,
                    ChordGroupId = a.ChordGroupId,
                    TimeSec = scaledTime,
                    Time1xSec = a.TargetTime1xSec,
                    TileBpm = a.TileBpm * scale,
                    IsBeatAccent = a.IsBeatAccent,
                    GapFromPrevMs = double.NaN,
                    GapToNextMs = double.NaN
                };
                g.Members.Add(a);
                if (last != null)
                {
                    double gapMs = Math.Max(0.0, (g.TimeSec - last.TimeSec) * 1000.0);
                    g.GapFromPrevMs = gapMs;
                    last.GapToNextMs = gapMs;
                }
                list.Add(g);
                last = g;
            }

            return list;
        }

        private static TileOverrideRule FindOverride(PlannerSettings settings, int tileIndex)
        {
            if (settings.TileOverrides == null || settings.TileOverrides.Count == 0)
                return null;
            TileOverrideRule matched = null;
            for (int i = 0; i < settings.TileOverrides.Count; i++)
            {
                var r = settings.TileOverrides[i];
                if (r.AppliesToTile(tileIndex))
                {
                    if (matched == null || r.StartTileIndex >= matched.StartTileIndex)
                        matched = r;
                }
            }
            return matched;
        }

        private static int CountMembers(List<ChronologicalGroup> groups)
        {
            int sum = 0;
            for (int i = 0; i < groups.Count; i++) sum += groups[i].Members.Count;
            return sum;
        }

        private static string FormatBurstSplitLabel(List<List<ChronologicalGroup>> chunks)
        {
            if (chunks.Count <= 8)
                return $"BurstSplit({string.Join("+", GetChunkSizes(chunks))})";

            int minSz = int.MaxValue;
            int maxSz = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                int sz = chunks[i].Count;
                if (sz < minSz) minSz = sz;
                if (sz > maxSz) maxSz = sz;
            }
            return minSz == maxSz
                ? $"BurstSplit({chunks.Count}segs,x{minSz})"
                : $"BurstSplit({chunks.Count}segs,{minSz}..{maxSz})";
        }

        private static List<int> GetChunkSizes(List<List<ChronologicalGroup>> chunks)
        {
            var res = new List<int>(chunks.Count);
            foreach (var c in chunks) res.Add(c.Count);
            return res;
        }

        public static HandSide Opposite(HandSide h) => h == HandSide.Left ? HandSide.Right : HandSide.Left;
    }
}
