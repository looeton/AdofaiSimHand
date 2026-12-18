using System;
using System.Collections.Generic;
using System.Reflection;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using UnityEngine;

namespace AdofaiSimHand.Mod.Game
{
    public sealed class LiveChartContext
    {
        public ChartTimeline Timeline { get; init; }
        public EffectiveGameRules GameRules { get; init; }
        public KeyBudgetConfig KeyBudgetConfig { get; init; }
        public double CurrentPlaybackSpeed { get; init; }
        public bool IsAsyncInputActive { get; init; }
        public string LevelIdentifier { get; init; }
        public string KeyLimiterSource { get; init; }
    }

    /// <summary>
    /// Reads the live ADOFAI chart timeline directly from scrLevelMaker.listFloors, scrConductor,
    /// Persistence (HoldBehavior & MultitapTileBehavior), and external mod limits (AdofaiTweaks KeyLimiter).
    /// Confirmed via IL audit:
    /// - scrFloor.entryTime is in 1.0x song-timeline seconds;
    /// - scrConductor.song.pitch is the exact playback speed multiplier;
    /// - scrConductor.songposition_minusi advances in 1.0x song-timeline seconds, so real elapsed time is songposition_minusi / pitch.
    /// </summary>
    public static class LiveChartExtractor
    {
        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public static double GetCurrentPlaybackSpeed()
        {
            try
            {
                var cond = ADOBase.conductor;
                if (cond != null && cond.song != null && IsFinite(cond.song.pitch) && cond.song.pitch > 0.05f)
                    return cond.song.pitch;
                if (GCS.speedTrialMode && IsFinite(GCS.currentSpeedTrial) && GCS.currentSpeedTrial > 0.05f)
                    return GCS.currentSpeedTrial;
                if (IsFinite(GCS.practiceSpeed) && GCS.practiceSpeed > 0.05f)
                    return GCS.practiceSpeed;
            }
            catch { }
            return 1.0;
        }

        /// <summary>
        /// Computes the EXACT current-frame 1.0x song position (equivalent to scrConductor.songposition_minusi),
        /// using cond.dspTime directly when available because scrConductor.Update() invokes scrController.UpdateInput()
        /// AFTER updating cond.dspTime but BEFORE updating cond.songposition_minusi (which would otherwise lag 1 full frame!).
        /// </summary>
        public static double GetLiveSongPosition1xSec()
        {
            var cond = ADOBase.conductor;
            if (cond == null) return 0.0;
            try
            {
                if (!GCS.d_oldConductor && !GCS.d_webglConductor && cond.hasSongStarted && cond.song != null &&
                    IsFinite(cond.dspTime) && cond.dspTime > 0.0 &&
                    IsFinite(cond.dspTimeSong) && IsFinite(scrConductor.calibration_i) && IsFinite(cond.addoffset))
                {
                    double pitch = (IsFinite(cond.song.pitch) && cond.song.pitch > 0.05f) ? cond.song.pitch : 1.0;
                    double livePos = (cond.dspTime - cond.dspTimeSong - scrConductor.calibration_i) * pitch - cond.addoffset;
                    if (IsFinite(livePos))
                        return livePos;
                }
            }
            catch { }
            return IsFinite(cond.songposition_minusi) ? cond.songposition_minusi : double.NaN;
        }

        /// <summary>
        /// Returns the current clock in projected real-playback seconds (matching PlannedHit.PressTimeSec = TargetTime1xSec / speed).
        /// Verified against scrConductor.Update IL: songposition_minusi is in 1.0x song seconds; dividing by song.pitch maps cleanly
        /// without double-scaling!
        /// </summary>
        public static double GetCurrentProjectedClockSec(double playbackSpeed)
        {
            if (!IsFinite(playbackSpeed))
                return double.NaN;
            double speed = playbackSpeed > 0.05 ? playbackSpeed : 1.0;
            double pos1x = GetLiveSongPosition1xSec();
            if (!IsFinite(pos1x))
                return double.NaN;
            double projected = pos1x / speed;
            return IsFinite(projected) ? projected : double.NaN;
        }

        public static LiveChartContext TryExtractCurrent(ModSettings settings)
        {
            var lm = ADOBase.lm;
            var cond = ADOBase.conductor;
            if (lm == null || lm.listFloors == null || lm.listFloors.Count <= 1 || cond == null)
                return null;

            double baseBpm = IsFinite(cond.bpm) && cond.bpm > 1e-3f ? cond.bpm : 120.0;
            double playbackSpeed = GetCurrentPlaybackSpeed();
            var floors = lm.listFloors;

            // Readiness guard: CalculateFloorEntryTimes() runs AFTER MakeLevel() (in ApplyEventsToFloors / WaitForStartCo).
            // Never build a bogus all-zero-timestamp plan before entryTime has actually been computed!
            if (floors.Count > 2)
            {
                double firstEntry = floors[1] != null && IsFinite(floors[1].entryTime) ? floors[1].entryTime : 0.0;
                double lastEntry = floors[floors.Count - 1] != null && IsFinite(floors[floors.Count - 1].entryTime) ? floors[floors.Count - 1].entryTime : 0.0;
                if (lastEntry <= firstEntry + 1e-4)
                    return null;
            }

            var tiles = new List<TileEvent>(floors.Count);
            double beatAccum = 0.0;

            // Floor 0 is the starting tile before the first hit; hittable progression starts at index 1.
            for (int i = 1; i < floors.Count; i++)
            {
                var f = floors[i];
                if (f == null || f.freeroamRemoved) continue;
                if (!IsFinite(f.entryTime)) continue;

                double tileBpm = baseBpm * (IsFinite(f.speed) && f.speed > 1e-4f ? f.speed : 1.0);
                double hitTime1x = f.entryTime;
                double prevTime1x = i > 0 && floors[i - 1] != null && IsFinite(floors[i - 1].entryTime) ? floors[i - 1].entryTime : 0.0;
                double dt1x = Math.Max(0.0, hitTime1x - prevTime1x);
                beatAccum += dt1x * tileBpm / 60.0;
                double beatVal = IsFinite(f.entryBeat) && f.entryBeat >= 0.0 ? f.entryBeat : beatAccum;

                // Verified from scrFloor..ctor & scrPlayer.UpdateHoldBehavior IL:
                // non-hold tiles have holdLength == -1; ANY holdLength >= 0 (including 0!) is a real Hold tile,
                // and its exact completion endpoint (perc == 1.0) is f.nextfloor.entryTime!
                bool isHold = f.holdLength >= 0;
                double holdEnd1x = hitTime1x;
                if (isHold)
                {
                    if (f.nextfloor != null && f.nextfloor.entryTime > hitTime1x + 1e-4)
                    {
                        holdEnd1x = f.nextfloor.entryTime;
                    }
                    else
                    {
                        double beatSec = 60.0 / Math.Max(1e-3, tileBpm);
                        holdEnd1x = hitTime1x + (f.holdLength * 2.0 + 1.0) * beatSec;
                    }
                }

                tiles.Add(new TileEvent
                {
                    TileIndex = f.seqID,
                    HitTime1xSec = hitTime1x,
                    TileBpm = tileBpm,
                    AngleDeg = f.angleLength * (180.0 / Math.PI),
                    BeatNumber = beatVal,
                    IsMidspin = f.midSpin,
                    IsAutoPlay = f.auto || f.shouldBeAutoPlayed,
                    IsFreeRoam = f.freeroam,
                    IsHold = isHold,
                    HoldEndTime1xSec = holdEnd1x,
                    NumPlanets = f.numPlanets > 0 ? f.numPlanets : 2,
                    TapsNeeded = f.tapsNeeded > 0 ? f.tapsNeeded : 1
                });
            }

            string chartName = !string.IsNullOrWhiteSpace(ADOBase.currentLevel)
                ? ADOBase.currentLevel
                : (!string.IsNullOrWhiteSpace(GCS.internalLevelName) ? GCS.internalLevelName : ADOBase.sceneName);

            var timeline = new ChartTimeline
            {
                ChartName = chartName ?? "CurrentLevel",
                BaseBpm = baseBpm,
                SongOffsetSec = cond.addoffset,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, baseBpm)
            };

            var gameRules = new EffectiveGameRules
            {
                HoldBehavior = (HoldBehaviorMode)(int)Persistence.holdBehavior,
                CanHitEndStrategy = settings.CanHitEndStrategy,
                MultiTapBehavior = (MultiTapBehaviorMode)(int)Persistence.multiTapTileBehavior
            };

            bool isAsync = false;
            try { isAsync = AsyncInputManager.isActive; } catch { }

            var gameAllowedKeys = TryReadGameAndJrpKeyLimit(isAsync, out string keyLimitSource);
            var extKeys = TryReadAdofaiTweaksKeyLimit(isAsync);
            if (extKeys != null && extKeys.Count > 0)
                keyLimitSource += $"+AdofaiTweaks({extKeys.Count})";
            int effectiveMaxPractice = settings.PracticeMaxTotalKeys;

            // Respect vanilla key limiter ceiling if enabled on controller
            var ctrl = ADOBase.controller;
            if (ctrl != null && RDInput.useKeyLimiter && !ctrl.unlockKeyLimiter && GCS.MAXIMUM_ALLOWED_KEYS > 0)
            {
                int vanillaMax = GCS.MAXIMUM_ALLOWED_KEYS;
                if (effectiveMaxPractice <= 0 || vanillaMax < effectiveMaxPractice)
                    effectiveMaxPractice = vanillaMax;
            }

            var budgetCfg = new KeyBudgetConfig
            {
                GameAllowedKeys = gameAllowedKeys,
                ExternalModAllowedKeys = extKeys,
                PracticeMaxTotalKeys = effectiveMaxPractice,
                IsAsyncInputMode = isAsync
            };

            return new LiveChartContext
            {
                Timeline = timeline,
                GameRules = gameRules,
                KeyBudgetConfig = budgetCfg,
                CurrentPlaybackSpeed = playbackSpeed,
                IsAsyncInputActive = isAsync,
                LevelIdentifier = chartName,
                KeyLimiterSource = keyLimitSource
            };
        }

        /// <summary>
        /// Reads the EXACT key pool enforced by ADOFAI when RDInput.useKeyLimiter is true:
        /// 1) If JipperResourcePack 1.6 AutoSetupKeyLimit is enabled (verified via AsyncKeyLimitPatch / SelectAsyncKeyLimitKeys IL),
        ///    reads KeyViewer._asyncKeyLimitKeys (Async) or _unityKeyLimitKeys (Sync);
        /// 2) Otherwise reads Vanilla Persistence.keyLimiterKeys.asyncKeysCache (Async) or unityKeysCache (Sync).
        /// Ensures neither SafeInternal nor HardwareSendInput (e.g. Caps->Q, LShift->W) ever schedules a key that ADOFAI's KeyLimiter drops!
        /// </summary>
        private static HashSet<VirtualKeyCode> TryReadGameAndJrpKeyLimit(bool isAsync, out string sourceLabel)
        {
            sourceLabel = "Unrestricted";
            try
            {
                if (!RDInput.useKeyLimiter)
                    return null;

                // 1. Check JipperResourcePack 1.6 AutoSetupKeyLimit override (takes precedence in SelectAsyncKeyLimitKeys / SelectUnityKeyLimitKeys)
                var jrpSet = TryReadJrpKeyLimitPool(isAsync);
                if (jrpSet != null && jrpSet.Count > 0)
                {
                    sourceLabel = $"JRP_AutoKeyLimit({jrpSet.Count})";
                    return jrpSet;
                }

                // 2. Fallback to Vanilla Persistence.keyLimiterKeys
                var kl = Persistence.keyLimiterKeys;
                if (kl != null)
                {
                    var result = new HashSet<VirtualKeyCode>();
                    if (isAsync)
                    {
                        var cache = kl.asyncKeysCache;
                        if (cache != null && cache.Count > 0)
                        {
                            foreach (ushort raw in cache)
                            {
                                var vk = KeyCodeBridge.FromNativeScanCode(raw);
                                if (vk != VirtualKeyCode.None) result.Add(vk);
                            }
                        }
                    }
                    else
                    {
                        var cache = kl.unityKeysCache;
                        if (cache != null && cache.Count > 0)
                        {
                            foreach (var kc in cache)
                            {
                                var vk = KeyCodeBridge.ToVirtualKeyCode(kc);
                                if (vk != VirtualKeyCode.None) result.Add(vk);
                            }
                        }
                    }
                    if (result.Count > 0)
                    {
                        sourceLabel = $"Vanilla_KeyLimiter({result.Count})";
                        return result;
                    }
                }
            }
            catch { }
            return null;
        }

        private static HashSet<VirtualKeyCode> TryReadJrpKeyLimitPool(bool isAsync)
        {
            try
            {
                Type kvType = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = a.GetType("JipperResourcePack.KeyViewerContents.KeyViewer", throwOnError: false);
                        if (t != null) { kvType = t; break; }
                    }
                    catch { }
                }
                if (kvType == null) return null;

                var settingsField = kvType.GetField("Settings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object s = settingsField?.GetValue(null);
                if (s == null) return null;

                var autoField = s.GetType().GetField("AutoSetupKeyLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (autoField == null || !(autoField.GetValue(s) is bool autoEnabled) || !autoEnabled)
                    return null;

                var result = new HashSet<VirtualKeyCode>();
                if (isAsync)
                {
                    var f = kvType.GetField("_asyncKeyLimitKeys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f?.GetValue(null) is HashSet<ushort> asyncSet && asyncSet.Count > 0)
                    {
                        foreach (ushort raw in asyncSet)
                        {
                            var vk = KeyCodeBridge.FromNativeScanCode(raw);
                            if (vk != VirtualKeyCode.None) result.Add(vk);
                        }
                    }
                }
                if (result.Count == 0)
                {
                    var f = kvType.GetField("_unityKeyLimitKeys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f?.GetValue(null) is HashSet<KeyCode> unitySet && unitySet.Count > 0)
                    {
                        foreach (var kc in unitySet)
                        {
                            var vk = KeyCodeBridge.ToVirtualKeyCode(kc);
                            if (vk != VirtualKeyCode.None) result.Add(vk);
                        }
                    }
                }
                return result.Count > 0 ? result : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Reads AdofaiTweaks KeyLimiter ActiveKeys (Sync) or ActiveAsyncKeys (Async) via reflection
        /// matching AdofaiTweaks 2.9.3 IL (AdofaiTweaks.AdofaiTweaks.IsEnabled + KeyLimiterPatches.Settings + TweakSettings.IsEnabled).
        /// </summary>
        private static HashSet<VirtualKeyCode> TryReadAdofaiTweaksKeyLimit(bool isAsync)
        {
            try
            {
                Assembly tweaksAsm = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name == "AdofaiTweaks")
                    {
                        tweaksAsm = a;
                        break;
                    }
                }
                if (tweaksAsm == null) return null;

                // 1. Check whether AdofaiTweaks mod itself is enabled
                var mainType = tweaksAsm.GetType("AdofaiTweaks.AdofaiTweaks");
                var modEnabledProp = mainType?.GetProperty("IsEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (modEnabledProp != null && modEnabledProp.PropertyType == typeof(bool) && !(bool)modEnabledProp.GetValue(null))
                    return null;

                // 2. Locate live KeyLimiterSettings via KeyLimiterPatches.Settings (static) or tweakRunners registry
                object limSettings = null;
                var patchesType = tweaksAsm.GetType("AdofaiTweaks.Tweaks.KeyLimiter.KeyLimiterPatches");
                var staticSettingsProp = patchesType?.GetProperty("Settings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (staticSettingsProp != null)
                    limSettings = staticSettingsProp.GetValue(null);

                if (limSettings == null && mainType != null)
                {
                    var runnersField = mainType.GetField("tweakRunners", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (runnersField?.GetValue(null) is System.Collections.IEnumerable runners)
                    {
                        var klType = tweaksAsm.GetType("AdofaiTweaks.Tweaks.KeyLimiter.KeyLimiterTweak");
                        foreach (var r in runners)
                        {
                            if (r == null) continue;
                            var tweakObj = r.GetType().GetProperty("Tweak", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(r);
                            if (tweakObj != null && klType != null && klType.IsInstanceOfType(tweakObj))
                            {
                                limSettings = r.GetType().GetProperty("Settings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(r);
                                break;
                            }
                        }
                    }
                }
                if (limSettings == null) return null;

                // 3. Check TweakSettings.IsEnabled (inherited by KeyLimiterSettings)
                var enabledProp = limSettings.GetType().GetProperty("IsEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (enabledProp != null && enabledProp.PropertyType == typeof(bool) && !(bool)enabledProp.GetValue(limSettings))
                    return null;

                var result = new HashSet<VirtualKeyCode>();
                if (isAsync)
                {
                    var prop = limSettings.GetType().GetProperty("ActiveAsyncKeys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (prop?.GetValue(limSettings) is List<ushort> asyncKeys && asyncKeys.Count > 0)
                    {
                        foreach (ushort raw in asyncKeys)
                        {
                            var vk = KeyCodeBridge.FromNativeScanCode(raw);
                            if (vk != VirtualKeyCode.None) result.Add(vk);
                        }
                    }
                }
                else
                {
                    var prop = limSettings.GetType().GetProperty("ActiveKeys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (prop?.GetValue(limSettings) is List<KeyCode> syncKeys && syncKeys.Count > 0)
                    {
                        foreach (var kc in syncKeys)
                        {
                            var vk = KeyCodeBridge.ToVirtualKeyCode(kc);
                            if (vk != VirtualKeyCode.None) result.Add(vk);
                        }
                    }
                }

                return result.Count > 0 ? result : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
