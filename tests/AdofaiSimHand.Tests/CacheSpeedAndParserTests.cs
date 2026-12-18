using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Export;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using AdofaiSimHand.Core.Runtime;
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

        [Fact]
        public void AdofaiFileParser_AppliesFloor0Actions_AndZeroDurationHold()
        {
            const string json = @"{
                ""angleData"": [0, 90, 0],
                ""settings"": { ""bpm"": 120, ""offset"": 0, ""song"": ""Floor0AndZeroHold"" },
                ""actions"": [
                    { ""floor"": 0, ""eventType"": ""SetSpeed"", ""speedType"": ""Bpm"", ""beatsPerMinute"": 240 },
                    { ""floor"": 0, ""eventType"": ""Twirl"" },
                    { ""floor"": 2, ""eventType"": ""Hold"", ""duration"": 0 }
                ]
            }";
            var chart = AdofaiFileParser.ParseJson(json);
            Assert.Equal(3, chart.Tiles.Count);
            Assert.Equal(240.0, chart.Tiles[0].TileBpm, 3);
            // Floor 0 Twirl sets isCcw=true, so tile 2 (prev=0 -> entry=180, exit=90) travels 270 deg CCW (not 90 deg CW)!
            Assert.Equal(270.0, chart.Tiles[1].AngleDeg, 3);
            Assert.True(chart.Tiles[1].IsHold);
            Assert.Equal(chart.Tiles[2].HitTime1xSec, chart.Tiles[1].HoldEndTime1xSec, 4);
        }

        [Fact]
        public void ChartFingerprint_IncludesTileBpmAndBeatNumber_SoTbpmCacheMatchesFreshPlanner()
        {
            // Regression for review #05: identical hit times & BaseBpm, different TileBpm (200 vs 800) with TileTbpm mode!
            TileEvent[] MakeTiles(double tileBpm) => new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = tileBpm, BeatNumber = 0.0 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.050, TileBpm = tileBpm, BeatNumber = 0.050 * tileBpm / 60.0 }
            };

            var t200 = MakeTiles(200);
            var t800 = MakeTiles(800);
            var c200 = new ChartTimeline { BaseBpm = 200, Tiles = t200, ChartFingerprint = ChartTimeline.ComputeFingerprint(t200, 200) };
            var c800 = new ChartTimeline { BaseBpm = 200, Tiles = t800, ChartFingerprint = ChartTimeline.ComputeFingerprint(t800, 200) };

            Assert.NotEqual(c200.ChartFingerprint, c800.ChartFingerprint);
            // Legacy v1 fingerprints were identical (verifying migration helper preserves old lookup key)
            Assert.Equal(ChartTimeline.ComputeLegacyV1Fingerprint(t200, 200), ChartTimeline.ComputeLegacyV1Fingerprint(t800, 200));

            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings { BpmReference = BpmReferenceMode.TileTbpm, NeverRollBpm = 500.0 };
            var warmPlanner = new Human16KPlanner();
            warmPlanner.Plan(c200, layout, settings);
            var warm = warmPlanner.Plan(c800, layout, settings);
            var fresh = new Human16KPlanner().Plan(c800, layout, settings);

            Assert.Equal(fresh.Hits.Select(h => h.PhysicalKey), warm.Hits.Select(h => h.PhysicalKey));
        }

        [Fact]
        public void PlannerCache_DistinguishesSubTenthMsThreshold_HoldEndDedupTolerance_AndInvalidSpeedBothWays()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();

            // 1) 85.70ms vs 85.73ms across 700 BPM (85.714ms) boundary
            ChartTimeline MakeTwo(double ms2)
            {
                var tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, BeatNumber = 0.0 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = ms2 / 1000.0, TileBpm = 200, BeatNumber = ms2 * 200.0 / 60000.0 }
                };
                return new ChartTimeline { BaseBpm = 200, Tiles = tiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200) };
            }
            var engine1 = new Human16KPlanner();
            var c1 = MakeTwo(85.70);
            var c2 = MakeTwo(85.73);
            engine1.Plan(c1, layout, new PlannerSettings());
            var cachedC2 = engine1.Plan(c2, layout, new PlannerSettings());
            var freshC2 = new Human16KPlanner().Plan(c2, layout, new PlannerSettings());
            Assert.Equal(freshC2.Hits.Select(h => h.PhysicalKey), cachedC2.Hits.Select(h => h.PhysicalKey));

            // 2) HoldEndDedupToleranceSec 0.003 vs 0.001
            var holdTiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.502, TileBpm = 120, BeatNumber = 1.004 }
            };
            var holdChart = new ChartTimeline { BaseBpm = 120, Tiles = holdTiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(holdTiles, 120) };
            var engine2 = new Human16KPlanner();
            engine2.Plan(holdChart, layout, new PlannerSettings(), new EffectiveGameRules { HoldEndDedupToleranceSec = 0.003 });
            var cachedStrict = engine2.Plan(holdChart, layout, new PlannerSettings(), new EffectiveGameRules { HoldEndDedupToleranceSec = 0.001 });
            var freshStrict = new Human16KPlanner().Plan(holdChart, layout, new PlannerSettings(), new EffectiveGameRules { HoldEndDedupToleranceSec = 0.001 });
            Assert.Equal(freshStrict.Hits.Count, cachedStrict.Hits.Count);

            // 3) Invalid speed 6.0x <-> valid speed 1.0x in BOTH orders under LockOriginal1x
            var simpleChart = MakeTwo(500.0);
            var engineA = new Human16KPlanner();
            var p1First = engineA.Plan(simpleChart, layout, new PlannerSettings { PlaybackSpeed = 1.0 });
            var p6Second = engineA.Plan(simpleChart, layout, new PlannerSettings { PlaybackSpeed = 6.0 });
            Assert.True(p1First.CanAutoExecute);
            Assert.False(p6Second.CanAutoExecute);

            var engineB = new Human16KPlanner();
            var p6First = engineB.Plan(simpleChart, layout, new PlannerSettings { PlaybackSpeed = 6.0 });
            var p1Second = engineB.Plan(simpleChart, layout, new PlannerSettings { PlaybackSpeed = 1.0 });
            Assert.False(p6First.CanAutoExecute);
            Assert.True(p1Second.CanAutoExecute);
        }

        [Fact]
        public void PlannerCache_TracksReleaseSpread_ReverseStep_FractionalBpm_AndHighPrecisionReplanSpeed()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();

            ChartTimeline MakeChart(params double[] ms)
            {
                var tiles = ms.Select((t, i) => new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = t / 1000.0,
                    TileBpm = 200,
                    BeatNumber = t * 200.0 / 60000.0
                }).ToArray();
                return new ChartTimeline { BaseBpm = 200, Tiles = tiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200) };
            }

            // 1) TogetherReleaseSpreadMs 0 -> 8
            var burst = MakeChart(0, 20, 40);
            var eng1 = new Human16KPlanner();
            var s1 = new PlannerSettings { ReleaseMode = ReleaseMode.HandSwitchTogether, TogetherReleaseSpreadMs = 0 };
            eng1.Plan(burst, layout, s1);
            s1.TogetherReleaseSpreadMs = 8;
            var warm1 = eng1.Plan(burst, layout, s1);
            var fresh1 = new Human16KPlanner().Plan(burst, layout, s1);
            Assert.Equal(fresh1.Hits.Select(h => h.ReleaseTimeSec), warm1.Hits.Select(h => h.ReleaseTimeSec));

            // 2) ReverseReleaseStepMs 4 -> 12
            var eng2 = new Human16KPlanner();
            var s2 = new PlannerSettings { ReleaseMode = ReleaseMode.ModernReverse, ReverseReleaseStepMs = 4 };
            eng2.Plan(burst, layout, s2);
            s2.ReverseReleaseStepMs = 12;
            var warm2 = eng2.Plan(burst, layout, s2);
            var fresh2 = new Human16KPlanner().Plan(burst, layout, s2);
            Assert.Equal(fresh2.Hits.Select(h => h.ReleaseTimeSec), warm2.Hits.Select(h => h.ReleaseTimeSec));

            // 3) Fractional MaxIndexBpm 699.999 -> 700.001
            var boundary = MakeChart(0, 60000.0 / 700.0);
            var eng3 = new Human16KPlanner();
            var s3 = new PlannerSettings { MaxIndexBpm = 699.999 };
            eng3.Plan(boundary, layout, s3);
            s3.MaxIndexBpm = 700.001;
            var warm3 = eng3.Plan(boundary, layout, s3);
            var fresh3 = new Human16KPlanner().Plan(boundary, layout, s3);
            Assert.Equal(fresh3.Hits.Select(h => h.PhysicalKey), warm3.Hits.Select(h => h.PhysicalKey));

            // 4) ReplanForCurrentSpeed 1.00003 -> 0.99997
            var eng4 = new Human16KPlanner();
            var s4 = new PlannerSettings { SpeedMode = SpeedPlanningMode.ReplanForCurrentSpeed, PlaybackSpeed = 1.00003 };
            eng4.Plan(boundary, layout, s4);
            s4.PlaybackSpeed = 0.99997;
            var warm4 = eng4.Plan(boundary, layout, s4);
            var fresh4 = new Human16KPlanner().Plan(boundary, layout, s4);
            Assert.Equal(fresh4.Hits.Select(h => h.PhysicalKey), warm4.Hits.Select(h => h.PhysicalKey));
        }

        [Fact]
        public void PlannerCache_SameTimingDifferentChartName_RebindsChartNameForExportAndSpeedProjection()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, BeatNumber = 0.0 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.1, TileBpm = 200, BeatNumber = 0.333 }
            };
            string fp = ChartTimeline.ComputeFingerprint(tiles, 200);
            var engine = new Human16KPlanner();

            var chartA = new ChartTimeline { ChartName = "ChartA", BaseBpm = 200, Tiles = tiles, ChartFingerprint = fp };
            var chartB = new ChartTimeline { ChartName = "ChartB", BaseBpm = 200, Tiles = tiles, ChartFingerprint = fp };
            var chartC = new ChartTimeline { ChartName = "ChartC", BaseBpm = 200, Tiles = tiles, ChartFingerprint = fp };

            var planA = engine.Plan(chartA, layout, new PlannerSettings());
            var planB = engine.Plan(chartB, layout, new PlannerSettings());
            var planC = engine.Plan(chartC, layout, new PlannerSettings { PlaybackSpeed = 1.5 });

            Assert.Equal("ChartA", planA.ChartName);
            Assert.Equal("ChartB", planB.ChartName);
            Assert.Equal("ChartC", planC.ChartName);
            Assert.Contains("\"chartName\": \"ChartB\"", PlanExporter.ToJson(planB));
            Assert.Contains("ChartB", PlanExporter.ToMarkdown(planB));
            Assert.Contains("\"chartName\": \"ChartC\"", PlanExporter.ToJson(planC));
            // Original cached ChartA plan returned earlier must remain unmodified
            Assert.Equal("ChartA", planA.ChartName);
        }

        [Fact]
        public void PlanExporter_CompareWithReferenceSample_HandlesMultiTapChordsInOriginalAndReversedOrder()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.5, TileBpm = 200, TapsNeeded = 1 }
            };
            var chart = new ChartTimeline
            {
                ChartName = "ChordCompare",
                BaseBpm = 200,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200)
            };
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());
            Assert.Equal(3, plan.Hits.Count);

            var origSample = plan.Hits.Select(h => new ReferenceSamplePoint
            {
                TileIndex = h.TileIndex,
                Hand = h.AssignedHand,
                Key = h.PhysicalKey,
                TabubSize = h.TabubLength
            }).ToArray();

            var rOrig = PlanExporter.CompareWithReferenceSample(plan, origSample);
            Assert.Equal(3, rOrig.ComparedHits);
            Assert.Equal(1.0, rOrig.ExactKeyAgreementRate, 6);
            Assert.Equal(1.0, rOrig.HandSwitchAgreementRate, 6);
            Assert.Equal(1.0, rOrig.TabubSizeAgreementRate, 6);

            // Reversed order of the two members of Tile 1's chord MUST also yield 100%!
            var reversedSample = new[] { origSample[1], origSample[0], origSample[2] };
            var rRev = PlanExporter.CompareWithReferenceSample(plan, reversedSample);
            Assert.Equal(3, rRev.ComparedHits);
            Assert.Equal(1.0, rRev.ExactKeyAgreementRate, 6);
            Assert.Equal(1.0, rRev.HandSwitchAgreementRate, 6);
            Assert.Equal(1.0, rRev.TabubSizeAgreementRate, 6);

            // Extra duplicate sample point on Tile 2 cannot double-match Tile 2's single hit
            var extraDup = new[] { origSample[0], origSample[1], origSample[2], origSample[2] };
            var rDup = PlanExporter.CompareWithReferenceSample(plan, extraDup);
            Assert.Equal(3, rDup.ComparedHits);
            Assert.Equal(1.0, rDup.ExactKeyAgreementRate, 6);
        }

        [Fact]
        public void PlannerCache_EnforcesBoundedLruCapacityUnderRepeatedParameterChanges()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var chart = MakeSampleChart();
            var engine = new Human16KPlanner();
            var cacheField = typeof(Human16KPlanner).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(cacheField);

            var settings = new PlannerSettings();
            for (int i = 1; i <= 25; i++)
            {
                settings.MaxIndexBpm = 700 + i;
                engine.Plan(chart, layout, settings);
            }

            var dict = (IDictionary)cacheField.GetValue(engine);
            Assert.True(dict.Count <= engine.MaxCacheEntries);
            Assert.Equal(Human16KPlanner.DefaultMaxCacheEntries, dict.Count);

            engine.ClearCache();
            Assert.Empty(dict);
        }

        [Fact]
        public void PlannerSettings_ValidateConfig_RejectsAllNonFiniteAndOutOfRangeFloats()
        {
            var cases = new (string ExpectedCode, Action<PlannerSettings> Mutate)[]
            {
                ("INVALID_SPEED", s => s.PlaybackSpeed = double.NaN),
                ("INVALID_SPEED", s => s.PlaybackSpeed = double.PositiveInfinity),
                ("INVALID_MAX_INDEX", s => s.MaxIndexBpm = double.NaN),
                ("INVALID_MAX_INDEX", s => s.MaxIndexBpm = double.PositiveInfinity),
                ("INVALID_HOLD_TIME_BPM", s => s.HoldTimeBpm = double.NaN),
                ("INVALID_HOLD_TIME_BPM", s => s.HoldTimeBpm = -10.0),
                ("INVALID_HOLD_BOUNDS", s => s.MinHoldMs = double.NaN),
                ("INVALID_HOLD_BOUNDS", s => s.MaxHoldMs = double.NaN),
                ("INVALID_HOLD_BOUNDS", s => { s.MinHoldMs = double.PositiveInfinity; s.MaxHoldMs = double.PositiveInfinity; }),
                ("INVALID_KEY_COOLDOWN", s => s.MinKeyResetCooldownMs = double.NaN),
                ("INVALID_KEY_COOLDOWN", s => s.MinKeyResetCooldownMs = -1.0),
                ("INVALID_ACTUATOR_SWITCH", s => s.MinActuatorSwitchMs = double.NegativeInfinity),
                ("INVALID_IDLE_RESET", s => s.FixedIdleResetMs = double.NaN),
                ("INVALID_NEVER_ROLL_BPM", s => s.NeverRollBpm = double.PositiveInfinity),
                ("INVALID_ALWAYS_ROLL_BPM", s => s.AlwaysRollBpm = double.NaN),
                ("INVALID_NEVER_INDEX_BPM", s => s.NeverIndexBpm = -5.0),
                ("INVALID_ALWAYS_INDEX_BPM", s => s.AlwaysIndexBpm = double.NaN),
                ("INVALID_REVERSE_RELEASE_STEP", s => s.ReverseReleaseStepMs = double.NaN),
                ("INVALID_TOGETHER_RELEASE_SPREAD", s => s.TogetherReleaseSpreadMs = double.PositiveInfinity),
                ("INVALID_JITTER_SIGMA", s => s.JitterSigmaMs = double.NaN)
            };

            var chart = MakeSampleChart();
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            foreach (var (expectedCode, mutate) in cases)
            {
                var s = new PlannerSettings();
                mutate(s);
                var issues = s.ValidateConfig();
                Assert.Contains(issues, i => i.IsError && i.Code == expectedCode);
                Assert.True(PlannerSettings.IsFinite(s.NominalHoldMs));

                var plan = planner.Plan(chart, layout, s);
                Assert.False(plan.CanAutoExecute);

                var sched = new PlaybackSchedulerCore();
                sched.LoadPlan(plan, 0, 0.0);
                var step0 = sched.Step(0.0, enforceAutoExecutableGate: true, actualClockSec: 0.0);
                var step1 = sched.Step(1.0, enforceAutoExecutableGate: true, actualClockSec: 1.0);
                Assert.DoesNotContain(step0, e => e.Status == DispatchStatus.Dispatched);
                Assert.DoesNotContain(step1, e => e.Status == DispatchStatus.Dispatched);
                Assert.Empty(sched.ActiveHeldKeys);
            }
        }

        [Fact]
        public void PlaybackSchedulerCore_RejectsNonFiniteEventTimes_NonFiniteClock_AndNonFiniteMaxLateDispatch()
        {
            // 1) Hand-crafted plan with NaN event timestamp MUST be rejected on LoadPlan
            var corruptPlan = new FingeringPlan
            {
                ChartName = "CorruptTiming",
                LayoutPresetId = "Jipper16K_JrpDefault",
                PlaybackSpeed = 1.0,
                Events = new[]
                {
                    new ScheduledKeyEvent { EventId = 0, ActionIndex = 0, TileIndex = 1, Kind = ScheduledKeyEventKind.KeyUp, TargetTimeSec = double.NaN, TargetTime1xSec = double.NaN, PhysicalKey = VirtualKeyCode.E, IsExecutable = true },
                    new ScheduledKeyEvent { EventId = 1, ActionIndex = 0, TileIndex = 1, Kind = ScheduledKeyEventKind.KeyDown, TargetTimeSec = 0.0, TargetTime1xSec = 0.0, PhysicalKey = VirtualKeyCode.E, IsExecutable = true }
                }
            };
            var schedCorrupt = new PlaybackSchedulerCore();
            var badSeek = schedCorrupt.LoadPlan(corruptPlan, 0, 0.0);
            Assert.True(badSeek.RejectedInvalidTiming);
            Assert.False(schedCorrupt.IsActive);
            Assert.Empty(schedCorrupt.Step(0.5, enforceAutoExecutableGate: true, actualClockSec: 0.5));
            Assert.Empty(schedCorrupt.ActiveHeldKeys);

            // 2) Valid plan + NaN / Infinity runtime clock -> releases held keys, halts without consuming upcoming events
            var chart = MakeSampleChart();
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var validPlan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());
            Assert.True(validPlan.CanAutoExecute);

            var schedClock = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
            schedClock.LoadPlan(validPlan, 0, 0.0);
            var at0 = schedClock.Step(0.0, enforceAutoExecutableGate: true, actualClockSec: 0.0);
            Assert.Contains(at0, e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched);
            Assert.NotEmpty(schedClock.ActiveHeldKeys);
            int idxBeforeBadClock = schedClock.NextEventIndex;

            var nanOut = schedClock.Step(double.NaN, enforceAutoExecutableGate: true, actualClockSec: double.NaN);
            Assert.False(schedClock.IsActive);
            Assert.Empty(schedClock.ActiveHeldKeys);
            Assert.Equal(idxBeforeBadClock, schedClock.NextEventIndex);
            Assert.All(nanOut, e => Assert.Equal(DispatchStatus.EmergencyReleased, e.Status));
            Assert.All(nanOut, e => Assert.True(PlannerSettings.IsFinite(e.DispatchedTimeSec)));

            // 3) Non-finite MaxLateDispatchMs = NaN / Infinity -> never dispatches expired or fresh presses
            foreach (double badLate in new[] { double.NaN, double.PositiveInfinity, -1.0 })
            {
                var schedLate = new PlaybackSchedulerCore { MaxLateDispatchMs = badLate };
                schedLate.LoadPlan(validPlan, 0, 0.0);
                var out1s = schedLate.Step(1.0, enforceAutoExecutableGate: true, actualClockSec: 1.0);
                Assert.DoesNotContain(out1s, e => e.Status == DispatchStatus.Dispatched);
                Assert.Empty(schedLate.ActiveHeldKeys);
                Assert.Equal(0, schedLate.NextEventIndex);
            }
        }

        [Fact]
        public void PlanExporter_ToJson_EscapesAllControlCharsAndNonFiniteNumbers_AndToMarkdownSanitizesControls()
        {
            string trickyName = "A\"B\\C\tD\rE\nF\bG\fH\u0001I\u001FJ";
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.1, TileBpm = 200 }
            };
            var chart = new ChartTimeline
            {
                ChartName = trickyName,
                BaseBpm = 200,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200)
            };
            var plan = new Human16KPlanner().Plan(chart, Key16Presets.CreateJipper16KJrpDefault(), new PlannerSettings());

            string json = PlanExporter.ToJson(plan);
            using (var doc = JsonDocument.Parse(json))
            {
                Assert.Equal(trickyName, doc.RootElement.GetProperty("chartName").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("hits").GetArrayLength());
            }

            // Non-finite numbers inside a diagnostic/malformed plan still serialize as valid RFC 8259 JSON (null)
            var nonFinitePlan = new FingeringPlan
            {
                ChartName = "NaN\tChart\r\n",
                LayoutPresetId = "Preset`1|2",
                PlaybackSpeed = double.NaN,
                Hits = new[]
                {
                    new PlannedHit
                    {
                        ActionIndex = 0,
                        TileIndex = 1,
                        TargetTime1xSec = double.NaN,
                        PressTimeSec = double.PositiveInfinity,
                        ReleaseTimeSec = double.NegativeInfinity,
                        AssignedHand = HandSide.Left,
                        ResolvedActuator = ActuatorId.LeftIndex,
                        KeyLabel = "`|",
                        IsExecutable = false,
                        SelectionReason = "Test\tReason\r\n"
                    }
                }
            };
            string nonFiniteJson = PlanExporter.ToJson(nonFinitePlan);
            using (var doc = JsonDocument.Parse(nonFiniteJson))
            {
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("playbackSpeed").ValueKind);
                var h0 = doc.RootElement.GetProperty("hits")[0];
                Assert.Equal(JsonValueKind.Null, h0.GetProperty("target1xMs").ValueKind);
                Assert.Equal(JsonValueKind.Null, h0.GetProperty("pressMs").ValueKind);
                Assert.Equal(JsonValueKind.Null, h0.GetProperty("releaseMs").ValueKind);
            }

            // Markdown title & cells must stay single-line without raw CR/LF/TAB
            string md = PlanExporter.ToMarkdown(nonFinitePlan);
            string firstLine = md.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)[0];
            Assert.StartsWith("# AdofaiSimHand 16K 指法诊断表 — ", firstLine);
            Assert.DoesNotContain("\t", firstLine);
            Assert.DoesNotContain("\r", firstLine);
        }
    }
}
