using System;
using System.Collections.Generic;

namespace AdofaiSimHand.Core.Chart
{
    /// <summary>
    /// Expands raw ADOFAI tiles into 0, 1, or N chronological input actions using the effective game settings
    /// (HoldBehavior, AllowEndTapStrategy, MultitapTileBehavior).
    /// </summary>
    public static class TileToActionExpander
    {
        private sealed class RawAction
        {
            public int TileIndex;
            public ExpandedActionKind Kind;
            public double Time1xSec;
            public bool IsMandatoryHold;
            public double HoldEnd1xSec;
            public double TileBpm;
            public double BeatNumber;
            public int ChordGroupId;
            public int ChordSize;
            public int ChordMemberIndex;
        }

        public static ExpandedActionStream Expand(ChartTimeline chart, EffectiveGameRules rules)
        {
            if (chart == null) throw new ArgumentNullException(nameof(chart));
            rules = rules ?? new EffectiveGameRules();

            var tiles = chart.Tiles ?? Array.Empty<TileEvent>();
            var rawActions = new List<RawAction>(tiles.Count * 2);
            var unsupported = new List<UnsupportedSegment>();

            int nextChordGroupId = 0;
            UnsupportedSegment activeFreeRoam = null;

            // Tiles whose hit is already consumed automatically by releasing a preceding mandatory hold
            // (verified in ADOFAI scrPlayer.UpdateHoldBehavior & scrPlanet.SwitchChosen IL:
            // releasing hold calls Hit() -> tapsOnThisFloor++, consuming the whole tile when effective tapCount <= 1,
            // including MultiTapBehaviorMode.HitOnce, or crediting 1 tap when Normal multitap requires >= 2 taps).
            var consumedByHoldRelease = new HashSet<int>();
            var holdReleaseTapCredits = new Dictionary<int, int>();

            for (int i = 0; i < tiles.Count; i++)
            {
                var tile = tiles[i];

                if (tile.IsFreeRoam)
                {
                    if (activeFreeRoam == null)
                    {
                        activeFreeRoam = new UnsupportedSegment
                        {
                            Kind = UnsupportedSegmentKind.FreeRoam,
                            StartTileIndex = tile.TileIndex,
                            EndTileIndex = tile.TileIndex,
                            StartTime1xSec = tile.HitTime1xSec,
                            EndTime1xSec = tile.HitTime1xSec,
                            Reason = "自由拍段落（FreeRoam）当前不自动排指，请手动操作，出段后自动重新对齐。"
                        };
                    }
                    else
                    {
                        activeFreeRoam = new UnsupportedSegment
                        {
                            Kind = UnsupportedSegmentKind.FreeRoam,
                            StartTileIndex = activeFreeRoam.StartTileIndex,
                            EndTileIndex = tile.TileIndex,
                            StartTime1xSec = activeFreeRoam.StartTime1xSec,
                            EndTime1xSec = tile.HitTime1xSec,
                            Reason = activeFreeRoam.Reason
                        };
                    }
                    continue;
                }

                if (activeFreeRoam != null)
                {
                    unsupported.Add(activeFreeRoam);
                    activeFreeRoam = null;
                }

                if (tile.IsMidspin || tile.IsAutoPlay)
                    continue;

                if (consumedByHoldRelease.Contains(tile.TileIndex))
                    continue;

                // Determine concurrent tap count from BOTH Persistence.multiTapTileBehavior AND scrFloor.tapsNeeded.
                int tapCount = (rules.MultiTapBehavior == MultiTapBehaviorMode.Normal && tile.TapsNeeded > 1)
                    ? tile.TapsNeeded
                    : 1;
                if (holdReleaseTapCredits.TryGetValue(tile.TileIndex, out int holdCredit))
                {
                    tapCount -= holdCredit;
                    if (tapCount <= 0) continue;
                }

                if (tile.IsHold && tile.HoldEndTime1xSec > tile.HitTime1xSec + 1e-6)
                {
                    bool useEndTap = rules.HoldBehavior == HoldBehaviorMode.NoHoldNeeded
                                     || (rules.HoldBehavior == HoldBehaviorMode.CanHitEnd
                                         && rules.CanHitEndStrategy == AllowEndTapStrategy.TapAtEnd);

                    if (!useEndTap)
                    {
                        // Normal hold OR CanHitEnd(ReleaseAtEnd): press at start, mandatory release at end; NO duplicate end tap.
                        int cg = nextChordGroupId++;
                        for (int m = 0; m < tapCount; m++)
                        {
                            rawActions.Add(new RawAction
                            {
                                TileIndex = tile.TileIndex,
                                Kind = tapCount > 1 ? ExpandedActionKind.MultiTapMember : ExpandedActionKind.HoldStart,
                                Time1xSec = tile.HitTime1xSec,
                                IsMandatoryHold = true,
                                HoldEnd1xSec = tile.HoldEndTime1xSec,
                                TileBpm = tile.TileBpm,
                                BeatNumber = tile.BeatNumber,
                                ChordGroupId = cg,
                                ChordSize = tapCount,
                                ChordMemberIndex = m
                            });
                        }

                        // Find next non-midspin tile: if it lands at the hold endpoint and is NOT itself a hold,
                        // releasing this hold automatically calls Hit() -> SwitchChosen (tapsOnThisFloor++) in ADOFAI.
                        // Under MultiTapBehaviorMode.HitOnce, even TapsNeeded > 1 only needs 1 hit, so release consumes it completely!
                        for (int j = i + 1; j < tiles.Count; j++)
                        {
                            var nxt = tiles[j];
                            if (nxt.IsMidspin) continue;
                            if (!nxt.IsAutoPlay && !nxt.IsFreeRoam && !nxt.IsHold &&
                                Math.Abs(nxt.HitTime1xSec - tile.HoldEndTime1xSec) <= rules.HoldEndDedupToleranceSec)
                            {
                                int nxtEffectiveTaps = (rules.MultiTapBehavior == MultiTapBehaviorMode.Normal && nxt.TapsNeeded > 1)
                                    ? nxt.TapsNeeded
                                    : 1;
                                if (nxtEffectiveTaps <= 1)
                                    consumedByHoldRelease.Add(nxt.TileIndex);
                                else
                                    holdReleaseTapCredits[nxt.TileIndex] = 1;
                            }
                            break;
                        }
                    }
                    else
                    {
                        // Verified from scrController.SetupImportantVariables IL:
                        // requireHolding = ((int)Persistence.holdBehavior < 2) -> TRUE for CanHitEnd, FALSE for NoHoldNeeded!
                        // Thus CanHitEnd(TapAtEnd) MUST keep the start key held slightly past the end tap so CheckPreHoldFail/UpdateHoldBehavior never kills the player.
                        bool requiresHolding = rules.HoldBehavior == HoldBehaviorMode.CanHitEnd;
                        double startHoldEnd1x = requiresHolding ? tile.HoldEndTime1xSec + 0.020 : tile.HitTime1xSec;

                        int cgStart = nextChordGroupId++;
                        for (int m = 0; m < tapCount; m++)
                        {
                            rawActions.Add(new RawAction
                            {
                                TileIndex = tile.TileIndex,
                                Kind = tapCount > 1 ? ExpandedActionKind.MultiTapMember : (requiresHolding ? ExpandedActionKind.HoldStart : ExpandedActionKind.Tap),
                                Time1xSec = tile.HitTime1xSec,
                                IsMandatoryHold = requiresHolding,
                                HoldEnd1xSec = startHoldEnd1x,
                                TileBpm = tile.TileBpm,
                                BeatNumber = tile.BeatNumber,
                                ChordGroupId = cgStart,
                                ChordSize = tapCount,
                                ChordMemberIndex = m
                            });
                        }

                        // Check if a subsequent regular tile already triggers at the hold endpoint -> keep only once! (local O(1) scan)
                        bool coveredBySubsequentTile = false;
                        for (int j = i + 1; j < tiles.Count; j++)
                        {
                            var nxt = tiles[j];
                            if (nxt.HitTime1xSec > tile.HoldEndTime1xSec + rules.HoldEndDedupToleranceSec)
                                break;
                            if (!nxt.IsMidspin && !nxt.IsAutoPlay && !nxt.IsFreeRoam &&
                                Math.Abs(nxt.HitTime1xSec - tile.HoldEndTime1xSec) <= rules.HoldEndDedupToleranceSec)
                            {
                                coveredBySubsequentTile = true;
                                break;
                            }
                        }

                        if (!coveredBySubsequentTile)
                        {
                            int cgEnd = nextChordGroupId++;
                            rawActions.Add(new RawAction
                            {
                                TileIndex = tile.TileIndex,
                                Kind = ExpandedActionKind.HoldEndTap,
                                Time1xSec = tile.HoldEndTime1xSec,
                                IsMandatoryHold = false,
                                HoldEnd1xSec = tile.HoldEndTime1xSec,
                                TileBpm = tile.TileBpm,
                                BeatNumber = tile.BeatNumber + (tile.HoldEndTime1xSec - tile.HitTime1xSec) * tile.TileBpm / 60.0,
                                ChordGroupId = cgEnd,
                                ChordSize = 1,
                                ChordMemberIndex = 0
                            });
                        }
                    }
                }
                else
                {
                    int cg = nextChordGroupId++;
                    for (int m = 0; m < tapCount; m++)
                    {
                        rawActions.Add(new RawAction
                        {
                            TileIndex = tile.TileIndex,
                            Kind = tapCount > 1 ? ExpandedActionKind.MultiTapMember : ExpandedActionKind.Tap,
                            Time1xSec = tile.HitTime1xSec,
                            IsMandatoryHold = false,
                            HoldEnd1xSec = tile.HitTime1xSec,
                            TileBpm = tile.TileBpm,
                            BeatNumber = tile.BeatNumber,
                            ChordGroupId = cg,
                            ChordSize = tapCount,
                            ChordMemberIndex = m
                        });
                    }
                }
            }

            if (activeFreeRoam != null)
                unsupported.Add(activeFreeRoam);

            // Sort chronologically by Time1xSec, then TileIndex, then ChordGroupId, then ChordMemberIndex.
            rawActions.Sort((a, b) =>
            {
                int cmp = a.Time1xSec.CompareTo(b.Time1xSec);
                if (cmp != 0) return cmp;
                cmp = a.TileIndex.CompareTo(b.TileIndex);
                if (cmp != 0) return cmp;
                cmp = a.ChordGroupId.CompareTo(b.ChordGroupId);
                if (cmp != 0) return cmp;
                return a.ChordMemberIndex.CompareTo(b.ChordMemberIndex);
            });

            // Compute group-level gaps (members of the same ChordGroup share the exact same prev/next group gaps).
            var groupTimes = new List<(int ChordGroupId, double TimeSec)>();
            var groupIndexById = new Dictionary<int, int>();
            for (int i = 0; i < rawActions.Count; i++)
            {
                int cg = rawActions[i].ChordGroupId;
                if (!groupIndexById.ContainsKey(cg))
                {
                    groupIndexById[cg] = groupTimes.Count;
                    groupTimes.Add((cg, rawActions[i].Time1xSec));
                }
            }

            var finalActions = new List<ExpandedInputAction>(rawActions.Count);
            for (int i = 0; i < rawActions.Count; i++)
            {
                var r = rawActions[i];
                int gi = groupIndexById[r.ChordGroupId];
                double prevGap = gi > 0 ? Math.Max(0.0, groupTimes[gi].TimeSec - groupTimes[gi - 1].TimeSec) : double.NaN;
                double nextGap = gi + 1 < groupTimes.Count ? Math.Max(0.0, groupTimes[gi + 1].TimeSec - groupTimes[gi].TimeSec) : double.NaN;
                double beatFrac = Math.Abs(r.BeatNumber - Math.Round(r.BeatNumber));
                bool isAccent = beatFrac < 0.03;

                finalActions.Add(new ExpandedInputAction
                {
                    ActionIndex = i,
                    TileIndex = r.TileIndex,
                    ChordGroupId = r.ChordGroupId,
                    ChordSize = r.ChordSize,
                    ChordMemberIndex = r.ChordMemberIndex,
                    Kind = r.Kind,
                    TargetTime1xSec = r.Time1xSec,
                    IsMandatoryHold = r.IsMandatoryHold,
                    MandatoryHoldEnd1xSec = r.HoldEnd1xSec,
                    TileBpm = r.TileBpm,
                    BeatNumber = r.BeatNumber,
                    IsBeatAccent = isAccent,
                    GapFromPrevGroup1xSec = prevGap,
                    GapToNextGroup1xSec = nextGap
                });
            }

            return new ExpandedActionStream
            {
                SourceChart = chart,
                Rules = rules,
                Actions = finalActions,
                UnsupportedSegments = unsupported
            };
        }
    }
}
