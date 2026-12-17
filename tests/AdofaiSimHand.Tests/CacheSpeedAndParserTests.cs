using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Export;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using Xunit;

namespace AdofaiSimHand.Tests
{
    public class CacheSpeedAndParserTests
    {
        private static ChartTimeline MakeSampleChart()
        {
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.00, TileBpm = 200, BeatNumber = 0.0 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.05, TileBpm = 200, BeatNumber = 0.16 },
                new TileEvent { TileIndex = 3, HitTime1xSec = 0.25, TileBpm = 200, BeatNumber = 0.83, TapsNeeded = 2 },
                new TileEvent { TileIndex = 4, HitTime1xSec = 0.45, TileBpm = 200, BeatNumber = 1.50 },
                new TileEvent { TileIndex = 5, HitTime1xSec = 0.50, TileBpm = 200, BeatNumber = 1.66 },
            };
            return new ChartTimeline
            {
                ChartName = "CacheTest",
                BaseBpm = 200,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200)
            };
        }

        [Fact]
        public void SettingsChanges_ProduceDistinctCacheKeysAndUpdatedPlans()
        {
            var chart = MakeSampleChart();
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            var sLeft = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0 };
            var planLeft = planner.Plan(chart, layout, sLeft, new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.Normal });

            // 1) Switch starting hand Left -> Right
            var sRight = new PlannerSettings { StartingHand = HandSide.Right, MaxIndexBpm = 700.0 };
            var planRight = planner.Plan(chart, layout, sRight, new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.Normal });
            Assert.NotEqual(planLeft.CacheKey, planRight.CacheKey);
            Assert.Equal(HandSide.Left, planLeft.Hits[0].AssignedHand);
            Assert.Equal(HandSide.Right, planRight.Hits[0].AssignedHand);

            // 2) Add TileOverrideRule
            var sOv = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 4, EndTileIndex = 5, ForceHand = HandSide.Right }
                }
            };
            var planOv = planner.Plan(chart, layout, sOv, new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.Normal });
            Assert.NotEqual(planLeft.CacheKey, planOv.CacheKey);
            Assert.Equal(HandSide.Right, planOv.Hits.First(h => h.TileIndex == 4).AssignedHand);

            // 3) Switch MultiTapBehavior Normal -> HitOnce
            var planHitOnce = planner.Plan(chart, layout, sLeft, new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.HitOnce });
            Assert.NotEqual(planLeft.CacheKey, planHitOnce.CacheKey);
            Assert.Equal(planLeft.Hits.Count - 1, planHitOnce.Hits.Count);
        }

        [Fact]
        public void LockOriginal1x_PreservesExactHandsAndKeysAtHalfSpeed_WhileReplanForCurrentSpeedRegroups()
        {
            // 50ms gap at 1.0x -> rolls on same hand (< 85.7ms); at 0.5x real gap is 100ms (> 85.7ms)!
            var chart = MakeSampleChart();
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            var s1x = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, SpeedMode = SpeedPlanningMode.LockOriginal1x, PlaybackSpeed = 1.0 };
            var sHalfLock = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, SpeedMode = SpeedPlanningMode.LockOriginal1x, PlaybackSpeed = 0.5 };
            var sHalfReplan = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, SpeedMode = SpeedPlanningMode.ReplanForCurrentSpeed, PlaybackSpeed = 0.5 };

            var p1x = planner.Plan(chart, layout, s1x);
            var pHalfLock = planner.Plan(chart, layout, sHalfLock);
            var pHalfReplan = planner.Plan(chart, layout, sHalfReplan);

            // LockOriginal1x shares exact cache key & 100% identical Hands, Actuators, and Keys!
            Assert.Equal(p1x.CacheKey, pHalfLock.CacheKey);
            Assert.Equal(p1x.Hits.Select(h => (h.AssignedHand, h.ResolvedActuator, h.PhysicalKey)),
                         pHalfLock.Hits.Select(h => (h.AssignedHand, h.ResolvedActuator, h.PhysicalKey)));
            // Timestamps properly doubled at 0.5x
            Assert.Equal(p1x.Hits[1].PressTimeSec * 2.0, pHalfLock.Hits[1].PressTimeSec, 4);

            // ReplanForCurrentSpeed produces different cache key & alternates the 50ms->100ms pair!
            Assert.NotEqual(p1x.CacheKey, pHalfReplan.CacheKey);
            Assert.Equal(HandSide.Left, pHalfReplan.Hits[0].AssignedHand);
            Assert.Equal(HandSide.Right, pHalfReplan.Hits[1].AssignedHand);

            // ReleaseTime1xSec must stay synchronized with projected ReleaseTimeSec * speed for all non-hold hits!
            foreach (var h in pHalfLock.Hits)
            {
                if (!h.IsMandatoryHold)
                    Assert.Equal(h.ReleaseTimeSec * 0.5, h.ReleaseTime1xSec, 5);
            }
            var sFastLock = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, SpeedMode = SpeedPlanningMode.LockOriginal1x, PlaybackSpeed = 1.5 };
            var pFastLock = planner.Plan(chart, layout, sFastLock);
            foreach (var h in pFastLock.Hits)
            {
                if (!h.IsMandatoryHold)
                    Assert.Equal(h.ReleaseTimeSec * 1.5, h.ReleaseTime1xSec, 5);
            }
        }

        [Fact]
        public void AdofaiFileParser_HandlesTrailingCommas_Twirl_Midspin_SetSpeed_Hold_FreeRoam_ThreePlanets()
        {
            const string sampleJson = @"{
                ""angleData"": [0, 0, 999, 0, 0, 0,],
                ""settings"": {
                    ""bpm"": 120,
                    ""offset"": 50,
                    ""song"": ""TestTrack"",
                },
                ""actions"": [
                    { ""floor"": 2, ""eventType"": ""SetSpeed"", ""speedType"": ""Multiplier"", ""bpmMultiplier"": 2.0 },
                    { ""floor"": 4, ""eventType"": ""Hold"", ""duration"": 1.0 },
                    { ""floor"": 5, ""eventType"": ""MultiPlanet"", ""planets"": ""ThreePlanets"" },
                    { ""floor"": 6, ""eventType"": ""FreeRoam"" },
                ],
            }";

            var chart = AdofaiFileParser.ParseJson(sampleJson);
            Assert.Equal("TestTrack", chart.ChartName);
            Assert.Equal(6, chart.Tiles.Count);
            Assert.True(chart.Tiles[2].IsMidspin);
            Assert.True(chart.Tiles[3].IsHold);
            Assert.Equal(3, chart.Tiles[4].NumPlanets);
            Assert.True(chart.Tiles[5].IsFreeRoam);

            var expanded = TileToActionExpander.Expand(chart, new EffectiveGameRules());
            Assert.Single(expanded.UnsupportedSegments);
            Assert.Equal(UnsupportedSegmentKind.FreeRoam, expanded.UnsupportedSegments[0].Kind);
            // Midspin (#3) and FreeRoam (#6) produce 0 actions -> tiles 1, 2, 4, 5 => 4 actions
            Assert.Equal(4, expanded.Actions.Count);

            var plan = new Human16KPlanner().Plan(chart, Key16Presets.CreateJipper16KJrpDefault(), new PlannerSettings());
            string md = PlanExporter.ToMarkdown(plan);
            string csv = PlanExporter.ToCsv(plan);
            string json = PlanExporter.ToJson(plan);
            Assert.Contains("TestTrack", md);
            Assert.Contains("SelectionReason", csv);
            Assert.Contains("\"canAutoExecute\"", json);
        }
    }
}
