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
            _scanCursor = 0;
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
            if (_plan == null) return;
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

        /// <summary>Records a real physical player keypress and matches it 1-to-1 against the plan.</summary>
        public CoachMatchFeedback RecordRealPlayerPress(VirtualKeyCode pressedKey, double pressTimeSec)
        {
            RealPlayerStats.TotalEvents++;
            if (_plan == null || _plan.Hits.Count == 0 || _scanCursor >= _plan.Hits.Count)
            {
                RealPlayerStats.ExtraUnmatchedCount++;
                return new CoachMatchFeedback { Matched = false, PlayerKey = pressedKey };
            }

            var playerSlot = _layout?.FindSlotByPhysicalKey(pressedKey);
            HandSide? playerHand = playerSlot?.Hand;
            double windowSec = MatchWindowMs / 1000.0;

            // Advance past any already-matched entries
            while (_scanCursor < _plan.Hits.Count && _matchedHits[_scanCursor])
                _scanCursor++;
            if (_scanCursor >= _plan.Hits.Count)
            {
                RealPlayerStats.ExtraUnmatchedCount++;
                return new CoachMatchFeedback { Matched = false, PlayerKey = pressedKey, PlayerHand = playerHand };
            }

            // Check if the current cursor belongs to a concurrent chord group (ChordSize > 1).
            // Within the same ChordGroupId, allow UNORDERED key-set matching ONLY when the pressed key
            // is an EXACT remaining member of that chord; otherwise fall through to lookahead scoring so
            // missing one chord member cannot swallow the next tile's exact on-time press!
            int firstChordGroup = _plan.Hits[_scanCursor].ChordGroupId;
            double firstGroupTime = _plan.Hits[_scanCursor].PressTimeSec;
            int handChordIdx = -1;
            if (Math.Abs(pressTimeSec - firstGroupTime) <= windowSec && _plan.Hits[_scanCursor].ChordSize > 1)
            {
                int exactChordIdx = -1;
                for (int i = _scanCursor; i < _plan.Hits.Count && _plan.Hits[i].ChordGroupId == firstChordGroup; i++)
                {
                    if (_matchedHits[i]) continue;
                    var h = _plan.Hits[i];
                    if (h.PhysicalKey == pressedKey && exactChordIdx < 0) exactChordIdx = i;
                    if (playerHand.HasValue && h.AssignedHand == playerHand.Value && handChordIdx < 0) handChordIdx = i;
                }

                if (exactChordIdx >= 0)
                {
                    return CommitMatch(exactChordIdx, pressedKey, playerHand, pressTimeSec, skippedMissed: 0);
                }
            }

            // Otherwise search strictly forward within lookahead for best alignment:
            // - Count distinct skipped ChordGroupIds (so missing a 2-key chord isn't double-penalized vs a single tap);
            // - Prefer exact-key hits aligned with pressTimeSec over stale wrong-key slots in an earlier group;
            // - Penalize jumping ahead to a future hit whose target time is still ahead of pressTimeSec so reversed
            //   sequential pseudos (e.g. 10-20ms apart) still preserve chronological order!
            int bestIdx = -1;
            double bestScore = double.PositiveInfinity;
            int limit = Math.Min(_plan.Hits.Count, _scanCursor + Math.Max(1, RealignLookaheadHits));

            for (int i = _scanCursor; i < limit; i++)
            {
                if (_matchedHits[i]) continue;
                var h = _plan.Hits[i];
                double absErrSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                if (absErrSec > windowSec) continue;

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
                if (h.PhysicalKey == pressedKey)
                    keyPenalty = 0.0;
                else if (playerHand.HasValue && h.AssignedHand == playerHand.Value)
                    keyPenalty = 18.0;
                else
                    keyPenalty = 24.0;

                double earlySkipPenalty = (skippedGroups > 0 && pressTimeSec < h.PressTimeSec - 0.002)
                    ? (h.PressTimeSec - pressTimeSec) * 1000.0
                    : 0.0;

                double score = absErrSec * 1000.0 + keyPenalty + skippedGroups * 14.0 + earlySkipPenalty;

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

            if (_plan.Hits[bestIdx].ChordGroupId == firstChordGroup && handChordIdx >= 0 && !_matchedHits[handChordIdx])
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
                }
            }

            return CommitMatch(bestIdx, pressedKey, playerHand, pressTimeSec, skipped);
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
