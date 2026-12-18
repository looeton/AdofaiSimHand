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

        [Fact]
        public void CoachMatcher_MissingOneChordMember_AlignsNextExactHitWithoutSwallowing()
        {
            // Regression for review #06: 0ms chord (2 keys), 50ms single key. Press chord[0] + next tile's exact key -> miss chord[1], exact-match tile #2!
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.050, TileBpm = 200, TapsNeeded = 1 }
            };
            var chart = new ChartTimeline { BaseBpm = 200, Tiles = tiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200) };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout);
            var fb0 = matcher.RecordRealPlayerPress(plan.Hits[0].PhysicalKey, 0.0);
            var fb2 = matcher.RecordRealPlayerPress(plan.Hits[2].PhysicalKey, 0.050);
            matcher.ObserveTimelineClock(0.5);

            Assert.True(fb0.Matched && fb0.ExactKeyMatched);
            Assert.True(fb2.Matched && fb2.ExactKeyMatched);
            Assert.Equal(2, fb2.MatchedTileIndex);
            Assert.Equal(1, fb2.SkippedMissedCount);
            Assert.Equal(2, matcher.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(1, matcher.RealPlayerStats.MissedRecommendedCount);
        }

        [Fact]
        public void CoachMatcher_ShortGapSingleMiss_FullChordMiss_AndAdjacentSameKey_AlignCleanly()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // 1) 10ms gap, miss 1 of 2 chord members, press Tile #2's exact key on time
            var tiles10 = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.010, TileBpm = 200, TapsNeeded = 1 }
            };
            var plan10 = planner.Plan(new ChartTimeline { BaseBpm = 200, Tiles = tiles10, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles10, 200) }, layout, new PlannerSettings());
            var m10 = new LiveCoachMatcher();
            m10.Reset(plan10, layout);
            m10.RecordRealPlayerPress(plan10.Hits[0].PhysicalKey, 0.0);
            m10.ObserveTimelineClock(0.010);
            var fb10 = m10.RecordRealPlayerPress(plan10.Hits[2].PhysicalKey, 0.010);
            m10.ObserveTimelineClock(0.5);
            Assert.Equal(2, fb10.MatchedTileIndex);
            Assert.True(fb10.ExactKeyMatched);
            Assert.Equal(2, m10.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(1, m10.RealPlayerStats.MissedRecommendedCount);

            // 2) 50ms gap, miss BOTH chord members, press Tile #2's exact key on time
            var tiles50 = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.050, TileBpm = 200, TapsNeeded = 1 }
            };
            var plan50 = planner.Plan(new ChartTimeline { BaseBpm = 200, Tiles = tiles50, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles50, 200) }, layout, new PlannerSettings());
            var m50 = new LiveCoachMatcher();
            m50.Reset(plan50, layout);
            m50.ObserveTimelineClock(0.050);
            var fb50 = m50.RecordRealPlayerPress(plan50.Hits[2].PhysicalKey, 0.050);
            m50.ObserveTimelineClock(0.5);
            Assert.Equal(2, fb50.MatchedTileIndex);
            Assert.True(fb50.ExactKeyMatched);
            Assert.Equal(1, m50.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(2, m50.RealPlayerStats.MissedRecommendedCount);

            // 3) Adjacent same-key taps (100ms E, 200ms E via IdleReset / forced key): hitting at 100ms & 200ms matches 1 then 2!
            var sameKeySettings = new PlannerSettings
            {
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.E }
                }
            };
            var planSame = planner.Plan(MakeTimesMs(100, 200), layout, sameKeySettings);
            var mSame = new LiveCoachMatcher();
            mSame.Reset(planSame, layout);
            var s1 = mSame.RecordRealPlayerPress(VirtualKeyCode.E, 0.105);
            var s2 = mSame.RecordRealPlayerPress(VirtualKeyCode.E, 0.200);
            Assert.Equal(1, s1.MatchedTileIndex);
            Assert.Equal(2, s2.MatchedTileIndex);
            Assert.Equal(2, mSame.RealPlayerStats.ExactKeyMatchedCount);
        }

        [Fact]
        public void CoachMatcher_SameFrameSlotOrder_AndRepeatedKeyAfterIncompleteChord_MatchCleanly()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // 1) Right start, 0ms '=' (slot 5) + 10ms 'P' (slot 4), observed together at 12ms in slot order [P, '=']
            var pFrame = planner.Plan(MakeTimesMs(0, 10), layout, new PlannerSettings { StartingHand = HandSide.Right });
            var slotOrderKeys = pFrame.Hits.OrderBy(h => h.SlotIndex).Select(h => h.PhysicalKey).ToArray();

            // 1a) Whole-frame batch API used by SimHandController
            var mBatch = new LiveCoachMatcher();
            mBatch.Reset(pFrame, layout);
            mBatch.ObserveTimelineClock(0.012);
            var batchFbs = mBatch.RecordRealPlayerFramePresses(slotOrderKeys, 0.012);
            mBatch.ObserveTimelineClock(0.5);
            Assert.All(batchFbs, fb => Assert.True(fb.Matched && fb.ExactKeyMatched));
            Assert.Equal(2, mBatch.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(0, mBatch.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, mBatch.RealPlayerStats.ExtraUnmatchedCount);

            // 1b) Sequential same-timestamp RecordRealPlayerPress calls (slot order)
            var mSeq = new LiveCoachMatcher();
            mSeq.Reset(pFrame, layout);
            mSeq.ObserveTimelineClock(0.012);
            foreach (var vk in slotOrderKeys)
                mSeq.RecordRealPlayerPress(vk, 0.012);
            mSeq.ObserveTimelineClock(0.5);
            Assert.Equal(2, mSeq.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(0, mSeq.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, mSeq.RealPlayerStats.ExtraUnmatchedCount);

            // 1c) 4-key dense 16ms frame in scrambled slot order (workshop 2939169081 regression)
            var p4 = planner.Plan(MakeTimesMs(0, 4, 8, 12), layout, new PlannerSettings { StartingHand = HandSide.Right });
            var slotOrder4 = p4.Hits.OrderBy(h => h.SlotIndex).Select(h => h.PhysicalKey).ToArray();
            var m4Seq = new LiveCoachMatcher();
            m4Seq.Reset(p4, layout);
            m4Seq.ObserveTimelineClock(0.014);
            foreach (var vk in slotOrder4)
                m4Seq.RecordRealPlayerPress(vk, 0.014);
            m4Seq.ObserveTimelineClock(0.5);
            Assert.Equal(4, m4Seq.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(0, m4Seq.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, m4Seq.RealPlayerStats.ExtraUnmatchedCount);

            // 2) 0ms chord (2+E), 100ms forced Left (E): press 2 @ 0ms, miss E @ 0ms, press E @ 100ms -> MUST match Tile #2!
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.100, TileBpm = 200, TapsNeeded = 1 }
            };
            var s = new PlannerSettings();
            s.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForceHand = HandSide.Left });
            var pRep = planner.Plan(new ChartTimeline { BaseBpm = 200, Tiles = tiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200) }, layout, s);
            Assert.Equal(pRep.Hits[1].PhysicalKey, pRep.Hits[2].PhysicalKey);

            var mRep = new LiveCoachMatcher();
            mRep.Reset(pRep, layout);
            mRep.RecordRealPlayerPress(pRep.Hits[0].PhysicalKey, 0.0);
            mRep.ObserveTimelineClock(0.100);
            var fbRep = mRep.RecordRealPlayerPress(pRep.Hits[2].PhysicalKey, 0.100);
            Assert.True(fbRep.Matched && fbRep.ExactKeyMatched);
            Assert.Equal(2, fbRep.MatchedTileIndex);
            Assert.Equal(0.0, fbRep.TimingOffsetMs, 3);
        }

        [Fact]
        public void Scheduler_LeadClockVsActualClock_MarkSendFailed_AndSeparateCallbackObservation()
        {
            // Regression for Mod #3 & #4:
            // 1) Lead-compensated stepClock triggers early, while actualClockSec preserves true negative DispatchLatenessMs;
            // 2) MarkSendFailed excludes unsent KeyDown from DispatchedKeyDowns and suppresses its orphan KeyUp;
            // 3) Recording callback observation with null true judgment keeps Clock 3 Unknown!
            var chart = MakeTimesMs(100, 300);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());
            var sched = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
            sched.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);

            // Step with +8ms lead (stepClock=100ms, actualClock=92ms): dispatches Hit #0, records actual -8ms lateness!
            var evs1 = sched.Step(currentTimeSec: 0.100, enforceAutoExecutableGate: true, actualClockSec: 0.092);
            var down0 = Assert.Single(evs1, e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched);
            Assert.Equal(-8.0, down0.DispatchLatenessMs, 3);

            // Record callback observation where true judgment timestamp is unavailable (null)
            Assert.True(sched.RecordGameJudgmentObservation(down0.SourceEvent.ActionIndex, trueGameJudgedTimeSec: null, callbackObservedTimeSec: 0.106));
            Assert.Null(down0.GameJudgedTimeSec);
            Assert.Equal(0.106, down0.CallbackObservedTimeSec.Value, 5);

            // Advance to Hit #1 (300ms) and simulate Win32 SendInput rejection!
            var evs2 = sched.Step(currentTimeSec: 0.300, enforceAutoExecutableGate: true, actualClockSec: 0.300);
            var down1 = Assert.Single(evs2, e => e.SourceEvent.TileIndex == 2 && e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown);
            Assert.True(sched.MarkSendFailed(down1.SourceEvent.ActionIndex, isKeyDown: true));

            // Subsequent Step past Hit #1's release MUST NOT emit an orphan KeyUp for the failed KeyDown!
            var evsAfter = sched.Step(currentTimeSec: 0.500, enforceAutoExecutableGate: true, actualClockSec: 0.500);
            Assert.DoesNotContain(evsAfter, e => e.SourceEvent.TileIndex == 2);

            var summary = sched.ComputeTelemetrySummary();
            Assert.Equal(1, summary.DispatchedKeyDowns);
            Assert.Equal(1, summary.SendFailedKeyDownCount);
            Assert.Equal(0, summary.KnownGameJudgmentCount);
            Assert.Equal(1, summary.UnknownGameJudgmentCount);
            Assert.Null(summary.GameJudgedAbsErrorP95Ms);
        }

        [Fact]
        public void CoachMatcher_CheckpointAfterLastPlayableNote_CountsZeroRemainingRecommendedHits()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(MakeTimesMs(0, 100), layout, new PlannerSettings());

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout, startTileIndex: 3);
            matcher.ObserveTimelineClock(0.600);

            Assert.Equal(0, matcher.RecommendedCoachStats.TotalEvents);
            Assert.Equal(0, matcher.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, matcher.RealPlayerStats.TotalEvents);

            // Any key pressed after a post-end checkpoint must be treated as extra unmatched, never pre-checkpoint hits.
            var extra = matcher.RecordRealPlayerFramePresses(new[] { plan.Hits[0].PhysicalKey, plan.Hits[1].PhysicalKey }, 0.610);
            Assert.All(extra, fb => Assert.False(fb.Matched));
            Assert.Equal(2, matcher.RealPlayerStats.ExtraUnmatchedCount);
            Assert.Equal(0, matcher.RealPlayerStats.MatchedCount);
        }

        [Fact]
        public void CoachMatcher_30HzRepeatedKeyBatch_PrefersDueExactHitOverFutureJump_AndPreservesEarlyAndRealignMatching()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // 1) 30 Hz P@1ms / E@17ms / P@49ms across two frames:
            //    Frame 1 (33.33ms) receives [E, P] -> must match [Tile 2, Tile 1], NOT jump P ahead to Tile 3!
            //    Frame 2 (66.67ms) receives [P]    -> must match Tile 3!
            var settings = new PlannerSettings();
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForceHand = HandSide.Right });
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForceHand = HandSide.Left });
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForceHand = HandSide.Right });

            var plan = planner.Plan(MakeTimesMs(1, 17, 49), layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.Equal(new[] { VirtualKeyCode.P, VirtualKeyCode.E, VirtualKeyCode.P }, plan.Hits.Select(h => h.PhysicalKey).ToArray());

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout);

            matcher.ObserveTimelineClock(1.0 / 30.0);
            var frame1 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.E, VirtualKeyCode.P }, 1.0 / 30.0);
            matcher.ObserveTimelineClock(2.0 / 30.0);
            var frame2 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 2.0 / 30.0);
            matcher.ObserveTimelineClock(0.500);

            Assert.Equal(new[] { 2, 1 }, frame1.Select(f => f.MatchedTileIndex).ToArray());
            Assert.All(frame1, f => Assert.True(f.Matched && f.ExactKeyMatched));
            Assert.Single(frame2);
            Assert.True(frame2[0].Matched && frame2[0].ExactKeyMatched);
            Assert.Equal(3, frame2[0].MatchedTileIndex);
            Assert.Equal(3, matcher.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(0, matcher.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(0, matcher.RealPlayerStats.ExtraUnmatchedCount);

            // 2) Early multi-key chord press (no earlier due exact hit exists) still matches upcoming exact hits cleanly
            var chordTiles = new[] { new TileEvent { TileIndex = 1, HitTime1xSec = 0.100, TileBpm = 200, TapsNeeded = 2 } };
            var chordPlan = planner.Plan(
                new ChartTimeline { BaseBpm = 200, Tiles = chordTiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(chordTiles, 200) },
                layout,
                new PlannerSettings());
            var earlyMatcher = new LiveCoachMatcher();
            earlyMatcher.Reset(chordPlan, layout);
            var earlyFbs = earlyMatcher.RecordRealPlayerFramePresses(
                new[] { chordPlan.Hits[1].PhysicalKey, chordPlan.Hits[0].PhysicalKey },
                0.065);
            Assert.All(earlyFbs, fb => Assert.True(fb.Matched && fb.ExactKeyMatched && fb.MatchedTileIndex == 1));
            Assert.Equal(2, earlyMatcher.RealPlayerStats.ExactKeyMatchedCount);

            // 3) Multi-key frame after missing chord member E @ 0ms still realigns to due Tile 2 (E @ 100ms) + Tile 3 (P @ 110ms)
            var realignTiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.100, TileBpm = 200, TapsNeeded = 1 },
                new TileEvent { TileIndex = 3, HitTime1xSec = 0.110, TileBpm = 200, TapsNeeded = 1 }
            };
            var realignSettings = new PlannerSettings();
            realignSettings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForceHand = HandSide.Left });
            realignSettings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForceHand = HandSide.Right });
            var realignPlan = planner.Plan(
                new ChartTimeline { BaseBpm = 200, Tiles = realignTiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(realignTiles, 200) },
                layout,
                realignSettings);
            Assert.Equal(realignPlan.Hits[1].PhysicalKey, realignPlan.Hits[2].PhysicalKey);

            var realignMatcher = new LiveCoachMatcher();
            realignMatcher.Reset(realignPlan, layout);
            realignMatcher.RecordRealPlayerPress(realignPlan.Hits[0].PhysicalKey, 0.0);
            realignMatcher.ObserveTimelineClock(0.112);
            var realignFbs = realignMatcher.RecordRealPlayerFramePresses(
                new[] { realignPlan.Hits[2].PhysicalKey, realignPlan.Hits[3].PhysicalKey },
                0.112);
            realignMatcher.ObserveTimelineClock(0.500);
            Assert.Equal(new[] { 2, 3 }, realignFbs.Select(f => f.MatchedTileIndex).ToArray());
            Assert.All(realignFbs, f => Assert.True(f.Matched && f.ExactKeyMatched));
            Assert.Equal(3, realignMatcher.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(1, realignMatcher.RealPlayerStats.MissedRecommendedCount);
        }

        [Fact]
        public void CoachMatcher_MultiKeyExtraWrongKey_DoesNotStealFutureTile()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(MakeTimesMs(0, 100), layout, new PlannerSettings());
            Assert.Equal(VirtualKeyCode.E, plan.Hits[0].PhysicalKey);
            Assert.Equal(VirtualKeyCode.P, plan.Hits[1].PhysicalKey);

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout);

            matcher.ObserveTimelineClock(0.0);
            var frame0 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.Alpha1, VirtualKeyCode.E }, 0.0);

            matcher.ObserveTimelineClock(0.100);
            var frame1 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 0.100);
            matcher.ObserveTimelineClock(0.500);

            // Accidental Alpha1 at 0ms must be ExtraUnmatched instead of consuming future P @ 100ms
            Assert.False(frame0[0].Matched);
            Assert.Equal(-1, frame0[0].MatchedTileIndex);
            Assert.True(frame0[1].Matched && frame0[1].ExactKeyMatched);
            Assert.Equal(1, frame0[1].MatchedTileIndex);

            // On-time P @ 100ms cleanly matches Tile 2
            Assert.Single(frame1);
            Assert.True(frame1[0].Matched && frame1[0].ExactKeyMatched);
            Assert.Equal(2, frame1[0].MatchedTileIndex);
            Assert.Equal(0.0, frame1[0].TimingOffsetMs, 3);

            Assert.Equal(3, matcher.RealPlayerStats.TotalEvents);
            Assert.Equal(2, matcher.RealPlayerStats.MatchedCount);
            Assert.Equal(2, matcher.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(1, matcher.RealPlayerStats.ExtraUnmatchedCount);
            Assert.Equal(0, matcher.RealPlayerStats.MissedRecommendedCount);
        }

        [Fact]
        public void CoachMatcher_SingleFrameExtraWrongKey_DoesNotStealFutureTile_WhileEarlyExactStillMatches()
        {
            // Round 5 regression: 0ms E, 100ms P. Stray Alpha1 arriving in its own frame at 16ms MUST be ExtraUnmatched,
            // leaving on-time P @ 100ms to match Tile 2!
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(MakeTimesMs(0, 100), layout, new PlannerSettings());

            var matcher = new LiveCoachMatcher();
            matcher.Reset(plan, layout);

            matcher.ObserveTimelineClock(0.0);
            var hit1 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.E }, 0.0)[0];
            matcher.ObserveTimelineClock(0.016);
            var extra = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.Alpha1 }, 0.016)[0];
            matcher.ObserveTimelineClock(0.100);
            var hit2 = matcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 0.100)[0];
            matcher.ObserveTimelineClock(0.500);

            Assert.True(hit1.Matched && hit1.ExactKeyMatched && hit1.MatchedTileIndex == 1);
            Assert.False(extra.Matched);
            Assert.Equal(-1, extra.MatchedTileIndex);
            Assert.True(hit2.Matched && hit2.ExactKeyMatched && hit2.MatchedTileIndex == 2);
            Assert.Equal(2, matcher.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(1, matcher.RealPlayerStats.ExtraUnmatchedCount);
            Assert.Equal(0, matcher.RealPlayerStats.MissedRecommendedCount);

            // Early EXACT key (P at 40ms, 60ms early inside 120ms MatchWindowMs) MUST still match Tile 2!
            var earlyMatcher = new LiveCoachMatcher();
            earlyMatcher.Reset(plan, layout);
            earlyMatcher.ObserveTimelineClock(0.0);
            earlyMatcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.E }, 0.0);
            earlyMatcher.ObserveTimelineClock(0.040);
            var earlyP = earlyMatcher.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 0.040)[0];
            Assert.True(earlyP.Matched && earlyP.ExactKeyMatched && earlyP.MatchedTileIndex == 2);
            Assert.Equal(-60.0, earlyP.TimingOffsetMs, 3);
        }

        [Fact]
        public void CoachMatcher_DenseBurstRealignment_BeyondSixMissedHits_AlignsExactTargetHit()
        {
            // Round 5 regression: 7-hit dense burst 0..90ms (15ms step), default RealignLookaheadHits=6.
            // Missing first 6 hits and hitting exact 7th key at 90ms MUST align to Tile 7 (not Tile 6)!
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();
            var settings = new PlannerSettings { StartingHand = HandSide.Right };

            var plan7 = planner.Plan(MakeTimesMs(0, 15, 30, 45, 60, 75, 90), layout, settings);
            var m7 = new LiveCoachMatcher();
            m7.Reset(plan7, layout);
            Assert.Equal(6, m7.RealignLookaheadHits);
            m7.ObserveTimelineClock(0.090);
            var fb7 = m7.RecordRealPlayerFramePresses(new[] { plan7.Hits[6].PhysicalKey }, 0.090)[0];
            Assert.True(fb7.Matched && fb7.ExactKeyMatched);
            Assert.Equal(7, fb7.MatchedTileIndex);
            Assert.Equal(6, fb7.SkippedMissedCount);
            Assert.Equal(6, m7.RealPlayerStats.MissedRecommendedCount);
            Assert.Equal(1, m7.RealPlayerStats.ExactKeyMatchedCount);

            // Stress test: 12-hit dense burst 0..88ms (8ms step), miss first 11 hits, press exact 12th key at 88ms!
            var times12 = Enumerable.Range(0, 12).Select(i => i * 8.0).ToArray();
            var plan12 = planner.Plan(MakeTimesMs(times12), layout, settings);
            var m12 = new LiveCoachMatcher();
            m12.Reset(plan12, layout);
            m12.ObserveTimelineClock(0.088);
            var fb12 = m12.RecordRealPlayerFramePresses(new[] { plan12.Hits[11].PhysicalKey }, 0.088)[0];
            Assert.True(fb12.Matched && fb12.ExactKeyMatched);
            Assert.Equal(12, fb12.MatchedTileIndex);
            Assert.Equal(11, fb12.SkippedMissedCount);
            Assert.Equal(11, m12.RealPlayerStats.MissedRecommendedCount);
        }

        [Fact]
        public void CoachMatcher_StaleDueExact_AllowsNearlyDueFutureExact_WhilePreserving30HzFreshDueFrame()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            // 1) Round-7 Section 2 boundary: 0, 25, 51 ms (P, E, P) observed at 0, 16, 33, ms.
            //    At 50 ms, Tile 1 (0ms) is stale (<= prevClock 33ms), so pressing P 1ms early for Tile 3 matches Tile 3 (-1ms),
            //    consistent with 51ms (0ms) and 52ms (+1ms), while pressing P at 33ms still attributes to Tile 1 (+33ms).
            var settings = new PlannerSettings();
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForceHand = HandSide.Right });
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForceHand = HandSide.Left });
            settings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForceHand = HandSide.Right });

            var plan = planner.Plan(MakeTimesMs(0, 25, 51), layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.Equal(new[] { VirtualKeyCode.P, VirtualKeyCode.E, VirtualKeyCode.P }, plan.Hits.Select(h => h.PhysicalKey).ToArray());

            CoachMatchFeedback ProbeAt(double ms, params double[] priorObsMs)
            {
                var m = new LiveCoachMatcher();
                m.Reset(plan, layout);
                foreach (double t in priorObsMs)
                    m.ObserveTimelineClock(t / 1000.0);
                m.ObserveTimelineClock(ms / 1000.0);
                return m.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, ms / 1000.0)[0];
            }

            var at50 = ProbeAt(50, 0, 16, 33);
            Assert.True(at50.Matched && at50.ExactKeyMatched);
            Assert.Equal(3, at50.MatchedTileIndex);
            Assert.Equal(-1.0, at50.TimingOffsetMs, 3);
            Assert.Equal(2, at50.SkippedMissedCount);

            var at51 = ProbeAt(51, 0, 16, 33);
            Assert.True(at51.Matched && at51.ExactKeyMatched);
            Assert.Equal(3, at51.MatchedTileIndex);
            Assert.Equal(0.0, at51.TimingOffsetMs, 3);

            var at52 = ProbeAt(52, 0, 16, 33);
            Assert.True(at52.Matched && at52.ExactKeyMatched);
            Assert.Equal(3, at52.MatchedTileIndex);
            Assert.Equal(1.0, at52.TimingOffsetMs, 3);

            var at33 = ProbeAt(33, 0, 16);
            Assert.True(at33.Matched && at33.ExactKeyMatched);
            Assert.Equal(1, at33.MatchedTileIndex);
            Assert.Equal(33.0, at33.TimingOffsetMs, 3);

            // 2) Tight 30 Hz repeated-key frame: 0.1, 16.0, 38.1 ms (P, E, P) at 33.33 ms with prevClock=0.
            //    Tile 1 releases at 16.0ms (HandSwitchTogether) -> P finishes 22ms cooldown at 38.0ms -> Tile 3 reuses P.
            //    Tile 1 (0.1ms > prevClock 0ms) is freshly due this frame, so it MUST NOT be stolen by Tile 3 (4.77ms future)!
            var tightPlan = planner.Plan(MakeTimesMs(0.1, 16.0, 38.1), layout, settings);
            Assert.True(tightPlan.CanAutoExecute);
            Assert.Equal(new[] { VirtualKeyCode.P, VirtualKeyCode.E, VirtualKeyCode.P }, tightPlan.Hits.Select(h => h.PhysicalKey).ToArray());

            var mSingle = new LiveCoachMatcher();
            mSingle.Reset(tightPlan, layout);
            mSingle.ObserveTimelineClock(0.0);
            mSingle.ObserveTimelineClock(1.0 / 30.0);
            var singleFb = mSingle.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 1.0 / 30.0)[0];
            Assert.True(singleFb.Matched && singleFb.ExactKeyMatched);
            Assert.Equal(1, singleFb.MatchedTileIndex);

            var mBatch = new LiveCoachMatcher();
            mBatch.Reset(tightPlan, layout);
            mBatch.ObserveTimelineClock(0.0);
            mBatch.ObserveTimelineClock(1.0 / 30.0);
            var f1 = mBatch.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.E, VirtualKeyCode.P }, 1.0 / 30.0);
            mBatch.ObserveTimelineClock(2.0 / 30.0);
            var f2 = mBatch.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 2.0 / 30.0);
            Assert.Equal(new[] { 2, 1 }, f1.Select(f => f.MatchedTileIndex).ToArray());
            Assert.Single(f2);
            Assert.Equal(3, f2[0].MatchedTileIndex);
            Assert.Equal(3, mBatch.RealPlayerStats.ExactKeyMatchedCount);
            Assert.Equal(0, mBatch.RealPlayerStats.MissedRecommendedCount);

            // 3) Tight 2-tile same-key 30 Hz single-key frame (0.1, 37.5 ms forced P, P) at 33.33ms with prevClock=0:
            //    Only skippedGroups=1 (skipPenalty=14), so without the +40 fresh-due guard Tile 2 (22.34) would steal Tile 1 (33.23)!
            var twoSameSettings = new PlannerSettings();
            twoSameSettings.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.P });
            var twoSamePlan = planner.Plan(MakeTimesMs(0.1, 37.5), layout, twoSameSettings);
            Assert.True(twoSamePlan.CanAutoExecute);
            Assert.Equal(new[] { VirtualKeyCode.P, VirtualKeyCode.P }, twoSamePlan.Hits.Select(h => h.PhysicalKey).ToArray());

            var mTwoSame = new LiveCoachMatcher();
            mTwoSame.Reset(twoSamePlan, layout);
            mTwoSame.ObserveTimelineClock(0.0);
            mTwoSame.ObserveTimelineClock(1.0 / 30.0);
            var twoSameFb = mTwoSame.RecordRealPlayerFramePresses(new[] { VirtualKeyCode.P }, 1.0 / 30.0)[0];
            Assert.True(twoSameFb.Matched && twoSameFb.ExactKeyMatched);
            Assert.Equal(1, twoSameFb.MatchedTileIndex);
        }

        [Fact]
        public void Scheduler_NonFiniteClockAndMaxLateDispatchMs_HaltSafelyWithoutConsumingFutureEvents()
        {
            var chart = MakeTimesMs(0, 200, 400);
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings());
            Assert.True(plan.CanAutoExecute);

            // 1) NaN runtime clock after Tile #1 KeyDown MUST emergency-release held key and NOT advance NextEventIndex!
            var schedNan = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
            schedNan.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            var step0 = schedNan.Step(0.010, enforceAutoExecutableGate: true);
            Assert.Single(step0, e => e.SourceEvent.Kind == ScheduledKeyEventKind.KeyDown && e.Status == DispatchStatus.Dispatched);
            Assert.Single(schedNan.ActiveHeldKeys);
            int nextIdxBeforeNan = schedNan.NextEventIndex;

            var nanOut = schedNan.Step(double.NaN, enforceAutoExecutableGate: true);
            Assert.DoesNotContain(nanOut, e => e.Status == DispatchStatus.Dispatched);
            Assert.Contains(nanOut, e => e.Status == DispatchStatus.EmergencyReleased);
            Assert.Empty(schedNan.ActiveHeldKeys);
            Assert.Equal(nextIdxBeforeNan, schedNan.NextEventIndex);

            // 2) Infinity clocks (and non-finite actualClockSec) at start must emit zero Dispatched events and consume nothing.
            foreach (double badClock in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var s = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
                s.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
                var evs = s.Step(badClock, enforceAutoExecutableGate: true);
                Assert.DoesNotContain(evs, e => e.Status == DispatchStatus.Dispatched);
                Assert.Empty(s.ActiveHeldKeys);
                Assert.Equal(0, s.NextEventIndex);
            }

            var schedBadActual = new PlaybackSchedulerCore { MaxLateDispatchMs = 45.0 };
            schedBadActual.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
            var badActualOut = schedBadActual.Step(0.200, enforceAutoExecutableGate: true, actualClockSec: double.NaN);
            Assert.DoesNotContain(badActualOut, e => e.Status == DispatchStatus.Dispatched);
            Assert.Empty(schedBadActual.ActiveHeldKeys);
            Assert.Equal(0, schedBadActual.NextEventIndex);

            // 3) Non-finite MaxLateDispatchMs (NaN / Infinity) MUST NOT bypass late drop or dispatch expired hits!
            foreach (double badLate in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var s = new PlaybackSchedulerCore { MaxLateDispatchMs = badLate };
                s.LoadPlan(plan, startTileIndex: 1, startClockSec: 0.0);
                var evs = s.Step(1.0, enforceAutoExecutableGate: true);
                Assert.DoesNotContain(evs, e => e.Status == DispatchStatus.Dispatched);
                Assert.Empty(s.ActiveHeldKeys);
                Assert.Equal(0, s.ComputeTelemetrySummary().DispatchedKeyDowns);
            }
        }
    }
}
