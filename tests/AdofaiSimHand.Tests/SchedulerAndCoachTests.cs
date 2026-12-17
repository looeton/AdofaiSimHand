using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using AdofaiSimHand.Core.Runtime;
using Xunit;

namespace AdofaiSimHand.Tests
{
    public class SchedulerAndCoachTests
    {
        private static ChartTimeline MakeTimesMs(params double[] ms)
        {
            var tiles = new List<TileEvent>(ms.Length);
            for (int i = 0; i < ms.Length; i++)
            {
                tiles.Add(new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = ms[i] / 1000.0,
                    TileBpm = 200
                });
            }
            return new ChartTimeline
            {
                ChartName = "SchedTest",
                BaseBpm = 200,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200)
            };
        }

        [Fact]
        public void BoundaryHits_At0ms_AndCheckpointAt170ms_TriggerExactlyOnce()
        {
            var chart = MakeTimesMs(0, 20, 170, 190);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());
            var sched = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };

            // Opening hit at exact 0.000s must NOT be skipped!
            sched.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            var at0 = sched.Step(0.0);
            Assert.Single(at0, e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched);
            Assert.Equal(1, at0[0].SourceEvent.TileIndex);

            // Second Step at 0.0 must NOT duplicate!
            var at0Again = sched.Step(0.0);
            Assert.Empty(at0Again);

            // Checkpoint starting at Tile #3 whose exact hit time is 170ms!
            var seek = sched.SeekToTile(startTileIndex: 3, startClockSec: 0.170);
            Assert.False(seek.CheckpointInsideActiveHold);
            var at170 = sched.Step(0.170);
            var downs = at170.Where(e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched).ToList();
            Assert.Single(downs);
            Assert.Equal(3, downs[0].SourceEvent.TileIndex);
        }

        [Fact]
        public void BurstAt_1_11_21_31_41ms_NextUpdateAt50ms_RecordsThreeClocksSeparately_AndRespectsLateCutoff()
        {
            var chart = MakeTimesMs(1, 11, 21, 31, 41);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings { MaxIndexBpm = 700.0 });

            // 1) With MaxLateDispatchMs = 0 (observe full same-frame burst telemetry)
            var schedAll = new PlaybackSchedulerCore { MaxLateDispatchMs = 0.0 };
            schedAll.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            var dispatched = schedAll.Step(0.050);

            var downs = dispatched.Where(e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched).ToList();
            Assert.Equal(5, downs.Count);
            double[] expectedLateness = { 49.0, 39.0, 29.0, 19.0, 9.0 };
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(expectedLateness[i], downs[i].DispatchLatenessMs, 3);
                Assert.Null(downs[i].GameJudgedTimeSec); // Unknown until game reports it!
            }
            var summary = schedAll.ComputeTelemetrySummary();
            Assert.Equal(0, summary.KnownGameJudgmentCount);
            Assert.Equal(5, summary.UnknownGameJudgmentCount);
            Assert.Null(summary.GameJudgedAbsErrorP95Ms);

            // 2) With MaxLateDispatchMs = 45 ms -> hit #1 (49ms late) dropped cleanly, hits #2..#5 dispatched!
            var schedCut = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
            schedCut.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            var cutEvents = schedCut.Step(0.050);
            Assert.Single(cutEvents, e => e.Status == DispatchStatus.DroppedLate);
            Assert.Equal(4, cutEvents.Where(e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched).Count());
        }

        [Theory]
        [InlineData(60)]
        [InlineData(144)]
        [InlineData(240)]
        public void SimulatedFps_With50msStutter_MaintainsZeroDuplicatesZeroOutOfOrderAndFullKeyPairing(int fps)
        {
            // 40 hits spaced 20ms apart = 0..780ms
            var times = Enumerable.Range(0, 40).Select(i => i * 20.0).ToArray();
            var chart = MakeTimesMs(times);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings { MaxIndexBpm = 700.0 });

            var sched = new PlaybackSchedulerCore { MaxLateDispatchMs = 0.0 };
            sched.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);

            double dt = 1.0 / fps;
            double t = 0.0;
            bool stutterInjected = false;
            while (t <= 1.2)
            {
                if (!stutterInjected && t >= 0.300)
                {
                    t += 0.050; // inject one 50ms frame stutter!
                    stutterInjected = true;
                }
                sched.Step(t);
                t += dt;
            }

            var summary = sched.ComputeTelemetrySummary();
            Assert.Equal(40, summary.DispatchedKeyDowns);
            Assert.Equal(40, summary.DispatchedKeyUps);
            Assert.Equal(0, summary.DuplicateActionDownCount);
            Assert.Equal(0, summary.OutOfOrderEventCount);
            Assert.Empty(sched.ActiveHeldKeys);
            Assert.True(summary.DispatchAbsErrorMaxMs >= 30.0); // stutter clearly measured
        }

        [Fact]
        public void EqualTimestamp_OrdersKeyUpStrictlyBeforeKeyDown_AndRewindInvalidatesQueue()
        {
            // Construct plan where keyUp of Hit 0 lands on exact timestamp of Hit 1 press (via HandSwitchTogether)
            var chart = MakeTimesMs(0, 40);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings
            {
                MaxIndexBpm = 700.0,
                NeverRollBpm = 2000.0, // split at 40ms -> HandSwitchTogether sets hit0 release == 40ms == hit1 press!
                ReleaseMode = ReleaseMode.HandSwitchTogether
            });

            var at40 = plan.Events.Where(e => System.Math.Abs(e.TargetTimeSec - 0.040) < 1e-6).ToList();
            Assert.True(at40.Count >= 2);
            Assert.Equal(ScheduledKeyEventKind.KeyUp, at40[0].Kind);
            Assert.Equal(ScheduledKeyEventKind.KeyDown, at40[1].Kind);

            // Test backward rewind invalidation & held key release
            var sched = new PlaybackSchedulerCore();
            sched.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            int genBefore = sched.GenerationId;
            sched.Step(0.010); // hit 0 pressed & currently held
            Assert.NotEmpty(sched.ActiveHeldKeys);

            var rewindOut = sched.Step(0.000); // backward jump > 5ms!
            Assert.True(sched.GenerationId > genBefore);
            Assert.False(sched.IsActive);
            Assert.Empty(sched.ActiveHeldKeys);
            Assert.Contains(rewindOut, e => e.Status == DispatchStatus.EmergencyReleased);
        }

        [Fact]
        public void CoachMode_ZeroPlayerInput_KeepsRealPlayerStatsAtZero_NeverSelfScores()
        {
            var chart = MakeTimesMs(0, 100, 200);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout);
            matcher.ObserveTimelineClock(0.500);

            Assert.Equal(3, matcher.RecommendedCoachStats.TotalEvents);
            Assert.Equal(0, matcher.RealPlayerStats.TotalEvents);
            Assert.Equal(0, matcher.RealPlayerStats.MatchedCount);
            Assert.Equal(3, matcher.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, matcher.SimulatedDemoStats.TotalEvents);
        }

        [Fact]
        public void CoachMatcher_ChordSetMatchingAllowsRightThenLeft_While20msPseudoPreservesOrder()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // 1) Simultaneous 2-tap chord
            var chordChart = new ChartTimeline
            {
                ChartName = "Chord",
                Tiles = new[] { new TileEvent { TileIndex = 1, HitTime1xSec = 0.100, TapsNeeded = 2, TileBpm = 150 } },
                ChartFingerprint = "CH1"
            };
            var chordPlan = planner.Plan(chordChart, layout, new PlannerSettings(), new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.Normal });
            var chordMatcher = new LiveCoachMatcher();
            chordMatcher.Reset(chordPlan, layout);

            // Report 2nd key (index 1) BEFORE 1st key (index 0) within same timing window!
            var fb1 = chordMatcher.RecordRealPlayerPress(chordPlan.Hits[1].PhysicalKey, 0.101);
            var fb2 = chordMatcher.RecordRealPlayerPress(chordPlan.Hits[0].PhysicalKey, 0.102);
            Assert.True(fb1.Matched && fb1.ExactKeyMatched);
            Assert.True(fb2.Matched && fb2.ExactKeyMatched);

            // 2) Sequential 20ms pseudo -> reversed key order MUST fail ExactKeyMatched!
            var pseudoPlan = planner.Plan(MakeTimesMs(100, 120), layout, new PlannerSettings { MaxIndexBpm = 700.0 });
            var pseudoMatcher = new LiveCoachMatcher();
            pseudoMatcher.Reset(pseudoPlan, layout);
            var p1 = pseudoMatcher.RecordRealPlayerPress(pseudoPlan.Hits[1].PhysicalKey, 0.100);
            var p2 = pseudoMatcher.RecordRealPlayerPress(pseudoPlan.Hits[0].PhysicalKey, 0.120);
            Assert.True(p1.Matched);
            Assert.False(p1.ExactKeyMatched);
            Assert.True(p2.Matched);
            Assert.False(p2.ExactKeyMatched);

            // 3) Realignment after missed hit
            var seqPlan = planner.Plan(MakeTimesMs(100, 300, 500), layout, new PlannerSettings());
            var alignMatcher = new LiveCoachMatcher();
            alignMatcher.Reset(seqPlan, layout);
            // Miss tile #1 (100ms), hit tile #2 (300ms) cleanly!
            var aligned = alignMatcher.RecordRealPlayerPress(seqPlan.Hits[1].PhysicalKey, 0.302);
            Assert.True(aligned.Matched);
            Assert.Equal(2, aligned.MatchedTileIndex);
            Assert.True(aligned.ExactKeyMatched);
            Assert.Equal(1, aligned.SkippedMissedCount);
        }

        [Fact]
        public void CheckpointInsideActiveHold_DetectedBySeekToTile_AndInfeasibleBlockedByAutoGate()
        {
            var chart = new ChartTimeline
            {
                ChartName = "HoldCheckpoint",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 1.0, TileBpm = 120 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.5, TileBpm = 120 },
                    new TileEvent { TileIndex = 3, HitTime1xSec = 1.2, TileBpm = 120 }
                },
                ChartFingerprint = "HC1"
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForcePhysicalKey = VirtualKeyCode.E },
                    new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.E }
                }
            };
            var plan = new Human16KPlanner().Plan(chart, layout, settings, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.False(plan.CanAutoExecute);

            var sched = new PlaybackSchedulerCore();
            var seek = sched.LoadPlan(plan, startTileIndex: 2, startClockSec: 0.5);
            Assert.True(seek.CheckpointInsideActiveHold);
            Assert.Equal(1, seek.ActiveHoldTileIndex);

            // Auto gate MUST block the infeasible action #2 (TileIndex 2) and never dispatch it!
            var evs = sched.Step(0.55, enforceAutoExecutableGate: true);
            Assert.Contains(evs, e => e.SourceEvent.TileIndex == 2 && e.Status == DispatchStatus.BlockedInfeasible);
            Assert.DoesNotContain(evs, e => e.SourceEvent.TileIndex == 2 && e.Status == DispatchStatus.Dispatched);
        }

        [Fact]
        public void SeekToTile_NeverEmitsOrphanKeyUp_FromPreCheckpointOverlappingTap()
        {
            // Tile #1 pressed at 0ms (released at 60ms); Tile #2 pressed at 20ms (released at 80ms).
            // Seeking to Tile #2 must NOT emit Tile #1's KeyUp at 60ms!
            var chart = MakeTimesMs(0, 20, 200);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings
            {
                MaxIndexBpm = 700.0,
                HoldTimeBpm = 1000.0, // 60ms nominal hold
                ReleaseMode = ReleaseMode.FixedAdaptive
            });

            var sched = new PlaybackSchedulerCore { MaxLateDispatchMs = 0.0 };
            sched.LoadPlan(plan, startTileIndex: 2, startClockSec: 0.020);

            var evs = sched.Step(0.300);
            Assert.DoesNotContain(evs, e => e.SourceEvent.TileIndex == 1);
            var summary = sched.ComputeTelemetrySummary();
            Assert.Equal(2, summary.DispatchedKeyDowns);
            Assert.Equal(2, summary.DispatchedKeyUps);
            Assert.Empty(sched.ActiveHeldKeys);
        }
    }
}
