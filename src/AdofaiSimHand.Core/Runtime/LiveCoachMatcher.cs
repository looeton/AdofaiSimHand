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
            // Within the same ChordGroupId, allow UNORDERED key-set matching!
            int firstChordGroup = _plan.Hits[_scanCursor].ChordGroupId;
            double firstGroupTime = _plan.Hits[_scanCursor].PressTimeSec;
            if (Math.Abs(pressTimeSec - firstGroupTime) <= windowSec)
            {
                int exactChordIdx = -1;
                int handChordIdx = -1;
                int anyChordIdx = -1;
                for (int i = _scanCursor; i < _plan.Hits.Count && _plan.Hits[i].ChordGroupId == firstChordGroup; i++)
                {
                    if (_matchedHits[i]) continue;
                    var h = _plan.Hits[i];
                    if (anyChordIdx < 0) anyChordIdx = i;
                    if (h.PhysicalKey == pressedKey && exactChordIdx < 0) exactChordIdx = i;
                    if (playerHand.HasValue && h.AssignedHand == playerHand.Value && handChordIdx < 0) handChordIdx = i;
                }

                // If the group is a multi-key chord, prefer exact key match inside that chord regardless of L/R arrival order!
                if (_plan.Hits[_scanCursor].ChordSize > 1 && anyChordIdx >= 0)
                {
                    int chosen = exactChordIdx >= 0 ? exactChordIdx : (handChordIdx >= 0 ? handChordIdx : anyChordIdx);
                    return CommitMatch(chosen, pressedKey, playerHand, pressTimeSec, skippedMissed: 0);
                }
            }

            // Otherwise search strictly forward within lookahead for best temporal alignment
            // (sequential pseudos keep chronological order unless the player clearly missed the earlier hit).
            int bestIdx = -1;
            double bestScore = double.PositiveInfinity;
            int limit = Math.Min(_plan.Hits.Count, _scanCursor + Math.Max(1, RealignLookaheadHits));

            for (int i = _scanCursor; i < limit; i++)
            {
                if (_matchedHits[i]) continue;
                var h = _plan.Hits[i];
                double absErrSec = Math.Abs(pressTimeSec - h.PressTimeSec);
                if (absErrSec > windowSec) continue;

                // Preserve chronological order for closely spaced pseudos: skipping an unmatched earlier hit
                // incurs a strong chronological penalty unless the press is clearly much closer to the later hit.
                int skippedPrior = 0;
                for (int p = _scanCursor; p < i; p++)
                    if (!_matchedHits[p] && _plan.Hits[p].ChordGroupId != h.ChordGroupId) skippedPrior++;

                double score = absErrSec * 1000.0 + skippedPrior * 45.0;
                if (skippedPrior > 0 && h.PhysicalKey == pressedKey && pressTimeSec >= h.PressTimeSec - 0.035)
                {
                    // Realignment bonus when player clearly skipped an earlier hit and landed cleanly on the next expected key
                    score -= 35.0;
                }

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
