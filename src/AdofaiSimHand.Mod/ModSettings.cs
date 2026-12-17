using System;
using System.Collections.Generic;
using System.IO;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using Newtonsoft.Json;
using UnityEngine;

namespace AdofaiSimHand.Mod
{
    public enum SimHandRunMode
    {
        Off = 0,
        /// <summary>Default safe mode: zero simulated inputs; live 16K cues + real player comparison.</summary>
        CoachOverlayOnly = 1,
        /// <summary>M3 gated: in-process safe injection (Alt-Tab safe).</summary>
        SafeInternal = 2,
        /// <summary>M3 gated: restricted Win32 SendInput with upfront safe key remapping.</summary>
        HardwareSendInput = 3
    }

    [Serializable]
    public sealed class ModSettings
    {
        // Runtime mode — defaults to CoachOverlayOnly
        public SimHandRunMode RunMode = SimHandRunMode.CoachOverlayOnly;

        // Hotkeys (deliberately avoiding F1-F8 used by JipperResourcePack foot keys!)
        public KeyCode HotkeyCycleMode = KeyCode.F9;
        public bool HotkeyCycleRequiresCtrlShift = true;
        public KeyCode HotkeyToggleHud = KeyCode.F10;
        public bool HotkeyToggleHudRequiresCtrlShift = true;
        public KeyCode HotkeyEmergencyStop = KeyCode.F11;
        public KeyCode HotkeyExportPlan = KeyCode.F12;
        public bool HotkeyExportRequiresCtrlShift = true;

        // Layout & custom overrides
        public string PresetId = "Jipper16K_JrpDefault";
        public VirtualKeyCode[] CustomSlotKeys = null; // 16 entries when customized
        public ActuatorId[] CustomSlotActuators = null;
        public int PracticeMaxTotalKeys = 16;

        // Core planner rules
        public HandSide StartingHand = HandSide.Left;
        public SpeedPlanningMode SpeedMode = SpeedPlanningMode.LockOriginal1x;
        public AllowEndTapStrategy CanHitEndStrategy = AllowEndTapStrategy.ReleaseAtEnd;
        public double MaxIndexBpm = 700.0;
        public double FixedIdleResetMs = 0.0;
        public double NeverRollBpm = 0.0;
        public double AlwaysRollBpm = 0.0;
        public double NeverIndexBpm = 0.0;
        public double AlwaysIndexBpm = 0.0;
        public BpmReferenceMode BpmReference = BpmReferenceMode.GapCbpm;
        public bool EnablePatternDetection = true;
        public RepeatPatternHandPolicy RepeatPatternPolicy = RepeatPatternHandPolicy.AlternateHands;
        public bool EnableBeatAccentSplitting = true;
        public bool AdaptiveTierMode = true;
        public RollingOrder RollingOrder = RollingOrder.ModernColumn;
        public RollDirection RollDirection = RollDirection.Inwards;
        public ReleaseMode ReleaseMode = ReleaseMode.HandSwitchTogether;
        public double HoldTimeBpm = 1000.0;
        public double MinHoldMs = 15.0;
        public double MaxHoldMs = 90.0;
        public double MinKeyResetCooldownMs = 22.0;
        public double MinActuatorSwitchMs = 18.0;
        public bool AllowHoldShorteningForFeasibility = true;
        public bool EnableHumanJitter = false;
        public double JitterSigmaMs = 4.0;
        public double MaxLateDispatchMs = 45.0;

        // HUD & visual teaching settings (excluded from PlanCacheKey!)
        public bool ShowTeachingHud = true;
        public float HudScale = 1.0f;
        public float HudOpacity = 0.92f;
        public float HudPosX = 0.5f; // normalized 0..1
        public float HudPosY = 0.21f; // normalized 0..1 (from bottom, sits cleanly above hit-error meter)
        public double LookaheadMs = 450.0;
        public double MinVisualFlashMs = 35.0;
        public bool EnableHudRain = true;

        // External KeyViewer adapters
        public bool EnableJipperResourcePackBridge = true;
        public bool EnableStandaloneKeyViewerBridge = true;

        public Key16Layout BuildActiveLayout()
        {
            var layout = Key16Presets.CreateById(PresetId);
            if (CustomSlotKeys != null && CustomSlotKeys.Length == 16)
            {
                layout = layout.Clone(PresetId + "_Custom", layout.DisplayName + " (自定义)");
                for (int i = 0; i < 16; i++)
                {
                    if (CustomSlotKeys[i] != VirtualKeyCode.None)
                    {
                        layout.Slots[i].PhysicalKey = CustomSlotKeys[i];
                        layout.Slots[i].DisplayLabel = VirtualKeyCodeInfo.ToShortLabel(CustomSlotKeys[i]);
                    }
                }
            }
            return layout;
        }

        public PlannerSettings BuildPlannerSettings(double currentPlaybackSpeed, List<TileOverrideRule> chartOverrides)
        {
            return new PlannerSettings
            {
                StartingHand = StartingHand,
                SpeedMode = SpeedMode,
                PlaybackSpeed = currentPlaybackSpeed > 0.05 ? currentPlaybackSpeed : 1.0,
                MaxIndexBpm = MaxIndexBpm,
                FixedIdleResetMs = FixedIdleResetMs,
                NeverRollBpm = NeverRollBpm,
                AlwaysRollBpm = AlwaysRollBpm,
                NeverIndexBpm = NeverIndexBpm,
                AlwaysIndexBpm = AlwaysIndexBpm,
                BpmReference = BpmReference,
                EnablePatternDetection = EnablePatternDetection,
                RepeatPatternPolicy = RepeatPatternPolicy,
                EnableBeatAccentSplitting = EnableBeatAccentSplitting,
                AdaptiveTierMode = AdaptiveTierMode,
                RollingOrder = RollingOrder,
                RollDirection = RollDirection,
                ReleaseMode = ReleaseMode,
                HoldTimeBpm = HoldTimeBpm,
                MinHoldMs = MinHoldMs,
                MaxHoldMs = MaxHoldMs,
                MinKeyResetCooldownMs = MinKeyResetCooldownMs,
                MinActuatorSwitchMs = MinActuatorSwitchMs,
                AllowHoldShorteningForFeasibility = AllowHoldShorteningForFeasibility,
                EnableHumanJitter = EnableHumanJitter,
                JitterSigmaMs = JitterSigmaMs,
                TileOverrides = chartOverrides ?? new List<TileOverrideRule>()
            };
        }

        public HashSet<VirtualKeyCode> GetReservedHotkeyVirtualCodes()
        {
            var set = new HashSet<VirtualKeyCode>();
            AddIfValid(set, Game.KeyCodeBridge.ToVirtualKeyCode(HotkeyCycleMode));
            AddIfValid(set, Game.KeyCodeBridge.ToVirtualKeyCode(HotkeyToggleHud));
            AddIfValid(set, Game.KeyCodeBridge.ToVirtualKeyCode(HotkeyEmergencyStop));
            AddIfValid(set, Game.KeyCodeBridge.ToVirtualKeyCode(HotkeyExportPlan));
            return set;
        }

        private static void AddIfValid(HashSet<VirtualKeyCode> set, VirtualKeyCode vk)
        {
            if (vk != VirtualKeyCode.None) set.Add(vk);
        }

        public List<string> DetectHotkeyConflicts(Key16Layout layout)
        {
            var warnings = new List<string>();
            var hotkeys = new[]
            {
                ("切模式", HotkeyCycleMode, HotkeyCycleRequiresCtrlShift),
                ("开关HUD", HotkeyToggleHud, HotkeyToggleHudRequiresCtrlShift),
                ("急停松键", HotkeyEmergencyStop, false),
                ("导出指法表", HotkeyExportPlan, HotkeyExportRequiresCtrlShift)
            };

            foreach (var (name, kc, mod) in hotkeys)
            {
                var vk = Game.KeyCodeBridge.ToVirtualKeyCode(kc);
                if (!mod && VirtualKeyCodeInfo.IsDefaultFootKey(vk))
                    warnings.Add($"快捷键「{name}」({kc}) 与 JipperResourcePack 默认脚键区 (F1-F8) 冲突！");
                if (!mod && layout != null && layout.FindSlotByPhysicalKey(vk) != null)
                    warnings.Add($"快捷键「{name}」({kc}) 与当前 16 键位冲突！");
            }
            return warnings;
        }

        private static bool TryDeserializeJsonFile<T>(string path, out T result, out string error) where T : class
        {
            result = null;
            error = null;
            if (!File.Exists(path))
                return false;
            try
            {
                string json = File.ReadAllText(path);
                result = JsonConvert.DeserializeObject<T>(json);
                if (result == null)
                {
                    error = "JSON 内容为空或 null";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static ModSettings Load(string modDir)
        {
            string path = Path.Combine(modDir, "settings.json");
            string backupPath = path + ".bak";

            if (File.Exists(path))
            {
                if (TryDeserializeJsonFile(path, out ModSettings loaded, out string primaryErr))
                    return loaded;

                if (TryDeserializeJsonFile(backupPath, out ModSettings recovered, out string backupErr))
                {
                    Main.LogWarning($"[Settings] 主配置文件 settings.json 已损坏 ({primaryErr})，已从有效备份 settings.json.bak 恢复配置。");
                    return recovered;
                }

                Main.LogWarning($"[Settings] 主配置文件 settings.json 已损坏 ({primaryErr}) 且无有效备份{(backupErr != null ? " (" + backupErr + ")" : "")}，已回退默认配置。");
                return new ModSettings();
            }

            if (TryDeserializeJsonFile(backupPath, out ModSettings backupOnly, out _))
            {
                Main.LogWarning("[Settings] 未找到主配置文件 settings.json，已从 settings.json.bak 恢复配置。");
                return backupOnly;
            }

            return new ModSettings();
        }

        public void Save(string modDir)
        {
            string tmp = null;
            try
            {
                Directory.CreateDirectory(modDir);
                string path = Path.Combine(modDir, "settings.json");
                tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(this, Formatting.Indented));
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, path + ".bak");
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
                Main.LogWarning("Failed to save settings: " + ex.Message);
            }
        }

        public static List<TileOverrideRule> LoadChartOverrides(string modDir, string chartFingerprint, string legacyFingerprint = null)
            => LoadChartOverrides(modDir, chartFingerprint, legacyFingerprint, out _);

        public static List<TileOverrideRule> LoadChartOverrides(string modDir, string chartFingerprint, string legacyFingerprint, out string loadWarning)
        {
            loadWarning = null;
            if (string.IsNullOrWhiteSpace(chartFingerprint)) return new List<TileOverrideRule>();
            string dir = Path.Combine(modDir, "Overrides");
            string path = Path.Combine(dir, chartFingerprint + ".json");
            string backupPath = path + ".bak";

            if (File.Exists(path))
            {
                if (TryDeserializeJsonFile(path, out List<TileOverrideRule> list, out string primaryErr))
                {
                    list.RemoveAll(r => r == null);
                    return list;
                }

                if (TryDeserializeJsonFile(backupPath, out List<TileOverrideRule> recovered, out string backupErr))
                {
                    recovered.RemoveAll(r => r == null);
                    loadWarning = $"局部覆写主文件 ({chartFingerprint}.json) 已损坏 ({primaryErr})，已从有效备份恢复 {recovered.Count} 条规则（未自动覆盖原文件）。";
                    Main.LogWarning("[Overrides] " + loadWarning);
                    return recovered;
                }

                loadWarning = $"局部覆写主文件 ({chartFingerprint}.json) 已损坏 ({primaryErr}) 且无有效备份{(backupErr != null ? " (" + backupErr + ")" : "")}，已暂用空规则（未覆盖磁盘原文件）。";
                Main.LogWarning("[Overrides] " + loadWarning);
                return new List<TileOverrideRule>();
            }

            if (TryDeserializeJsonFile(backupPath, out List<TileOverrideRule> backupOnly, out _))
            {
                backupOnly.RemoveAll(r => r == null);
                loadWarning = $"未找到局部覆写主文件 ({chartFingerprint}.json)，已从备份恢复 {backupOnly.Count} 条规则。";
                Main.LogWarning("[Overrides] " + loadWarning);
                return backupOnly;
            }

            // Seamlessly migrate legacy v1 override files created before TileBpm & BeatNumber joined ChartFingerprint
            if (!string.IsNullOrWhiteSpace(legacyFingerprint) &&
                !string.Equals(legacyFingerprint, chartFingerprint, StringComparison.Ordinal))
            {
                string legacyPath = Path.Combine(dir, legacyFingerprint + ".json");
                string legacyBackup = legacyPath + ".bak";
                bool gotLegacy = TryDeserializeJsonFile(legacyPath, out List<TileOverrideRule> legacyList, out _);
                if (!gotLegacy && File.Exists(legacyBackup))
                    gotLegacy = TryDeserializeJsonFile(legacyBackup, out legacyList, out _);
                if (gotLegacy)
                {
                    legacyList.RemoveAll(r => r == null);
                    SaveChartOverrides(modDir, chartFingerprint, legacyList);
                    Main.Log($"[Overrides] Migrated legacy overrides {legacyFingerprint} -> {chartFingerprint} ({legacyList.Count} rules).");
                    return legacyList;
                }
            }

            return new List<TileOverrideRule>();
        }

        public static bool SaveChartOverrides(string modDir, string chartFingerprint, List<TileOverrideRule> rules)
            => SaveChartOverrides(modDir, chartFingerprint, rules, out _);

        public static bool SaveChartOverrides(string modDir, string chartFingerprint, List<TileOverrideRule> rules, out string errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrWhiteSpace(chartFingerprint))
            {
                errorMessage = "谱面指纹为空，无法保存覆写。";
                return false;
            }
            string tmp = null;
            try
            {
                string dir = Path.Combine(modDir, "Overrides");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, chartFingerprint + ".json");
                tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(rules ?? new List<TileOverrideRule>(), Formatting.Indented));
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, path + ".bak");
                }
                else
                {
                    File.Move(tmp, path);
                }
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
                errorMessage = ex.Message;
                Main.LogWarning("Failed to save chart overrides: " + ex.Message);
                return false;
            }
        }
    }
}
