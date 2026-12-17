using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using Xunit;

namespace AdofaiSimHand.Tests
{
    public class RulePrecedenceAndPatternTests
    {
        private static ChartTimeline MakeChartFromMs(params double[] timesMs)
        {
            var tiles = new List<TileEvent>(timesMs.Length);
            for (int i = 0; i < timesMs.Length; i++)
            {
                tiles.Add(new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = timesMs[i] / 1000.0,
                    TileBpm = 200.0,
                    BeatNumber = i * 0.5
                });
            }
            return new ChartTimeline
            {
                ChartName = "Synthetic",
                BaseBpm = 200.0,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200.0)
            };
        }

        [Fact]
        public void RepeatingPseudos_0_20_170_190_340_360ms_DefaultAlternatesHands_LL_RR_LL()
        {
            // Benchmark from review: 3 pseudo pairs with 20ms internal gap and 150ms inter-pair gap.
            // Pattern protection MUST run before IdleReset so default outputs LL -> RR -> LL!
            var chart = MakeChartFromMs(0, 20, 170, 190, 340, 360);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                FixedIdleResetMs = 0.0, // auto
                EnablePatternDetection = true,
                RepeatPatternPolicy = RepeatPatternHandPolicy.AlternateHands
            };

            var planner = new Human16KPlanner();
            var plan = planner.Plan(chart, layout, settings);

            Assert.True(plan.CanAutoExecute);
            Assert.Equal(6, plan.Hits.Count);
            var hands = plan.Hits.Select(h => h.AssignedHand).ToArray();
            Assert.Equal(
                new[] { HandSide.Left, HandSide.Left, HandSide.Right, HandSide.Right, HandSide.Left, HandSide.Left },
                hands);

            // Also verify mirrored Inwards 2-note comfort keys: Left = 2->E, Right = '='->P!
            Assert.Equal(VirtualKeyCode.Alpha2, plan.Hits[0].PhysicalKey);
            Assert.Equal(VirtualKeyCode.E, plan.Hits[1].PhysicalKey);
            Assert.Equal(VirtualKeyCode.Equals, plan.Hits[2].PhysicalKey);
            Assert.Equal(VirtualKeyCode.P, plan.Hits[3].PhysicalKey);
        }

        [Fact]
        public void RepeatingPseudos_ResetToStartHandPolicy_Outputs_LL_LL_LL()
        {
            var chart = MakeChartFromMs(0, 20, 170, 190, 340, 360);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                EnablePatternDetection = true,
                RepeatPatternPolicy = RepeatPatternHandPolicy.ResetToStartHand
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.All(plan.Hits, h => Assert.Equal(HandSide.Left, h.AssignedHand));
        }

        [Fact]
        public void TruePauseAfterRepeatingPseudos_ResetsToStartingHand()
        {
            // 2 pairs (LL -> RR), then true 450ms pause at 640ms -> must reset back to StartingHand (Left)!
            // Wait: with 3 pairs (0,20, 170,190, 340,360 -> LL, RR, LL), let's make 4 pairs (LL, RR, LL, RR) then true pause -> Left!
            var chart = MakeChartFromMs(0, 20, 170, 190, 340, 360, 510, 530, 1000);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                EnablePatternDetection = true,
                RepeatPatternPolicy = RepeatPatternHandPolicy.AlternateHands
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            // Pair 4 ended on Right (510, 530); wait next normal alternation would also be Left, so test Right start instead!
            settings.StartingHand = HandSide.Right;
            var planR = new Human16KPlanner().Plan(chart, layout, settings);
            // Pairs: RR, LL, RR, LL (ended on Left at 530), then 470ms true pause at 1000ms -> resets to Right!
            Assert.Equal(HandSide.Left, planR.Hits[7].AssignedHand);
            Assert.Equal(HandSide.Right, planR.Hits[8].AssignedHand);
            Assert.Contains("IdleReset", planR.Hits[8].SelectionReason);
        }

        [Fact]
        public void Gap75ms_Cbpm800_DefaultSingleThresholdMerges_ExplicitNeverRoll1000Splits()
        {
            var chart = MakeChartFromMs(0, 75);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // Default: MaxIndexBpm=700, NeverRollBpm=0 (off) -> 800 CBPM > 700 => merges on Left!
            var defaultSettings = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0 };
            var planMerged = planner.Plan(chart, layout, defaultSettings);
            Assert.Equal(new[] { HandSide.Left, HandSide.Left }, planMerged.Hits.Select(h => h.AssignedHand).ToArray());

            // Explicit NeverRollBpm=1000 outranks MaxIndexBpm=700 -> 800 <= 1000 => splits to Left -> Right!
            var gatedSettings = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, NeverRollBpm = 1000.0 };
            var planSplit = planner.Plan(chart, layout, gatedSettings);
            Assert.Equal(new[] { HandSide.Left, HandSide.Right }, planSplit.Hits.Select(h => h.AssignedHand).ToArray());
            Assert.Contains(planSplit.ConfigIssues, i => i.Code == "WARN_NEVER_ROLL_OVERRIDES_MAX_INDEX");
        }

        [Fact]
        public void ContradictoryRollGates_FlaggedByValidateConfig()
        {
            var settings = new PlannerSettings
            {
                NeverRollBpm = 1000.0,
                AlwaysRollBpm = 800.0
            };
            var issues = settings.ValidateConfig();
            Assert.Contains(issues, i => i.IsError && i.Code == "CONFLICT_ROLL_GATES");
        }

        [Fact]
        public void SteadySlowBeats_500msAnd1263ms_AlternateHandsInsteadOfSingleTapping()
        {
            // Real-world regression: CBPM 47.5 (1263ms per tile) & BPM 120 (500ms per tile) must alternate R->L->R->L,
            // never resetting to StartingHand on every steady beat (P P P P)!
            var slowChart = MakeChartFromMs(0, 1263, 2526, 3789, 5052, 6315);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings { StartingHand = HandSide.Right, MaxIndexBpm = 700.0 };

            var plan = new Human16KPlanner().Plan(slowChart, layout, settings);
            Assert.Equal(
                new[] { HandSide.Right, HandSide.Left, HandSide.Right, HandSide.Left, HandSide.Right, HandSide.Left },
                plan.Hits.Select(h => h.AssignedHand).ToArray());
        }

        [Fact]
        public void BurstSplit_RightStart16HitsPlusTwoSingles_AlternatesRelativelyToFinalSplitChunk()
        {
            // Regression for review #02: Right start, 0..300ms (16 hits @ 20ms, 200 BPM) + 410ms + 520ms -> Right 8, Left 8, Right 1, Left 1.
            var times = Enumerable.Range(0, 16).Select(i => i * 20.0).Concat(new[] { 410.0, 520.0 }).ToArray();
            var tiles = times.Select((t, i) => new TileEvent
            {
                TileIndex = i + 1,
                HitTime1xSec = t / 1000.0,
                TileBpm = 200.0,
                BeatNumber = t * 200.0 / 60000.0
            }).ToArray();
            var chart = new ChartTimeline
            {
                ChartName = "BurstParity",
                BaseBpm = 200.0,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200.0)
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.Equal(18, plan.Hits.Count);
            for (int i = 0; i < 8; i++) Assert.Equal(HandSide.Right, plan.Hits[i].AssignedHand);
            for (int i = 8; i < 16; i++) Assert.Equal(HandSide.Left, plan.Hits[i].AssignedHand);
            Assert.Equal(HandSide.Right, plan.Hits[16].AssignedHand);
            Assert.Equal(HandSide.Left, plan.Hits[17].AssignedHand);
            Assert.Contains("Alternate", plan.Hits[16].SelectionReason);
        }

        [Fact]
        public void LongUniformSlowStream_6000Notes_AlternatesCleanlyInLinearTime()
        {
            // Regression for O(N^2) DetectProtectedRepeatGaps on >400ms uniform streams
            const int n = 6000;
            var tiles = new TileEvent[n];
            for (int i = 0; i < n; i++)
            {
                tiles[i] = new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = i * 0.500,
                    TileBpm = 120.0,
                    BeatNumber = i * 1.0
                };
            }
            var chart = new ChartTimeline { ChartName = "LongSlow", BaseBpm = 120.0, Tiles = tiles, ChartFingerprint = "LS6K" };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings { StartingHand = HandSide.Left, EnablePatternDetection = true });

            Assert.True(plan.CanAutoExecute);
            Assert.Equal(n, plan.Hits.Count);
            for (int i = 1; i < 20; i++)
                Assert.NotEqual(plan.Hits[i - 1].AssignedHand, plan.Hits[i].AssignedHand);
        }

        [Fact]
        public void TwoThousandNoteAccentedBurst_3000Bpm_UsesCompactBurstSplitReasonWithoutAllocationExplosion()
        {
            // Regression for O(N^2) BurstSplit("1+1+1+...") string allocation explosion on long accented bursts.
            const int n = 2000;
            var tiles = new TileEvent[n];
            for (int i = 0; i < n; i++)
            {
                tiles[i] = new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = i * 0.020, // 3000 BPM = 20ms/hit
                    TileBpm = 3000.0,
                    BeatNumber = i * 1.0 // every hit is an integer beat accent
                };
            }
            var chart = new ChartTimeline
            {
                ChartName = "AccentedBurst2000",
                BaseBpm = 3000.0,
                Tiles = tiles,
                ChartFingerprint = "AB2000"
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                EnableBeatAccentSplitting = true
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);

            Assert.True(plan.CanAutoExecute);
            Assert.Equal(n, plan.Hits.Count);
            long totalReasonChars = plan.Hits.Sum(h => (long)h.SelectionReason.Length);
            Assert.True(totalReasonChars < 200_000, $"Expected compact SelectionReason total length < 200000, got {totalReasonChars}");
            Assert.All(plan.Hits, h =>
            {
                Assert.Contains("BurstSplit(2000segs,x1)", h.SelectionReason);
                Assert.True(h.SelectionReason.Length < 120);
            });

            // Verify >8 unequal segments uses compact min..max summary
            var varTiles = new TileEvent[21];
            for (int i = 0; i < varTiles.Length; i++)
            {
                bool isAccent = (i % 2 == 0) && (i <= 18);
                varTiles[i] = new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = i * 0.020,
                    TileBpm = 3000.0,
                    BeatNumber = isAccent ? (i / 2) : (i / 2) + 0.37
                };
            }
            var varChart = new ChartTimeline
            {
                ChartName = "VarBurst21",
                BaseBpm = 3000.0,
                Tiles = varTiles,
                ChartFingerprint = "VB21"
            };
            var varPlan = new Human16KPlanner().Plan(varChart, layout, settings);
            Assert.True(varPlan.CanAutoExecute);
            Assert.All(varPlan.Hits, h => Assert.Contains("BurstSplit(10segs,2..3)", h.SelectionReason));

            // Verify <=8 segments preserves readable explicit BurstSplit(8+8) format
            var smallTiles = Enumerable.Range(0, 16).Select(i => new TileEvent
            {
                TileIndex = i + 1,
                HitTime1xSec = i * 0.020,
                TileBpm = 300.0,
                BeatNumber = i * 0.25 + 0.13
            }).ToArray();
            var smallChart = new ChartTimeline
            {
                ChartName = "SmallBurst16",
                BaseBpm = 300.0,
                Tiles = smallTiles,
                ChartFingerprint = "SB16"
            };
            var smallPlan = new Human16KPlanner().Plan(smallChart, layout, settings);
            Assert.True(smallPlan.CanAutoExecute);
            Assert.All(smallPlan.Hits, h => Assert.Contains("BurstSplit(8+8)", h.SelectionReason));
        }
    }
}
