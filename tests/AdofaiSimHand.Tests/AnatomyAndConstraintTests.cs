using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using Xunit;

namespace AdofaiSimHand.Tests
{
    public class AnatomyAndConstraintTests
    {
        private static ChartTimeline MakeBurstMs(double[] timesMs, double[] beats = null)
        {
            var tiles = new List<TileEvent>(timesMs.Length);
            for (int i = 0; i < timesMs.Length; i++)
            {
                tiles.Add(new TileEvent
                {
                    TileIndex = i + 1,
                    HitTime1xSec = timesMs[i] / 1000.0,
                    TileBpm = 300.0,
                    BeatNumber = beats != null ? beats[i] : i * 0.25 + 0.13 // non-integer unless supplied
                });
            }
            return new ChartTimeline
            {
                ChartName = "BurstTest",
                BaseBpm = 300.0,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 300.0)
            };
        }

        [Fact]
        public void Left8Hits_0To56ms_Fixed60msHold_NoDoublePress_LockedLeft_ReportsInfeasibleAndBlocksAutoExec()
        {
            // Benchmark from v2 review: 0, 8, 16, 24, 32, 40, 48, 56 ms; 60ms hold; no double-press; locked to Left hand!
            var chart = MakeBurstMs(new double[] { 0, 8, 16, 24, 32, 40, 48, 56 });
            var layout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            layout.AllowedActuatorPairs.Clear(); // forbid all double-press / slide pairs

            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                HoldTimeBpm = 1000.0, // 60 ms hold
                MinHoldMs = 15.0,
                AllowHoldShorteningForFeasibility = false, // strict 60 ms hold!
                EnableBeatAccentSplitting = false,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 8, ForceHand = HandSide.Left }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);

            // Single hand has at most 6 distinct actuators (Pinky, Ring, Middle, Index, Thumb, Palm).
            // At 48 ms (hit #7) and 56 ms (hit #8), all 6 actuators are still holding (60 ms > 56 ms).
            Assert.True(plan.HasInfeasibleActions);
            Assert.False(plan.CanAutoExecute);
            Assert.Contains(plan.Hits, h => !h.IsExecutable);
            Assert.NotEmpty(plan.Diagnostics);
        }

        [Fact]
        public void Left8Hits_0To56ms_Fixed60msHold_UnlockedHands_OverflowsToRightHandCleanly()
        {
            var chart = MakeBurstMs(new double[] { 0, 8, 16, 24, 32, 40, 48, 56 });
            var layout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            layout.AllowedActuatorPairs.Clear();

            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                HoldTimeBpm = 1000.0, // 60 ms
                AllowHoldShorteningForFeasibility = false,
                EnableBeatAccentSplitting = false
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.All(plan.Hits, h => Assert.True(h.IsExecutable));
            // Must spill onto Right hand to stay within single-hand 6-actuator capacity!
            Assert.Contains(plan.Hits, h => h.AssignedHand == HandSide.Right);
        }

        [Fact]
        public void Left8Hits_0To56ms_AllowHoldShortening_ShortensEarlierOrdinaryHoldsFeasibly()
        {
            var chart = MakeBurstMs(new double[] { 0, 8, 16, 24, 32, 40, 48, 56 });
            var layout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            layout.AllowedActuatorPairs.Clear();

            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                HoldTimeBpm = 1000.0,
                MinHoldMs = 15.0,
                MinKeyResetCooldownMs = 20.0,
                MinActuatorSwitchMs = 15.0,
                AllowHoldShorteningForFeasibility = true,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 8, ForceHand = HandSide.Left }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.All(plan.Hits, h => Assert.Equal(HandSide.Left, h.AssignedHand));
        }

        [Fact]
        public void Left8Hits_0To56ms_Fixed60msHold_WithExplicitAllowedDoublePressPairs_NamesExactPairsAndSucceeds()
        {
            var chart = MakeBurstMs(new double[] { 0, 8, 16, 24, 32, 40, 48, 56 });
            var layout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            layout.AllowedActuatorPairs.Clear();
            // Explicitly authorize two directed double-press pairs on LeftPalm (Caps->LShift) and LeftThumb (C->Space)
            layout.AllowedActuatorPairs.Add(new ActuatorPairRule { Actuator = ActuatorId.LeftPalm, FromSlot = 8, ToSlot = 9, Kind = ActuatorPairKind.SimultaneousDoublePress, MinTransitionMs = 0 });
            layout.AllowedActuatorPairs.Add(new ActuatorPairRule { Actuator = ActuatorId.LeftThumb, FromSlot = 10, ToSlot = 11, Kind = ActuatorPairKind.SimultaneousDoublePress, MinTransitionMs = 0 });

            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                HoldTimeBpm = 1000.0, // strict 60ms
                AllowHoldShorteningForFeasibility = false,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 8, ForceHand = HandSide.Left }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.All(plan.Hits, h => Assert.True(h.IsExecutable));
            Assert.Contains(plan.Hits, h => h.SelectionReason.Contains("SimultaneousDoublePress(LeftPalm:") || h.SelectionReason.Contains("SimultaneousDoublePress(LeftThumb:"));
        }

        [Fact]
        public void OrdinaryInterval_5To8NoteRolls_FollowModernColumnAndLegacyRowMirrored()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();

            // Verify ModernColumn 8-note mirrored sequences (Inwards)
            var leftMod = layout.GetRollSequence(HandSide.Left, 8, RollingOrder.ModernColumn, RollDirection.Inwards, adaptiveTier: true)
                .Select(i => layout.GetSlot(i).PhysicalKey).ToArray();
            var rightMod = layout.GetRollSequence(HandSide.Right, 8, RollingOrder.ModernColumn, RollDirection.Inwards, adaptiveTier: true)
                .Select(i => layout.GetSlot(i).PhysicalKey).ToArray();

            Assert.Equal(
                new[] { VirtualKeyCode.Tab, VirtualKeyCode.CapsLock, VirtualKeyCode.Alpha1, VirtualKeyCode.LeftShift, VirtualKeyCode.Alpha2, VirtualKeyCode.C, VirtualKeyCode.E, VirtualKeyCode.Space },
                leftMod);
            Assert.Equal(
                new[] { VirtualKeyCode.Backslash, VirtualKeyCode.H, VirtualKeyCode.Backspace, VirtualKeyCode.Return, VirtualKeyCode.Equals, VirtualKeyCode.Period, VirtualKeyCode.P, VirtualKeyCode.Comma },
                rightMod);

            // Verify LegacyRow 6-note Left sequence (top 4 then first 2 of bottom row)
            var leftLeg6 = layout.GetRollSequence(HandSide.Left, 6, RollingOrder.LegacyRow, RollDirection.Inwards, adaptiveTier: true)
                .Select(i => layout.GetSlot(i).PhysicalKey).ToArray();
            Assert.Equal(
                new[] { VirtualKeyCode.Tab, VirtualKeyCode.Alpha1, VirtualKeyCode.Alpha2, VirtualKeyCode.E, VirtualKeyCode.CapsLock, VirtualKeyCode.LeftShift },
                leftLeg6);
        }

        [Fact]
        public void QwertySameFinger_Q_0ms_A_10ms_NeverOverlapsLeftPinky()
        {
            var chart = MakeBurstMs(new double[] { 0, 10 });
            var layout = Key16Presets.CreateQwertyUpperMid16K();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MaxIndexBpm = 700.0,
                MinHoldMs = 15.0,
                AdaptiveTierMode = false, // even with non-adaptive ModernColumn (which starts Q -> A)
                RollingOrder = RollingOrder.ModernColumn,
                RollDirection = RollDirection.Inwards
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.True(plan.CanAutoExecute);
            Assert.Equal(2, plan.Hits.Count);
            // Hit 0 and Hit 1 MUST NOT both use LeftPinky at 0ms & 10ms!
            Assert.NotEqual(plan.Hits[0].ResolvedActuator, plan.Hits[1].ResolvedActuator);
        }

        [Fact]
        public void JipperConfigImporter_AppliesBackSequence16_ExactBottomDisplayOrder()
        {
            // JRP key16 raw storage order
            var raw = new[]
            {
                VirtualKeyCode.Tab, VirtualKeyCode.Alpha1, VirtualKeyCode.Alpha2, VirtualKeyCode.E,
                VirtualKeyCode.P, VirtualKeyCode.Equals, VirtualKeyCode.Backspace, VirtualKeyCode.Backslash,
                VirtualKeyCode.Space, VirtualKeyCode.C, VirtualKeyCode.Comma, VirtualKeyCode.Period,
                VirtualKeyCode.CapsLock, VirtualKeyCode.LeftShift, VirtualKeyCode.Return, VirtualKeyCode.H
            };

            var preview = JipperConfigImporter.BuildPreviewFromKey16Array(raw, "JRP_Test");
            Assert.True(preview.Success);
            var bottomRow = preview.PreviewLayout.Slots.Skip(8).Select(s => s.PhysicalKey).ToArray();
            Assert.Equal(
                new[] { VirtualKeyCode.CapsLock, VirtualKeyCode.LeftShift, VirtualKeyCode.C, VirtualKeyCode.Space,
                        VirtualKeyCode.Comma, VirtualKeyCode.Period, VirtualKeyCode.Return, VirtualKeyCode.H },
                bottomRow);
        }

        [Fact]
        public void Hold_0To500ms_ThreeHoldBehaviors_AndDedupWhenNextTileCoincides()
        {
            var holdOnlyChart = new ChartTimeline
            {
                ChartName = "HoldOnly",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 }
                },
                ChartFingerprint = "H1"
            };

            // 1) Normal: 0ms Press + 500ms Release, NO end tap!
            var norm = TileToActionExpander.Expand(holdOnlyChart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.Single(norm.Actions);
            Assert.True(norm.Actions[0].IsMandatoryHold);
            Assert.Equal(0.500, norm.Actions[0].MandatoryHoldEnd1xSec, 4);

            // 2) CanHitEnd (ReleaseAtEnd vs TapAtEnd): endpoint handled ONCE in both!
            var canRel = TileToActionExpander.Expand(holdOnlyChart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.CanHitEnd, CanHitEndStrategy = AllowEndTapStrategy.ReleaseAtEnd });
            Assert.Single(canRel.Actions);
            Assert.True(canRel.Actions[0].IsMandatoryHold);

            // CanHitEnd still has requireHolding == true in ADOFAI, so TapAtEnd MUST hold the start key past the end tap!
            var canTap = TileToActionExpander.Expand(holdOnlyChart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.CanHitEnd, CanHitEndStrategy = AllowEndTapStrategy.TapAtEnd });
            Assert.Equal(2, canTap.Actions.Count);
            Assert.True(canTap.Actions[0].IsMandatoryHold);
            Assert.True(canTap.Actions[0].MandatoryHoldEnd1xSec > 0.500);
            Assert.Equal(0.500, canTap.Actions[1].TargetTime1xSec, 4);
            Assert.False(canTap.Actions[1].IsMandatoryHold);
            var canTapPlan = new Human16KPlanner().Plan(holdOnlyChart, Key16Presets.CreateJipper16KJrpDefault(), new PlannerSettings(), new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.CanHitEnd, CanHitEndStrategy = AllowEndTapStrategy.TapAtEnd });
            Assert.True(canTapPlan.CanAutoExecute);
            Assert.NotEqual(canTapPlan.Hits[0].PhysicalKey, canTapPlan.Hits[1].PhysicalKey);

            // 3) NoHoldNeeded: 0ms tap + 500ms end tap!
            var noHold = TileToActionExpander.Expand(holdOnlyChart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.NoHoldNeeded });
            Assert.Equal(2, noHold.Actions.Count);
            Assert.Equal(0.0, noHold.Actions[0].TargetTime1xSec, 4);
            Assert.Equal(0.500, noHold.Actions[1].TargetTime1xSec, 4);

            // 4) NoHoldNeeded when tile #2 already lands at 500ms -> deduplicated to ONE hit at 500ms!
            var holdWithNext = new ChartTimeline
            {
                ChartName = "HoldDedup",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.500, TileBpm = 120 }
                },
                ChartFingerprint = "H2"
            };
            var deduped = TileToActionExpander.Expand(holdWithNext, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.NoHoldNeeded });
            Assert.Equal(2, deduped.Actions.Count);
            Assert.Equal(1, deduped.Actions.Count(a => System.Math.Abs(a.TargetTime1xSec - 0.500) < 0.005));

            // 5) Normal mode when tile #2 is a regular tile at hold end (500ms) -> releasing tile #1 hits tile #2 (NO duplicate KeyDown!)
            var normConsumed = TileToActionExpander.Expand(holdWithNext, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.Single(normConsumed.Actions);
            Assert.True(normConsumed.Actions[0].IsMandatoryHold);
            Assert.Equal(0.500, normConsumed.Actions[0].MandatoryHoldEnd1xSec, 4);

            // 6) Normal mode when tile #2 IS ALSO a hold (chained hold) -> releasing tile #1 does NOT hit tile #2; tile #2 gets its own HoldStart!
            var chainedHolds = new ChartTimeline
            {
                ChartName = "ChainedHolds",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.500, IsHold = true, HoldEndTime1xSec = 1.000, TileBpm = 120 },
                    new TileEvent { TileIndex = 3, HitTime1xSec = 1.000, TileBpm = 120 }
                },
                ChartFingerprint = "H3"
            };
            var normChained = TileToActionExpander.Expand(chainedHolds, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.Equal(2, normChained.Actions.Count);
            Assert.Equal(1, normChained.Actions[0].TileIndex);
            Assert.Equal(2, normChained.Actions[1].TileIndex);
            Assert.True(normChained.Actions[1].IsMandatoryHold);
        }

        [Fact]
        public void HoldEnd_FollowedByHit10msLater_NeverTruncatesHold_AndAvoidsHoldKeyAndActuator()
        {
            var chart = new ChartTimeline
            {
                ChartName = "HoldPlus10ms",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.510, TileBpm = 120 }
                },
                ChartFingerprint = "HP10"
            };

            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Left,
                MinKeyResetCooldownMs = 22.0,
                MinActuatorSwitchMs = 18.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 2, ForceHand = HandSide.Left }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.True(plan.CanAutoExecute);
            Assert.Equal(0.500, plan.Hits[0].ReleaseTimeSec, 4); // NEVER truncated!
            Assert.NotEqual(plan.Hits[0].PhysicalKey, plan.Hits[1].PhysicalKey);
            Assert.NotEqual(plan.Hits[0].ResolvedActuator, plan.Hits[1].ResolvedActuator);

            // If override specifically forces the HELD key E at 250ms or 510ms -> MUST report OVERRIDE_KEY_CONFLICT!
            settings.TileOverrides = new List<TileOverrideRule>
            {
                new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForcePhysicalKey = VirtualKeyCode.E },
                new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.E }
            };
            var conflictPlan = new Human16KPlanner().Plan(chart, layout, settings, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal });
            Assert.False(conflictPlan.CanAutoExecute);
            Assert.False(conflictPlan.Hits[1].IsExecutable);
            Assert.Contains(conflictPlan.Diagnostics, d => d.Code == "OVERRIDE_KEY_CONFLICT" && d.TileIndex == 2);
        }

        [Fact]
        public void MultitapTile_RespectsPersistenceMultiTapBehavior_NormalVsHitOnce()
        {
            var chart = new ChartTimeline
            {
                ChartName = "MultiTapTest",
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TapsNeeded = 2, TileBpm = 150 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.4, TapsNeeded = 1, TileBpm = 150 }
                },
                ChartFingerprint = "MT1"
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();

            var planNormal = planner.Plan(chart, layout, new PlannerSettings(), new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.Normal });
            Assert.Equal(3, planNormal.Hits.Count);
            Assert.Equal(planNormal.Hits[0].ChordGroupId, planNormal.Hits[1].ChordGroupId);
            Assert.NotEqual(planNormal.Hits[0].PhysicalKey, planNormal.Hits[1].PhysicalKey);
            Assert.NotEqual(planNormal.Hits[0].ResolvedActuator, planNormal.Hits[1].ResolvedActuator);

            var planHitOnce = planner.Plan(chart, layout, new PlannerSettings(), new EffectiveGameRules { MultiTapBehavior = MultiTapBehaviorMode.HitOnce });
            Assert.Equal(2, planHitOnce.Hits.Count);
        }

        [Fact]
        public void NineNoteBurst_With3x3BeatAccents_Prefers3_3_3_WhileUnaccentedPrefersBalancedSplit()
        {
            double[] times = { 0, 40, 80, 120, 160, 200, 240, 280, 320 };
            double[] accentedBeats = { 0.0, 0.333, 0.667, 1.0, 1.333, 1.667, 2.0, 2.333, 2.667 };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var planner = new Human16KPlanner();
            var settings = new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0, EnableBeatAccentSplitting = true };

            var planAccented = planner.Plan(MakeBurstMs(times, accentedBeats), layout, settings);
            var tabubSizesAccented = planAccented.Hits.GroupBy(h => h.TabubId).Select(g => g.Count()).ToArray();
            Assert.Equal(new[] { 3, 3, 3 }, tabubSizesAccented);

            var planFlat = planner.Plan(MakeBurstMs(times, null), layout, settings);
            var tabubSizesFlat = planFlat.Hits.GroupBy(h => h.TabubId).Select(g => g.Count()).ToArray();
            Assert.DoesNotContain(1, tabubSizesFlat); // no awkward 8+1 tail
            Assert.Equal(9, tabubSizesFlat.Sum());
        }

        [Fact]
        public void Asymmetric4KeyBudget_3LeftPlus1Right_IsAllowedWithoutForcing2Plus2()
        {
            // Fast 3-note Left burst + 1 Right hit using asymmetric allowed keys {1, 2, E} + {P}
            var chart = MakeBurstMs(new double[] { 0, 40, 80, 220 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var budgetCfg = new KeyBudgetConfig
            {
                ExternalModAllowedKeys = new HashSet<VirtualKeyCode>
                {
                    VirtualKeyCode.Alpha1, VirtualKeyCode.Alpha2, VirtualKeyCode.E, VirtualKeyCode.P
                },
                PracticeMaxTotalKeys = 4
            };

            var plan = new Human16KPlanner().Plan(chart, layout, new PlannerSettings { StartingHand = HandSide.Left, MaxIndexBpm = 700.0 }, null, budgetCfg);
            Assert.True(plan.CanAutoExecute);
            Assert.True(plan.DistinctKeysUsedCount <= 4);
            // Left uses 3 distinct keys (1, 2, E) and Right uses 1 key (P) => 3+1!
            Assert.Equal(3, plan.Hits.Where(h => h.AssignedHand == HandSide.Left).Select(h => h.PhysicalKey).Distinct().Count());
            Assert.Equal(VirtualKeyCode.P, plan.Hits[3].PhysicalKey);
        }

        [Fact]
        public void SendInputSafeMapping_EliminatesLockAndModifierKeysWithoutDuplicates()
        {
            var jipper = Key16Presets.CreateJipper16KJrpDefault();
            var (safe, remapped) = Key16Presets.CreateSendInputSafeMapping(jipper);

            Assert.NotEmpty(remapped);
            Assert.False(safe.HasDuplicatePhysicalKeys(out _));
            Assert.Empty(safe.GetUnsafeSendInputSlots());
            Assert.All(safe.Slots, s => Assert.True(VirtualKeyCodeInfo.TryGetScanCode(s.PhysicalKey, out _)));
        }

        [Fact]
        public void MandatoryHoldActuator_NotMaskedByShorterDoublePress_AndForbidsRollSlide()
        {
            // Tile #1: Mandatory Hold on C (slot 10, LeftThumb) from 0..2000ms.
            // Tile #2: 10ms tap on Space (slot 11, LeftThumb via SimultaneousDoublePress) ending at 70ms.
            // Tile #3: at 300ms, forced to Space (slot 11, LeftThumb only): MUST NOT think LeftThumb is free
            // just because Tile #2 released at 70ms, unless SimultaneousDoublePress applies; and RollSlide MUST NEVER apply!
            var chart = new ChartTimeline
            {
                ChartName = "HoldMaskTest",
                BaseBpm = 120,
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.000, IsHold = true, HoldEndTime1xSec = 2.000, TileBpm = 120 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.010, TileBpm = 120 },
                    new TileEvent { TileIndex = 3, HitTime1xSec = 0.300, TileBpm = 120 }
                },
                ChartFingerprint = "HMT1"
            };

            // 1) With ONLY RollSlide on LeftThumb (C->Space, restricting C to LeftThumb so no alt actuator masks it):
            //    Tile #2 forced to Space MUST FAIL because C is a mandatory hold!
            var rollOnlyLayout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            var oldSlot10 = rollOnlyLayout.Slots[10];
            rollOnlyLayout.Slots[10] = new Key16Slot
            {
                SlotIndex = oldSlot10.SlotIndex,
                DisplayRow = oldSlot10.DisplayRow,
                DisplayCol = oldSlot10.DisplayCol,
                Hand = oldSlot10.Hand,
                HandCol = oldSlot10.HandCol,
                DefaultActuator = ActuatorId.LeftThumb,
                CandidateActuators = new[] { ActuatorId.LeftThumb },
                PhysicalKey = oldSlot10.PhysicalKey,
                DisplayLabel = oldSlot10.DisplayLabel
            };
            var settingsRoll = new PlannerSettings
            {
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForcePhysicalKey = VirtualKeyCode.C },
                    new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.Space }
                }
            };
            var planRoll = new Human16KPlanner().Plan(chart, rollOnlyLayout, settingsRoll);
            Assert.False(planRoll.Hits[1].IsExecutable);
            Assert.Contains(planRoll.Diagnostics, d => d.TileIndex == 2);

            // 1b) With default Jipper 16K (C allows LeftIndex fallback): planner smartly uses LeftIndex on C to avoid preempting LeftThumb on Space!
            var planAltActuator = new Human16KPlanner().Plan(chart, Key16Presets.CreateJipper16KJrpDefault(), settingsRoll);
            Assert.True(planAltActuator.CanAutoExecute);
            Assert.Equal(ActuatorId.LeftIndex, planAltActuator.Hits[0].ResolvedActuator);
            Assert.Equal(ActuatorId.LeftThumb, planAltActuator.Hits[1].ResolvedActuator);

            // 2) If Tile #1 holds Space (LeftThumb, 0..2000ms) and Tile #2 double-presses C (LeftThumb, 10..70ms),
            // then Tile #3 forced to Space at 300ms MUST still see Tile #1 holding Space & LeftThumb -> infeasible!
            var dpLayout = Key16Presets.CreateJipper16KJrpDefault().Clone();
            dpLayout.AllowedActuatorPairs.Clear();
            dpLayout.AllowedActuatorPairs.Add(new ActuatorPairRule
            {
                Actuator = ActuatorId.LeftThumb,
                FromSlot = 11,
                ToSlot = 10,
                Kind = ActuatorPairKind.SimultaneousDoublePress,
                MinTransitionMs = 0.0
            });
            var settingsDp = new PlannerSettings
            {
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, ForcePhysicalKey = VirtualKeyCode.Space },
                    new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.C },
                    new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForcePhysicalKey = VirtualKeyCode.Space }
                }
            };
            var planDp = new Human16KPlanner().Plan(chart, dpLayout, settingsDp);
            Assert.True(planDp.Hits[0].IsExecutable);
            Assert.True(planDp.Hits[1].IsExecutable);
            Assert.False(planDp.Hits[2].IsExecutable);
        }

        [Fact]
        public void Jipper16K_RealWorld_3_7msPseudoRoll_And14KeySendInputBudget_StaysExecutable()
        {
            // Simulate rapid 3.7ms pseudo 8-note burst under SendInput safe layout where Q/W are excluded by JRP KeyLimiter (14 allowed keys)
            var chart = MakeBurstMs(new double[] { 0, 3.7, 7.4, 11.1, 14.8, 18.5, 22.2, 25.9 });
            var baseLayout = Key16Presets.CreateJipper16KJrpDefault();
            var (safeLayout, _) = Key16Presets.CreateSendInputSafeMapping(baseLayout);

            var jrpAllowed = new HashSet<VirtualKeyCode>(baseLayout.Slots.Select(s => s.PhysicalKey)); // does NOT contain Q/W!
            var budget = new KeyBudgetConfig { GameAllowedKeys = jrpAllowed, PracticeMaxTotalKeys = 16, IsAsyncInputMode = true };

            var plan = new Human16KPlanner().Plan(chart, safeLayout, new PlannerSettings { MaxIndexBpm = 700.0 }, null, budget);
            Assert.True(plan.CanAutoExecute);
            Assert.All(plan.Hits, h =>
            {
                Assert.True(h.IsExecutable);
                Assert.NotEqual(VirtualKeyCode.Q, h.PhysicalKey);
                Assert.NotEqual(VirtualKeyCode.W, h.PhysicalKey);
            });
        }

        [Fact]
        public void EnableHumanJitter_NeverReordersRapidHits_AndSyncsTarget1x()
        {
            var chart = MakeBurstMs(new double[] { 0, 3.7, 7.4, 11.1, 14.8, 18.5, 22.2, 25.9 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings
            {
                MaxIndexBpm = 700.0,
                EnableHumanJitter = true,
                JitterSigmaMs = 6.0,
                JitterSeed = 12345
            };
            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            for (int i = 1; i < plan.Hits.Count; i++)
            {
                Assert.True(plan.Hits[i].PressTimeSec > plan.Hits[i - 1].PressTimeSec);
                Assert.Equal(plan.Hits[i].PressTimeSec, plan.Hits[i].TargetTime1xSec, 6);
            }
        }

        [Fact]
        public void DoubleTapTile_WithPerHandCap1_SplitsAcrossHands_AndLockedHandReportsConflict()
        {
            // Regression for review #01: single double-tap tile + MaxKeysPerHand=1 MUST NOT throw ArgumentOutOfRangeException!
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, TileBpm = 200, TapsNeeded = 2 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.5, TileBpm = 200, TapsNeeded = 1 }
            };
            var chart = new ChartTimeline
            {
                ChartName = "DoubleTapCap1",
                BaseBpm = 200,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 200)
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();

            // Unlocked hand: splits 1 left + 1 right cleanly!
            var sUnlocked = new PlannerSettings();
            sUnlocked.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, MaxKeysPerHand = 1 });
            var pUnlocked = new Human16KPlanner().Plan(chart, layout, sUnlocked);
            Assert.True(pUnlocked.CanAutoExecute);
            Assert.Equal(3, pUnlocked.Hits.Count);
            Assert.NotEqual(pUnlocked.Hits[0].AssignedHand, pUnlocked.Hits[1].AssignedHand);

            // Locked hand + cap 1 on 2 simultaneous taps: impossible -> explicit diagnostic & CanAutoExecute == false!
            var sLocked = new PlannerSettings();
            sLocked.TileOverrides.Add(new TileOverrideRule { StartTileIndex = 1, EndTileIndex = 1, MaxKeysPerHand = 1, ForceHand = HandSide.Left });
            var pLocked = new Human16KPlanner().Plan(chart, layout, sLocked);
            Assert.False(pLocked.CanAutoExecute);
            Assert.Contains(pLocked.Diagnostics, d => d.Code == "OVERRIDE_HAND_CAP_CONFLICT");
        }

        [Fact]
        public void ForcedHand_WithPerHandCap2_OnFourHitBurst_NeverSilentlyExceedsCap()
        {
            // Regression for review #03: ForceHand=Left + MaxKeysPerHand=2 on 0,20,40,60ms must NOT allow 4 Left keys!
            var chart = MakeBurstMs(new double[] { 0, 20, 40, 60 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings();
            settings.TileOverrides.Add(new TileOverrideRule
            {
                StartTileIndex = 1,
                EndTileIndex = 4,
                ForceHand = HandSide.Left,
                MaxKeysPerHand = 2
            });

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.False(plan.CanAutoExecute);
            Assert.Contains(plan.Diagnostics, d => d.Code == "OVERRIDE_HAND_CAP_CONFLICT");
            Assert.Equal(2, plan.Hits.Count(h => h.IsExecutable));
            Assert.Equal(2, plan.Hits.Count(h => !h.IsExecutable));
        }

        [Fact]
        public void LockOriginal1x_SpeedProjection_RespectsQwertyActuatorOccupancyAndBlocksInfeasibleSpeed()
        {
            // Regression for review #04: QWERTY UpperMid 0,20,40,60,80ms projected to 2x & 3x.
            var chart = MakeBurstMs(new double[] { 0, 20, 40, 60, 80 });
            var qwerty = Key16Presets.CreateQwertyUpperMid16K();

            // 1) At 2.0x with shortening allowed: LeftRing S (0ms) must shorten release <= 22ms before W (40ms)!
            var plan2x = new Human16KPlanner().Plan(chart, qwerty, new PlannerSettings { PlaybackSpeed = 2.0, AllowHoldShorteningForFeasibility = true });
            Assert.True(plan2x.CanAutoExecute);
            var lastByAct = new Dictionary<ActuatorId, PlannedHit>();
            foreach (var h in plan2x.Hits)
            {
                if (lastByAct.TryGetValue(h.ResolvedActuator, out var prior))
                {
                    Assert.True(prior.ReleaseTimeSec <= h.PressTimeSec - 0.018 + 1e-6,
                        $"{h.ResolvedActuator}: {prior.KeyLabel} up at {prior.ReleaseTimeSec * 1000:F2}ms vs {h.KeyLabel} down at {h.PressTimeSec * 1000:F2}ms");
                }
                lastByAct[h.ResolvedActuator] = h;
            }

            // 2) At 2.0x with shortening DISABLED: S holds 60ms while W arrives at 40ms -> must block auto execution!
            var plan2xStrict = new Human16KPlanner().Plan(chart, qwerty, new PlannerSettings { PlaybackSpeed = 2.0, AllowHoldShorteningForFeasibility = false });
            Assert.False(plan2xStrict.CanAutoExecute);
            Assert.Contains(plan2xStrict.Diagnostics, d => d.Code == "SPEED_PROJECTED_ACTUATOR_CONFLICT");

            // 3) At 3.0x even with shortening enabled: 80/3 = 26.67ms < MinHold(15ms)+Switch(18ms)=33ms -> must block!
            var plan3x = new Human16KPlanner().Plan(chart, qwerty, new PlannerSettings { PlaybackSpeed = 3.0, AllowHoldShorteningForFeasibility = true });
            Assert.False(plan3x.CanAutoExecute);
            Assert.Contains(plan3x.Diagnostics, d => d.Code == "SPEED_PROJECTED_ACTUATOR_CONFLICT");
        }

        [Fact]
        public void ForcedHand_ConflictsWithOppositeHandForcedKey_ReportsConflictAndBlocksAutoExec()
        {
            // Regression for Round-3 #3: ForceHand=Left + ForcePhysicalKey=P (Right) MUST NOT succeed!
            var chart = MakeBurstMs(new double[] { 0, 500 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings();
            settings.TileOverrides.Add(new TileOverrideRule
            {
                StartTileIndex = 1,
                EndTileIndex = 1,
                ForceHand = HandSide.Left,
                ForcePhysicalKey = VirtualKeyCode.P
            });

            var plan = new Human16KPlanner().Plan(chart, layout, settings);
            Assert.False(plan.CanAutoExecute);
            Assert.False(plan.Hits[0].IsExecutable);
            Assert.Contains(plan.Diagnostics, d => d.Code == "OVERRIDE_KEY_HAND_CONFLICT" && d.TileIndex == 1);
        }

        [Fact]
        public void HoldEndOnMultitapTile_HitOnceConsumesCompletely_NormalCreditsOneTap()
        {
            // Verified against ADOFAI scrPlanet.SwitchChosen IL: hold release triggers Hit() -> tapsOnThisFloor++.
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.0, IsHold = true, HoldEndTime1xSec = 0.500, TileBpm = 120 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.500, TileBpm = 120, BeatNumber = 1.0, TapsNeeded = 2 }
            };
            var chart = new ChartTimeline { BaseBpm = 120, Tiles = tiles, ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 120) };

            // HitOnce: hold release alone consumes the entire tile (1 action total, no extra KeyDown at 500ms)
            var expHitOnce = TileToActionExpander.Expand(chart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal, MultiTapBehavior = MultiTapBehaviorMode.HitOnce });
            Assert.Single(expHitOnce.Actions);
            Assert.True(expHitOnce.Actions[0].IsMandatoryHold);

            // Normal: hold release supplies 1 tap, leaving 1 additional tap at 500ms (2 actions total, NOT 3)
            var expNormal = TileToActionExpander.Expand(chart, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal, MultiTapBehavior = MultiTapBehaviorMode.Normal });
            Assert.Equal(2, expNormal.Actions.Count);
            Assert.Equal(1, expNormal.Actions[0].TileIndex);
            Assert.Equal(2, expNormal.Actions[1].TileIndex);
        }

        [Fact]
        public void TwoKeyBudget_DownstreamForcedHandBurst_PreservesSecondKeySlotAndMonotonicity()
        {
            // Regression for 2-key greedy trap:
            // StartingHand=Right, PracticeMaxTotalKeys=2, tiles at 0, 200, 500, 520 ms with Tiles 3..4 forced Right.
            // Tile 2 (200ms, unlocked) MUST NOT greedily burn the 2nd key slot on Left E; reusing Right P yields
            // a legal 2-key plan (P, P, =, P) matching the plan when Tile 2 is also forced Right (monotonicity).
            var chart = MakeBurstMs(new double[] { 0, 200, 500, 520 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var budgetCfg = new KeyBudgetConfig { PracticeMaxTotalKeys = 2 };

            var settingsUnlockedMiddle = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 4, ForceHand = HandSide.Right }
                }
            };
            var planUnlockedMiddle = new Human16KPlanner().Plan(chart, layout, settingsUnlockedMiddle, null, budgetCfg);

            Assert.True(planUnlockedMiddle.CanAutoExecute);
            Assert.Empty(planUnlockedMiddle.Diagnostics);
            Assert.Equal(2, planUnlockedMiddle.DistinctKeysUsedCount);
            Assert.All(planUnlockedMiddle.Hits, h => Assert.True(h.IsExecutable));
            Assert.Equal(
                new[] { VirtualKeyCode.P, VirtualKeyCode.P, VirtualKeyCode.Equals, VirtualKeyCode.P },
                planUnlockedMiddle.Hits.Select(h => h.PhysicalKey).ToArray());
            Assert.Equal(HandSide.Right, planUnlockedMiddle.Hits[2].AssignedHand);
            Assert.Equal(HandSide.Right, planUnlockedMiddle.Hits[3].AssignedHand);

            // Monotonicity check: tightening Tile 2 with ForceHand=Right produces the exact same legal 2-key plan.
            var settingsLockedMiddle = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 4, ForceHand = HandSide.Right }
                }
            };
            var planLockedMiddle = new Human16KPlanner().Plan(chart, layout, settingsLockedMiddle, null, budgetCfg);

            Assert.True(planLockedMiddle.CanAutoExecute);
            Assert.Equal(2, planLockedMiddle.DistinctKeysUsedCount);
            Assert.Equal(
                planLockedMiddle.Hits.Select(h => h.PhysicalKey).ToArray(),
                planUnlockedMiddle.Hits.Select(h => h.PhysicalKey).ToArray());
        }

        [Fact]
        public void TwoKeyBudget_DownstreamForcedPhysicalKey_ReservesBudgetSlotInsteadOfGreedilyExhausting()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var budgetCfg = new KeyBudgetConfig { PracticeMaxTotalKeys = 2 };

            // 1) Single downstream ForcePhysicalKey (Backslash on Tile 3): Tile 2 must reuse Right P instead of burning slot 2 on Left E.
            var chartSingle = MakeBurstMs(new double[] { 0, 200, 500 });
            var settingsSingle = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForcePhysicalKey = VirtualKeyCode.Backslash }
                }
            };
            var planSingle = new Human16KPlanner().Plan(chartSingle, layout, settingsSingle, null, budgetCfg);

            Assert.True(planSingle.CanAutoExecute);
            Assert.Empty(planSingle.Diagnostics);
            Assert.Equal(2, planSingle.DistinctKeysUsedCount);
            Assert.Equal(
                new[] { VirtualKeyCode.P, VirtualKeyCode.P, VirtualKeyCode.Backslash },
                planSingle.Hits.Select(h => h.PhysicalKey).ToArray());

            // 2) Two downstream ForcePhysicalKeys (Alpha1 on Tile 2, Backslash on Tile 3) fully occupy the 2-key budget:
            // even unlocked Tile 1 must pick from the reserved forced keys (Backslash on Right) rather than spending a slot on P.
            var chartDual = MakeBurstMs(new double[] { 0, 200, 400 });
            var settingsDual = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 2, EndTileIndex = 2, ForcePhysicalKey = VirtualKeyCode.Alpha1 },
                    new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 3, ForcePhysicalKey = VirtualKeyCode.Backslash }
                }
            };
            var planDual = new Human16KPlanner().Plan(chartDual, layout, settingsDual, null, budgetCfg);

            Assert.True(planDual.CanAutoExecute);
            Assert.Empty(planDual.Diagnostics);
            Assert.Equal(2, planDual.DistinctKeysUsedCount);
            Assert.Equal(
                new[] { VirtualKeyCode.Backslash, VirtualKeyCode.Alpha1, VirtualKeyCode.Backslash },
                planDual.Hits.Select(h => h.PhysicalKey).ToArray());
        }

        [Fact]
        public void TwoKeyBudget_DownstreamForcedHandWithMandatoryHoldOverlap_ReservesTwoKeysForLockedHand()
        {
            // Tile 3 is a MandatoryHold (500..1000ms) overlapping Tile 4 (550ms) inside a ForceHand=Right override.
            // Without the hold, 50ms >= 37ms would need only 1 key; with the hold, Right needs 2 keys under 2-key budget.
            var tiles = new[]
            {
                new TileEvent { TileIndex = 1, HitTime1xSec = 0.000, TileBpm = 300.0, BeatNumber = 0.13 },
                new TileEvent { TileIndex = 2, HitTime1xSec = 0.200, TileBpm = 300.0, BeatNumber = 0.38 },
                new TileEvent { TileIndex = 3, HitTime1xSec = 0.500, IsHold = true, HoldEndTime1xSec = 1.000, TileBpm = 300.0, BeatNumber = 0.63 },
                new TileEvent { TileIndex = 4, HitTime1xSec = 0.550, TileBpm = 300.0, BeatNumber = 0.88 }
            };
            var chart = new ChartTimeline
            {
                ChartName = "TwoKeyHoldReserve",
                BaseBpm = 300.0,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, 300.0)
            };
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var budgetCfg = new KeyBudgetConfig { PracticeMaxTotalKeys = 2 };
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                MaxIndexBpm = 700.0,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 3, EndTileIndex = 4, ForceHand = HandSide.Right }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings, new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal }, budgetCfg);

            Assert.True(plan.CanAutoExecute);
            Assert.Empty(plan.Diagnostics);
            Assert.Equal(2, plan.DistinctKeysUsedCount);
            Assert.Equal(1.000, plan.Hits[2].ReleaseTimeSec, 4);
            Assert.Equal(HandSide.Right, plan.Hits[2].AssignedHand);
            Assert.Equal(HandSide.Right, plan.Hits[3].AssignedHand);
            Assert.NotEqual(plan.Hits[2].PhysicalKey, plan.Hits[3].PhysicalKey);
        }

        [Fact]
        public void TwoKeyBudget_OnlyLastTileForcedRight_AvoidsCooldownPreemptionAndStaysExecutable()
        {
            // Round 5 regression: Jipper 16K, StartingHand=Right, PracticeMaxTotalKeys=2, times 0/200/500/520ms.
            // Only Tile 4 (520ms) is forced Right. Tile 3 (500ms, unlocked) MUST yield P and use Left E so P is
            // free for Tile 4 without adding a 3rd key or relaxing key cooldown!
            var chart = MakeBurstMs(new double[] { 0, 200, 500, 520 });
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var budgetCfg = new KeyBudgetConfig { PracticeMaxTotalKeys = 2 };
            var settings = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 4, EndTileIndex = 4, ForceHand = HandSide.Right }
                }
            };

            var plan = new Human16KPlanner().Plan(chart, layout, settings, new EffectiveGameRules(), budgetCfg);

            Assert.True(plan.CanAutoExecute);
            Assert.Empty(plan.Diagnostics);
            Assert.Equal(2, plan.DistinctKeysUsedCount);
            Assert.Equal(HandSide.Left, plan.Hits[2].AssignedHand);
            Assert.Equal(HandSide.Right, plan.Hits[3].AssignedHand);
            Assert.Equal(
                new[] { VirtualKeyCode.P, VirtualKeyCode.E, VirtualKeyCode.E, VirtualKeyCode.P },
                plan.Hits.Select(h => h.PhysicalKey).ToArray());

            // Verify zero cooldown violations on every repeated key
            var lastReleaseByKey = new Dictionary<VirtualKeyCode, double>();
            foreach (var h in plan.Hits)
            {
                if (lastReleaseByKey.TryGetValue(h.PhysicalKey, out double prevRel))
                    Assert.True(h.PressTimeSec >= prevRel + (settings.MinKeyResetCooldownMs / 1000.0) - 1e-6);
                lastReleaseByKey[h.PhysicalKey] = h.ReleaseTimeSec;
            }

            // Also verify direct ForcePhysicalKey preemption avoidance with AllowHoldShorteningForFeasibility=false
            var chartNoShorten = MakeBurstMs(new double[] { 0, 200, 480, 520 });
            var settingsNoShorten = new PlannerSettings
            {
                StartingHand = HandSide.Right,
                AllowHoldShorteningForFeasibility = false,
                TileOverrides = new List<TileOverrideRule>
                {
                    new TileOverrideRule { StartTileIndex = 4, EndTileIndex = 4, ForcePhysicalKey = VirtualKeyCode.P }
                }
            };
            var planNoShorten = new Human16KPlanner().Plan(chartNoShorten, layout, settingsNoShorten, new EffectiveGameRules(), budgetCfg);
            Assert.True(planNoShorten.CanAutoExecute);
            Assert.Equal(2, planNoShorten.DistinctKeysUsedCount);
            Assert.Equal(VirtualKeyCode.E, planNoShorten.Hits[2].PhysicalKey);
            Assert.Equal(VirtualKeyCode.P, planNoShorten.Hits[3].PhysicalKey);
        }

        private static void AssertValidBudgetAndLocks(FingeringPlan plan, double[] timesMs, string lockMask, int cap, double minHoldMs = 15.0, double cooldownMs = 22.0)
        {
            Assert.True(plan.CanAutoExecute, $"Expected feasible plan for [{string.Join(",", timesMs)}] locks={lockMask} cap={cap}");
            Assert.Empty(plan.Diagnostics);
            Assert.Equal(timesMs.Length, plan.Hits.Count);
            Assert.All(plan.Hits, h => Assert.True(h.IsExecutable));
            Assert.True(plan.Hits.Select(h => h.PhysicalKey).Distinct().Count() <= cap);
            Assert.Equal(plan.Hits.Select(h => h.PhysicalKey).Distinct().Count(), plan.DistinctKeysUsedCount);

            for (int i = 0; i < timesMs.Length; i++)
            {
                var h = plan.Hits[i];
                if (lockMask[i] == 'L') Assert.Equal(HandSide.Left, h.AssignedHand);
                else if (lockMask[i] == 'R') Assert.Equal(HandSide.Right, h.AssignedHand);

                Assert.True(System.Math.Abs(h.PressTimeSec * 1000.0 - timesMs[i]) < 0.01);
                Assert.True((h.ReleaseTimeSec - h.PressTimeSec) * 1000.0 >= minHoldMs - 0.01);

                for (int j = 0; j < i; j++)
                {
                    if (plan.Hits[j].PhysicalKey == h.PhysicalKey)
                        Assert.True((h.PressTimeSec - plan.Hits[j].ReleaseTimeSec) * 1000.0 >= cooldownMs - 0.01);
                }
            }
        }

        private static FingeringPlan PlanWithMask(double[] timesMs, string lockMask, HandSide startHand, int cap)
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var settings = new PlannerSettings { StartingHand = startHand };
            for (int i = 0; i < lockMask.Length; i++)
            {
                if (lockMask[i] == 'L' || lockMask[i] == 'R')
                {
                    settings.TileOverrides.Add(new TileOverrideRule
                    {
                        StartTileIndex = i + 1,
                        EndTileIndex = i + 1,
                        ForceHand = lockMask[i] == 'L' ? HandSide.Left : HandSide.Right
                    });
                }
            }
            return new Human16KPlanner().Plan(
                MakeBurstMs(timesMs),
                layout,
                settings,
                new EffectiveGameRules(),
                new KeyBudgetConfig { PracticeMaxTotalKeys = cap });
        }

        [Fact]
        public void Round7WitnessFamilies_TwoKeyAndThreeKeyPracticeBudget_AllFeasibleAndGenuinelyInfeasibleStillBlocked()
        {
            // Family 2K-C: 0,200,220,240 ...L (cap=2, Right start) -> preserves StartingHand with P E P E
            double[] t2kc = { 0, 200, 220, 240 };
            var p2kc = PlanWithMask(t2kc, "...L", HandSide.Right, 2);
            AssertValidBudgetAndLocks(p2kc, t2kc, "...L", 2);
            Assert.Equal(
                new[] { VirtualKeyCode.P, VirtualKeyCode.E, VirtualKeyCode.P, VirtualKeyCode.E },
                p2kc.Hits.Select(h => h.PhysicalKey).ToArray());

            // Family 3K: 0,10,20,38 ...L (cap=3, Right start; StartingHand is preference, Tile 4 Left lock is hard)
            double[] t3k = { 0, 10, 20, 38 };
            foreach (string mask in new[] { "...L", "..LL", ".R.L", "..RL", ".L.L" })
            {
                var p3k = PlanWithMask(t3k, mask, HandSide.Right, 3);
                AssertValidBudgetAndLocks(p3k, t3k, mask, 3);
            }

            // Family 2K-B (including all 4 regressions from 71b5309): 0,20,40,60 & 0,40,60,80 with L..L and R..R
            foreach (var times in new[] { new double[] { 0, 20, 40, 60 }, new double[] { 0, 40, 60, 80 } })
            {
                foreach (string mask in new[] { "L..L", "R..R" })
                {
                    foreach (var start in new[] { HandSide.Right, HandSide.Left })
                    {
                        var p = PlanWithMask(times, mask, start, 2);
                        AssertValidBudgetAndLocks(p, times, mask, 2);
                    }
                }
            }

            // Family 2K-A: ..L., ..LR, ..LL with 0,20,40,60 and 0,20,40,140
            foreach (var times in new[] { new double[] { 0, 20, 40, 60 }, new double[] { 0, 20, 40, 140 } })
            {
                foreach (string mask in new[] { "..L.", "..LR", "..LL" })
                {
                    var p = PlanWithMask(times, mask, HandSide.Right, 2);
                    AssertValidBudgetAndLocks(p, times, mask, 2);
                }
            }

            // Genuinely infeasible negative controls MUST remain blocked (CanAutoExecute == false)!
            var infeas2k = PlanWithMask(new double[] { 0, 10, 20, 30 }, "....", HandSide.Right, 2);
            Assert.False(infeas2k.CanAutoExecute);
            Assert.NotEmpty(infeas2k.Diagnostics);

            var infeas3k = PlanWithMask(new double[] { 0, 10, 20, 36 }, "...L", HandSide.Right, 3);
            Assert.False(infeas3k.CanAutoExecute);
            Assert.NotEmpty(infeas3k.Diagnostics);

            var infeas1k = PlanWithMask(new double[] { 0, 20, 40, 60 }, "LR..", HandSide.Right, 1);
            Assert.False(infeas1k.CanAutoExecute);
            Assert.NotEmpty(infeas1k.Diagnostics);
        }

        [Fact]
        public void ShortMandatoryHold_At2xSpeed_KeepsMonotonicTargetTime1xSecAndPreservesChartHoldEnd1xSec()
        {
            var layout = Key16Presets.CreateJipper16KJrpDefault();
            var rules = new EffectiveGameRules { HoldBehavior = HoldBehaviorMode.Normal };

            // Case 1: 0..20ms hold + 25ms tap at 2.0x with MinHoldMs=15ms (both LockOriginal1x and ReplanForCurrentSpeed)
            var shortHold20 = new ChartTimeline
            {
                ChartName = "ShortHold20",
                BaseBpm = 200,
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.000, IsHold = true, HoldEndTime1xSec = 0.020, TileBpm = 200 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.020, TileBpm = 200 },
                    new TileEvent { TileIndex = 3, HitTime1xSec = 0.025, TileBpm = 200 }
                },
                ChartFingerprint = "SH20"
            };

            foreach (var mode in new[] { SpeedPlanningMode.LockOriginal1x, SpeedPlanningMode.ReplanForCurrentSpeed })
            {
                var settings = new PlannerSettings
                {
                    SpeedMode = mode,
                    PlaybackSpeed = 2.0,
                    MinHoldMs = 15.0,
                    MaxHoldMs = 90.0
                };
                var plan = new Human16KPlanner().Plan(shortHold20, layout, settings, rules);

                Assert.True(plan.CanAutoExecute);
                Assert.Equal(2, plan.Hits.Count);
                Assert.True(plan.Hits[0].IsMandatoryHold);
                Assert.Equal(0.015, plan.Hits[0].ReleaseTimeSec, 6);
                Assert.Equal(0.030, plan.Hits[0].ReleaseTime1xSec, 6);
                Assert.Equal(0.020, plan.Hits[0].ChartHoldEnd1xSec.Value, 6);
                Assert.Null(plan.Hits[1].ChartHoldEnd1xSec);

                double prevSec = double.NegativeInfinity;
                double prev1x = double.NegativeInfinity;
                foreach (var ev in plan.Events)
                {
                    Assert.True(ev.TargetTimeSec >= prevSec - 1e-9);
                    Assert.True(ev.TargetTime1xSec >= prev1x - 1e-9);
                    Assert.Equal(ev.TargetTimeSec * 2.0, ev.TargetTime1xSec, 6);
                    if (ev.IsMandatoryHold)
                        Assert.Equal(0.020, ev.ChartHoldEnd1xSec.Value, 6);
                    else
                        Assert.Null(ev.ChartHoldEnd1xSec);
                    prevSec = ev.TargetTimeSec;
                    prev1x = ev.TargetTime1xSec;
                }
            }

            // Case 2: 0..60ms hold + 70ms tap at 2.0x with MinHoldMs=40ms (both modes)
            var shortHold60 = new ChartTimeline
            {
                ChartName = "ShortHold60",
                BaseBpm = 200,
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.000, IsHold = true, HoldEndTime1xSec = 0.060, TileBpm = 200 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.060, TileBpm = 200 },
                    new TileEvent { TileIndex = 3, HitTime1xSec = 0.070, TileBpm = 200 }
                },
                ChartFingerprint = "SH60"
            };

            foreach (var mode in new[] { SpeedPlanningMode.LockOriginal1x, SpeedPlanningMode.ReplanForCurrentSpeed })
            {
                var settings = new PlannerSettings
                {
                    SpeedMode = mode,
                    PlaybackSpeed = 2.0,
                    MinHoldMs = 40.0,
                    MaxHoldMs = 90.0
                };
                var plan = new Human16KPlanner().Plan(shortHold60, layout, settings, rules);

                Assert.True(plan.CanAutoExecute);
                Assert.Equal(0.040, plan.Hits[0].ReleaseTimeSec, 6);
                Assert.Equal(0.080, plan.Hits[0].ReleaseTime1xSec, 6);
                Assert.Equal(0.060, plan.Hits[0].ChartHoldEnd1xSec.Value, 6);

                double prev1x = double.NegativeInfinity;
                foreach (var ev in plan.Events)
                {
                    Assert.True(ev.TargetTime1xSec >= prev1x - 1e-9);
                    Assert.Equal(ev.TargetTimeSec * 2.0, ev.TargetTime1xSec, 6);
                    prev1x = ev.TargetTime1xSec;
                }
            }

            // Case 3: LockOriginal1x 1.0x clamping (0..10ms hold with MinHoldMs=15ms) must NOT leak into 0.5x projection!
            var ultraShortHold = new ChartTimeline
            {
                ChartName = "UltraShortHold10",
                BaseBpm = 200,
                Tiles = new[]
                {
                    new TileEvent { TileIndex = 1, HitTime1xSec = 0.000, IsHold = true, HoldEndTime1xSec = 0.010, TileBpm = 200 },
                    new TileEvent { TileIndex = 2, HitTime1xSec = 0.010, TileBpm = 200 }
                },
                ChartFingerprint = "USH10"
            };
            var sharedPlanner = new Human16KPlanner();
            var p1x = sharedPlanner.Plan(ultraShortHold, layout, new PlannerSettings { SpeedMode = SpeedPlanningMode.LockOriginal1x, PlaybackSpeed = 1.0, MinHoldMs = 15.0 }, rules);
            var pHalf = sharedPlanner.Plan(ultraShortHold, layout, new PlannerSettings { SpeedMode = SpeedPlanningMode.LockOriginal1x, PlaybackSpeed = 0.5, MinHoldMs = 15.0 }, rules);

            Assert.Equal(0.015, p1x.Hits[0].ReleaseTimeSec, 6);
            Assert.Equal(0.015, p1x.Hits[0].ReleaseTime1xSec, 6);
            Assert.Equal(0.010, p1x.Hits[0].ChartHoldEnd1xSec.Value, 6);
            // At 0.5x, chart hold tail 0.010 / 0.5 = 0.020s (> 0.015s MinHold), NOT 0.015 / 0.5 = 0.030s!
            Assert.Equal(0.020, pHalf.Hits[0].ReleaseTimeSec, 6);
            Assert.Equal(0.010, pHalf.Hits[0].ReleaseTime1xSec, 6);
            Assert.Equal(0.010, pHalf.Hits[0].ChartHoldEnd1xSec.Value, 6);

            // Case 4: ReplanForCurrentSpeed at 0.5x with shortened ordinary key has zero +0.005 inflation on ReleaseTime1xSec
            var tightHalfChart = MakeBurstMs(new double[] { 0, 8 }); // at 0.5x => 0ms and 16ms real; 1-key cap forces Tile 1 shortened to 8ms real (= 4ms 1x < 5ms!)
            var pShortenedHalf = new Human16KPlanner().Plan(
                tightHalfChart,
                layout,
                new PlannerSettings
                {
                    SpeedMode = SpeedPlanningMode.ReplanForCurrentSpeed,
                    PlaybackSpeed = 0.5,
                    MinHoldMs = 8.0,
                    MinKeyResetCooldownMs = 8.0,
                    MinActuatorSwitchMs = 8.0,
                    AllowHoldShorteningForFeasibility = true
                },
                rules,
                new KeyBudgetConfig { PracticeMaxTotalKeys = 1 });

            Assert.True(pShortenedHalf.CanAutoExecute);
            Assert.Equal(0.008, pShortenedHalf.Hits[0].ReleaseTimeSec, 6);
            Assert.Equal(0.004, pShortenedHalf.Hits[0].ReleaseTime1xSec, 6); // 4ms, NOT 5ms!
            double prevHalf1x = double.NegativeInfinity;
            foreach (var ev in pShortenedHalf.Events)
            {
                Assert.True(ev.TargetTime1xSec >= prevHalf1x - 1e-9);
                Assert.Equal(ev.TargetTimeSec * 0.5, ev.TargetTime1xSec, 6);
                prevHalf1x = ev.TargetTime1xSec;
            }
        }
    }
}
