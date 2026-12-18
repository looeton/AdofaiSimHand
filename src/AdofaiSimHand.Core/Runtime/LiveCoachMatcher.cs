using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;

namespace AdofaiSimHand.Core.Runtime
{
    public sealed class InputStreamStats
    {
        public int TotalEvents { get; internal set; }
        public int MatchedCount { get; internal set; }
        public int ExactKeyMatchedCount { get; internal set; }
        public int HandMatchedCount { get; internal set; }
        public int MissedRecommendedCount { get; internal set; }
        public int ExtraUnmatchedCount { get; internal set; }
        public double SumSignedTimingOffsetMs { get; internal set; }
        public double SumAbsTimingOffsetMs { get; internal set; }

        public double MeanSignedOffsetMs => MatchedCount > 0 ? SumSignedTimingOffsetMs / MatchedCount : 0.0;
        public double MeanAbsOffsetMs => MatchedCount > 0 ? SumAbsTimingOffsetMs / MatchedCount : 0.0;
        public double HandAccuracyRate => MatchedCount > 0 ? (double)HandMatchedCount / MatchedCount : 0.0;
        public double KeyAccuracyRate => MatchedCount > 0 ? (double)ExactKeyMatchedCount / MatchedCount : 0.0;
    }

    public sealed class CoachMatchFeedback
    {
        public bool Matched { get; init; }
        public int MatchedActionIndex { get; init; } = -1;
        public int MatchedTileIndex { get; init; } = -1;
        public VirtualKeyCode PlayerKey { get; init; }
        public VirtualKeyCode ExpectedKey { get; init; }
        public HandSide? PlayerHand { get; init; }
        public HandSide? ExpectedHand { get; init; }
        public double TimingOffsetMs { get; init; }
        public bool HandMatched { get; init; }
        public bool ExactKeyMatched { get; init; }
        public int SkippedMissedCount { get; init; }
    }

    /// <summary>
    /// Compares real player presses against planned 16K recommendations one-to-one in chronological order:
    /// - Strictly separates RealPlayerStats, RecommendedCoachStats, and SimulatedDemoStats;
    /// - Matches concurrent ChordGroupId hits as an unordered key set (Right-then-Left passes!);
    /// - Matches sequential pseudos (distinct ChordGroupId) in strict order;
    /// - Realigns automatically after missed hits.
    /// </summary>
    public sealed class LiveCoachMatcher
    {
        private FingeringPlan _plan;
        private Key16Layout _layout;
        private bool[] _matchedHits;
        private int _scanCursor;
        private int _recommendedPassedCursor;
        private double _lastPressTimeSec = double.NaN;
        private double _lastObservedClockSec = double.NaN;
        private double _prevObservedClockSec = double.NaN;
        private readonly List<int> _tentativelySkippedAtLastTime = new List<int>();

        private const double DueToleranceSec = 1e-8;
        private const double WrongKeyFutureToleranceSec = 0.025;

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public double MatchWindowMs { get; set; } = 120.0;
        public int RealignLookaheadHits { get; set; } = 6;

        public InputStreamStats RealPlayerStats { get; private set; } = new InputStreamStats();
        public InputStreamStats RecommendedCoachStats { get; private set; } = new InputStreamStats();
        public InputStreamStats SimulatedDemoStats { get; private set; } = new InputStreamStats();

        public void Reset(FingeringPlan plan, Key16Layout layout, int startTileIndex = 0)
        {
            _plan = plan;
            _layout = layout;
            _matchedHits = plan != null ? new bool[plan.Hits.Count] : Array.Empty<bool>();
            _scanCursor = plan != null ? plan.Hits.Count : 0;
            if (plan != null)
            {
                for (int i = 0; i < plan.Hits.Count; i++)
                {
                    if (plan.Hits[i].TileIndex >= startTileIndex)
                    {
                        _scanCursor = i;
                        break;
                    }
                    _matchedHits[i] = true; // before checkpoint
                }
            }
            _recommendedPassedCursor = _scanCursor;
            _lastPressTimeSec = double.NaN;
            _lastObservedClockSec = double.NaN;
            _prevObservedClockSec = double.NaN;
            _tentativelySkippedAtLastTime.Clear();
            RealPlayerStats = new InputStreamStats();
            RecommendedCoachStats = new InputStreamStats();
            SimulatedDemoStats = new InputStreamStats();
        }

        /// <summary>
        /// Advances timeline observation for recommended coach cues ONLY.
        /// Never touches RealPlayerStats.TotalEvents or MatchedCount!
        /// </summary>
        public void ObserveTimelineClock(double currentTimeSec)
        {
            if (_plan == null || !IsFinite(currentTimeSec)) return;

            if (double.IsNaN(_lastObservedClockSec))
            {
                _lastObservedClockSec = currentTimeSec;
            }
            else if (currentTimeSec > _lastObservedClockSec + 1e-9)
            {
                _prevObservedClockSec = _lastObservedClockSec;
                _lastObservedClockSec = currentTimeSec;
            }
            else if (currentTimeSec < _lastObservedClockSec - 1e-9)
            {
                _prevObservedClockSec = double.NaN;
                _lastObservedClockSec = currentTimeSec;
            }

            if (!double.IsNaN(_lastPressTimeSec) && currentTimeSec > _lastPressTimeSec + 1e-9)
                _tentativelySkippedAtLastTime.Clear();

            while (_recommendedPassedCursor < _plan.Hits.Count &&
                   _plan.Hits[_recommendedPassedCursor].PressTimeSec <= currentTimeSec + 1e-6)
            {
                RecommendedCoachStats.TotalEvents++;
                _recommendedPassedCursor++;
            }

            // Expire clearly missed hits whose match window has completely elapsed.
            double expireSec = MatchWindowMs / 1000.0;
            while (_scanCursor < _plan.Hits.Count &&
                   (_matchedHits[_scanCursor] || _plan.Hits[_scanCursor].PressTimeSec + expireSec < currentTimeSec))
            {
                if (!_matchedHits[_scanCursor])
                {
                    _matchedHits[_scanCursor] = true;
                    RealPlayerStats.MissedRecommendedCount++;
                }
                _scanCursor++;
            }
        }

        /// <summary>Records simulated auto-demo events strictly in SimulatedDemoStats.</summary>
        public void RecordSimulatedPress()
        {
            SimulatedDemoStats.TotalEvents++;
            SimulatedDemoStats.MatchedCount++;
            SimulatedDemoStats.HandMatchedCount++;
            SimulatedDemoStats.ExactKeyMatchedCount++;
        }

        /// <summary>
        /// Matches all physical keys pressed during the same Unity frame as a single unordered batch,
        /// preventing arbitrary 0..15 slot scan order from marking an earlier hit missed before its key is read.
        /// Returns feedback aligned 1-to-1 with pressedKeys indices.
        /// </summary>
        public IReadOnlyList<CoachMatchFeedback> RecordRealPlayerFramePresses(
            IReadOnlyList<VirtualKeyCode> pressedKeys,
            double pressTimeSec)
        {
            if (pressedKeys == null || pressedKeys.Count == 0)
                return Array.Empty<CoachMatchFeedback>();
            if (pressedKeys.Count == 1)
                return new[] { RecordRealPlayerPress(pressedKeys[0], pressTimeSec) };

            if (double.IsNaN(_lastPressTimeSec) || Math.Abs(pressTimeSec - _lastPressTimeSec) > 1e-9)
            {
                _tentativelySkippedAtLastTime.Clear();
                _lastPressTimeSec = pressTimeSec;
            }

            int nKeys = pressedKeys.Count;
            var results = new CoachMatchFeedback[nKeys];
            if (_plan == null || _plan.Hits.Count == 0)
            {
                for (int k = 0; k < nKeys; k++)
                {
                    RealPlayerStats.TotalEvents++;
                    RealPlayerStats.ExtraUnmatchedCount++;
                    results[k] = new CoachMatchFeedback { Matched = false, PlayerKey = pressedKeys[k] };
                }
                return results;
            }

            while (_scanCursor < _plan.Hits.Count && _matchedHits[_scanCursor])
                _scanCursor++;

            double windowSec = MatchWindowMs / 1000.0;
            int limit = ComputeSearchLimit(pressTimeSec, windowSec, nKeys + 4);

            var assignedHitForKey = new int[nKeys];
            for (int k = 0; k < nKeys; k++) assignedHitForKey[k] = -1;
            var claimedHits = new HashSet<int>();

            // Pass 1: Assign exact-key matches inside the window, strongly preferring already-due hits
            // over jumping ahead to future hits (e.g. 30 Hz repeated-key frames like P@1ms, E@17ms, P@49ms).
            var exactProposals = new List<(int KeyIdx, int HitIdx, double Score)>(nKeys);
            for (int k = 0; k < nKeys; k++)
            {
                var vk = pressedKeys[k];
                int bestExact = -1;
                double bestScore = double.PositiveInfinity;
                for (int i = _scanCursor; i < limit; i++)
                {
                    if (_matchedHits[i]) continue;
                    var h = _plan.Hits[i];
                    if (h.PhysicalKey != vk) continue;
                    double absErrSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                    if (absErrSec > windowSec) continue;
                    double score = ScoreBatchExactCandidate(i, pressTimeSec);
                    if (score < bestScore - 1e-6)
                    {
                        bestScore = score;
                        bestExact = i;
                    }
                }
                if (bestExact >= 0)
                    exactProposals.Add((k, bestExact, bestScore));
            }

            exactProposals.Sort((a, b) =>
            {
                int cmp = a.Score.CompareTo(b.Score);
                if (cmp != 0) return cmp;
                cmp = a.HitIdx.CompareTo(b.HitIdx);
                if (cmp != 0) return cmp;
                return a.KeyIdx.CompareTo(b.KeyIdx);
            });

            var claimedChordGroups = new HashSet<int>();
            foreach (var prop in exactProposals)
            {
                if (assignedHitForKey[prop.KeyIdx] >= 0) continue;
                int target = prop.HitIdx;
                if (!claimedHits.Add(target))
                {
                    // Find next unclaimed exact hit for duplicate key in same frame
                    var vk = pressedKeys[prop.KeyIdx];
                    int alt = -1;
                    double altScore = double.PositiveInfinity;
                    for (int i = _scanCursor; i < limit; i++)
                    {
                        if (_matchedHits[i] || claimedHits.Contains(i)) continue;
                        var h = _plan.Hits[i];
                        if (h.PhysicalKey != vk) continue;
                        double errSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                        if (errSec > windowSec) continue;
                        double score = ScoreBatchExactCandidate(i, pressTimeSec);
                        if (score < altScore - 1e-6)
                        {
                            altScore = score;
                            alt = i;
                        }
                    }
                    if (alt < 0) continue;
                    claimedHits.Add(alt);
                    target = alt;
                }
                assignedHitForKey[prop.KeyIdx] = target;
                claimedChordGroups.Add(_plan.Hits[target].ChordGroupId);
            }

            // Pass 2: Match any remaining (wrong-key) presses in this frame against remaining unclaimed hits
            // that are already due or very near pressTimeSec (or share a chord group claimed in Pass 1),
            // preventing an accidental extra key from stealing a future tile.
            for (int k = 0; k < nKeys; k++)
            {
                if (assignedHitForKey[k] >= 0) continue;
                var vk = pressedKeys[k];
                HandSide? playerHand = _layout?.FindSlotByPhysicalKey(vk)?.Hand;

                int bestIdx = -1;
                double bestScore = double.PositiveInfinity;
                for (int i = _scanCursor; i < limit; i++)
                {
                    if (_matchedHits[i] || claimedHits.Contains(i)) continue;
                    var h = _plan.Hits[i];
                    if (h.PressTimeSec > pressTimeSec + WrongKeyFutureToleranceSec &&
                        !claimedChordGroups.Contains(h.ChordGroupId))
                        continue;
                    double absErrSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                    if (absErrSec > windowSec) continue;

                    double handPenalty = (playerHand.HasValue && h.AssignedHand == playerHand.Value) ? 18.0 : 24.0;
                    double score = absErrSec * 1000.0 + handPenalty + (i - _scanCursor) * 2.0;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
                if (bestIdx >= 0)
                {
                    claimedHits.Add(bestIdx);
                    assignedHitForKey[k] = bestIdx;
                }
            }

            // Pass 3: Commit matched pairs in strict ascending planned hit index order so missed hits are only finalized
            // for slots genuinely left unmatched by the entire frame!
            var matchedOrder = new List<(int KeyIdx, int HitIdx)>(nKeys);
            for (int k = 0; k < nKeys; k++)
            {
                if (assignedHitForKey[k] >= 0)
                    matchedOrder.Add((k, assignedHitForKey[k]));
            }
            matchedOrder.Sort((a, b) => a.HitIdx.CompareTo(b.HitIdx));

            foreach (var pair in matchedOrder)
            {
                var vk = pressedKeys[pair.KeyIdx];
                HandSide? playerHand = _layout?.FindSlotByPhysicalKey(vk)?.Hand;
                RealPlayerStats.TotalEvents++;

                int skipped = 0;
                int targetCg = _plan.Hits[pair.HitIdx].ChordGroupId;
                for (int p = _scanCursor; p < pair.HitIdx; p++)
                {
                    if (!_matchedHits[p] && !claimedHits.Contains(p) && _plan.Hits[p].ChordGroupId != targetCg)
                    {
                        _matchedHits[p] = true;
                        skipped++;
                        RealPlayerStats.MissedRecommendedCount++;
                        _tentativelySkippedAtLastTime.Add(p);
                    }
                }
                results[pair.KeyIdx] = CommitMatch(pair.HitIdx, vk, playerHand, pressTimeSec, skipped);
            }

            for (int k = 0; k < nKeys; k++)
            {
                if (results[k] != null) continue;
                var vk = pressedKeys[k];
                HandSide? playerHand = _layout?.FindSlotByPhysicalKey(vk)?.Hand;
                RealPlayerStats.TotalEvents++;
                RealPlayerStats.ExtraUnmatchedCount++;
                results[k] = new CoachMatchFeedback { Matched = false, PlayerKey = vk, PlayerHand = playerHand };
            }

            return results;
        }

        /// <summary>Records a real physical player keypress and matches it 1-to-1 against the plan.</summary>
        public CoachMatchFeedback RecordRealPlayerPress(VirtualKeyCode pressedKey, double pressTimeSec)
        {
            RealPlayerStats.TotalEvents++;
            if (_plan == null || _plan.Hits.Count == 0)
            {
                RealPlayerStats.ExtraUnmatchedCount++;
                return new CoachMatchFeedback { Matched = false, PlayerKey = pressedKey };
            }

            var playerSlot = _layout?.FindSlotByPhysicalKey(pressedKey);
            HandSide? playerHand = playerSlot?.Hand;
            double windowSec = MatchWindowMs / 1000.0;

            bool sameTimestampAsPrev = !double.IsNaN(_lastPressTimeSec) && Math.Abs(pressTimeSec - _lastPressTimeSec) <= 1e-9;
            if (!sameTimestampAsPrev)
            {
                _tentativelySkippedAtLastTime.Clear();
                _lastPressTimeSec = pressTimeSec;
            }
            else if (_tentativelySkippedAtLastTime.Count > 0)
            {
                // Same-frame / identical-timestamp recovery: if an earlier hit was just tentatively skipped by another key
                // arriving first with the exact same timestamp (e.g. slot-order polling), recover it cleanly!
                int recoverListPos = -1;
                double bestRecoverErr = double.PositiveInfinity;
                for (int r = 0; r < _tentativelySkippedAtLastTime.Count; r++)
                {
                    int idx = _tentativelySkippedAtLastTime[r];
                    var h = _plan.Hits[idx];
                    if (h.PhysicalKey != pressedKey) continue;
                    double errSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                    if (errSec <= windowSec && errSec < bestRecoverErr - 1e-9)
                    {
                        bestRecoverErr = errSec;
                        recoverListPos = r;
                    }
                }
                if (recoverListPos >= 0)
                {
                    int recIdx = _tentativelySkippedAtLastTime[recoverListPos];
                    _tentativelySkippedAtLastTime.RemoveAt(recoverListPos);
                    if (RealPlayerStats.MissedRecommendedCount > 0)
                        RealPlayerStats.MissedRecommendedCount--;
                    return CommitMatch(recIdx, pressedKey, playerHand, pressTimeSec, skippedMissed: 0);
                }
            }

            // Advance past any already-matched entries
            while (_scanCursor < _plan.Hits.Count && _matchedHits[_scanCursor])
                _scanCursor++;
            if (_scanCursor >= _plan.Hits.Count)
            {
                RealPlayerStats.ExtraUnmatchedCount++;
                return new CoachMatchFeedback { Matched = false, PlayerKey = pressedKey, PlayerHand = playerHand };
            }

            // Unified lookahead alignment (handles unordered chords, repeated same-key hits across chords,
            // short-gap partial/full chord misses, and cross-frame sequential pseudo order cleanly):
            int firstChordGroup = _plan.Hits[_scanCursor].ChordGroupId;
            int handChordIdx = -1;
            if (_plan.Hits[_scanCursor].ChordSize > 1)
            {
                for (int i = _scanCursor; i < _plan.Hits.Count && _plan.Hits[i].ChordGroupId == firstChordGroup; i++)
                {
                    if (!_matchedHits[i] && playerHand.HasValue && _plan.Hits[i].AssignedHand == playerHand.Value)
                    {
                        handChordIdx = i;
                        break;
                    }
                }
            }

            int bestIdx = -1;
            double bestScore = double.PositiveInfinity;
            int limit = ComputeSearchLimit(pressTimeSec, windowSec, minHitsAhead: 1);

            bool hasFreshDueExact = false;
            bool usePrevBoundary = !double.IsNaN(_prevObservedClockSec) && pressTimeSec >= _prevObservedClockSec - 1e-9;
            for (int i = _scanCursor; i < limit; i++)
            {
                if (_matchedHits[i]) continue;
                var h = _plan.Hits[i];
                if (h.PhysicalKey == pressedKey &&
                    h.PressTimeSec <= pressTimeSec + DueToleranceSec &&
                    Math.Abs(pressTimeSec - h.PressTimeSec) <= windowSec)
                {
                    if (!usePrevBoundary || h.PressTimeSec > _prevObservedClockSec - 1e-9)
                    {
                        hasFreshDueExact = true;
                        break;
                    }
                }
            }

            for (int i = _scanCursor; i < limit; i++)
            {
                if (_matchedHits[i]) continue;
                var h = _plan.Hits[i];
                double absErrSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                if (absErrSec > windowSec) continue;

                bool isExactKey = h.PhysicalKey == pressedKey;
                // Unified wrong-key future guard (same 25 ms limit as multi-key frames):
                // prevents a stray wrong key in a separate frame from stealing a future tile.
                if (!isExactKey && h.PressTimeSec > pressTimeSec + WrongKeyFutureToleranceSec)
                    continue;

                int skippedGroups = 0;
                int lastSkippedGroupId = int.MinValue;
                for (int p = _scanCursor; p < i; p++)
                {
                    if (_matchedHits[p]) continue;
                    int cg = _plan.Hits[p].ChordGroupId;
                    if (cg != h.ChordGroupId && cg != lastSkippedGroupId)
                    {
                        skippedGroups++;
                        lastSkippedGroupId = cg;
                    }
                }

                double keyPenalty;
                if (isExactKey)
                    keyPenalty = 0.0;
                else if (playerHand.HasValue && h.AssignedHand == playerHand.Value)
                    keyPenalty = 18.0;
                else
                    keyPenalty = 24.0;

                bool isFutureHit = h.PressTimeSec > pressTimeSec + DueToleranceSec;
                double skipPenalty;
                if (isExactKey && !isFutureHit)
                    skipPenalty = Math.Min(skippedGroups * 2.0, 12.0);
                else if (isExactKey)
                    skipPenalty = Math.Min(skippedGroups * 14.0, 28.0);
                else
                    skipPenalty = skippedGroups * 14.0;

                double earlySkipPenalty = 0.0;
                if (skippedGroups > 0 && isFutureHit)
                {
                    double futureMs = (h.PressTimeSec - pressTimeSec) * 1000.0;
                    earlySkipPenalty = hasFreshDueExact ? (40.0 + futureMs) : futureMs;
                }

                double score = absErrSec * 1000.0 + keyPenalty + skipPenalty + earlySkipPenalty;

                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
            {
                RealPlayerStats.ExtraUnmatchedCount++;
                return new CoachMatchFeedback { Matched = false, PlayerKey = pressedKey, PlayerHand = playerHand };
            }

            // If a wrong-key press matched the current multi-key chord, prefer an unmatched member on the same hand.
            if (_plan.Hits[bestIdx].ChordGroupId == firstChordGroup &&
                _plan.Hits[bestIdx].PhysicalKey != pressedKey &&
                handChordIdx >= 0 && !_matchedHits[handChordIdx])
            {
                bestIdx = handChordIdx;
            }

            int skipped = 0;
            int targetCg = _plan.Hits[bestIdx].ChordGroupId;
            for (int p = _scanCursor; p < bestIdx; p++)
            {
                if (!_matchedHits[p] && _plan.Hits[p].ChordGroupId != targetCg)
                {
                    _matchedHits[p] = true;
                    skipped++;
                    RealPlayerStats.MissedRecommendedCount++;
                    _tentativelySkippedAtLastTime.Add(p);
                }
            }

            return CommitMatch(bestIdx, pressedKey, playerHand, pressTimeSec, skipped);
        }

        private int ComputeSearchLimit(double pressTimeSec, double windowSec, int minHitsAhead)
        {
            int end = Math.Min(_plan.Hits.Count, _scanCursor + Math.Max(1, Math.Max(RealignLookaheadHits, minHitsAhead)));
            double maxTimeSec = pressTimeSec + windowSec + 1e-9;
            while (end < _plan.Hits.Count && _plan.Hits[end].PressTimeSec <= maxTimeSec)
                end++;
            return end;
        }

        private double ScoreBatchExactCandidate(int hitIdx, double pressTimeSec)
        {
            var h = _plan.Hits[hitIdx];
            double absErrMs = Math.Abs(pressTimeSec - h.PressTimeSec) * 1000.0;

            int skippedDueGroups = 0;
            int lastGroupId = int.MinValue;
            for (int p = _scanCursor; p < hitIdx; p++)
            {
                if (_matchedHits[p]) continue;
                var prior = _plan.Hits[p];
                if (prior.PressTimeSec > pressTimeSec + DueToleranceSec) continue;
                if (prior.ChordGroupId != h.ChordGroupId && prior.ChordGroupId != lastGroupId)
                {
                    skippedDueGroups++;
                    lastGroupId = prior.ChordGroupId;
                }
            }

            double skipPenalty = Math.Min(skippedDueGroups * 2.0, 12.0);
            if (h.PressTimeSec > pressTimeSec + DueToleranceSec)
            {
                double futureMs = (h.PressTimeSec - pressTimeSec) * 1000.0;
                return absErrMs + skipPenalty + 40.0 + futureMs;
            }

            return absErrMs + skipPenalty;
        }

        private CoachMatchFeedback CommitMatch(int hitIdx, VirtualKeyCode pressedKey, HandSide? playerHand, double pressTimeSec, int skippedMissed)
        {
            _matchedHits[hitIdx] = true;
            var h = _plan.Hits[hitIdx];
            double offsetMs = (pressTimeSec - h.PressTimeSec) * 1000.0;
            bool exactKey = h.PhysicalKey == pressedKey;
            bool handMatch = playerHand.HasValue && playerHand.Value == h.AssignedHand;

            RealPlayerStats.MatchedCount++;
            if (exactKey) RealPlayerStats.ExactKeyMatchedCount++;
            if (handMatch) RealPlayerStats.HandMatchedCount++;
            RealPlayerStats.SumSignedTimingOffsetMs += offsetMs;
            RealPlayerStats.SumAbsTimingOffsetMs += Math.Abs(offsetMs);

            while (_scanCursor < _plan.Hits.Count && _matchedHits[_scanCursor])
                _scanCursor++;

            return new CoachMatchFeedback
            {
                Matched = true,
                MatchedActionIndex = h.ActionIndex,
                MatchedTileIndex = h.TileIndex,
                PlayerKey = pressedKey,
                ExpectedKey = h.PhysicalKey,
                PlayerHand = playerHand,
                ExpectedHand = h.AssignedHand,
                TimingOffsetMs = offsetMs,
                HandMatched = handMatch,
                ExactKeyMatched = exactKey,
                SkippedMissedCount = skippedMissed
            };
        }
    }
}
