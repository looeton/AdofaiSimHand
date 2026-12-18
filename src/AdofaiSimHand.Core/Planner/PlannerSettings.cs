using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Core.Planner
{
    public enum SpeedPlanningMode
    {
        /// <summary>Always plan on 1.0x chart timeline so 0.5x/0.75x/1.0x teach the exact same fingering.</summary>
        LockOriginal1x = 0,
        /// <summary>Re-plan grouping and fingering at the current playback speed.</summary>
        ReplanForCurrentSpeed = 1
    }

    public enum BpmReferenceMode
    {
        GapCbpm = 0,
        TileTbpm = 1
    }

    public enum RepeatPatternHandPolicy
    {
        /// <summary>Preserve normal hand alternation across repeating pattern boundaries (e.g. LL -> RR -> LL).</summary>
        AlternateHands = 0,
        /// <summary>Reset to StartingHand on every repeating cycle's long gap (e.g. LL -> LL -> LL).</summary>
        ResetToStartHand = 1
    }

    public sealed class TileOverrideRule
    {
        public int StartTileIndex { get; init; }
        /// <summary>Optional inclusive end tile (-1 = until next override or chart end).</summary>
        public int EndTileIndex { get; init; } = -1;
        public HandSide? ForceHand { get; init; }
        public VirtualKeyCode? ForcePhysicalKey { get; init; }
        public RollingOrder? OverrideRollingOrder { get; init; }
        public RollDirection? OverrideRollDirection { get; init; }
        public int? MaxKeysPerHand { get; init; }
        public int? ForceTabubSize { get; init; }
        public bool ForceResetToStartHand { get; init; }

        public bool AppliesToTile(int tileIndex)
            => tileIndex >= StartTileIndex && (EndTileIndex < 0 || tileIndex <= EndTileIndex);

        public string ToHashToken()
            => $"{StartTileIndex}..{EndTileIndex}:H{(ForceHand.HasValue ? ((int)ForceHand.Value).ToString() : "-")}:K{(ForcePhysicalKey.HasValue ? ((int)ForcePhysicalKey.Value).ToString() : "-")}:O{(OverrideRollingOrder.HasValue ? ((int)OverrideRollingOrder.Value).ToString() : "-")}:D{(OverrideRollDirection.HasValue ? ((int)OverrideRollDirection.Value).ToString() : "-")}:M{(MaxKeysPerHand?.ToString() ?? "-")}:T{(ForceTabubSize?.ToString() ?? "-")}:R{(ForceResetToStartHand ? 1 : 0)}";
    }

    public sealed class ConfigValidationIssue
    {
        public bool IsError { get; init; }
        public string Code { get; init; }
        public string Message { get; init; }
    }

    public sealed class PlannerSettings
    {
        public const int RulesVersion = 3;

        // Core hand & speed policy
        public HandSide StartingHand { get; set; } = HandSide.Left;
        public SpeedPlanningMode SpeedMode { get; set; } = SpeedPlanningMode.LockOriginal1x;
        public double PlaybackSpeed { get; set; } = 1.0;

        // Grouping & switching thresholds (explicit extra gates default to 0 = Off!)
        public double MaxIndexBpm { get; set; } = 700.0;
        public double FixedIdleResetMs { get; set; } = 0.0; // 0 = deterministic auto formula
        public double NeverRollBpm { get; set; } = 0.0;
        public double AlwaysRollBpm { get; set; } = 0.0;
        public double NeverIndexBpm { get; set; } = 0.0;
        public double AlwaysIndexBpm { get; set; } = 0.0;
        public BpmReferenceMode BpmReference { get; set; } = BpmReferenceMode.GapCbpm;

        // Pattern & burst splitting
        public bool EnablePatternDetection { get; set; } = true;
        public RepeatPatternHandPolicy RepeatPatternPolicy { get; set; } = RepeatPatternHandPolicy.AlternateHands;
        public bool EnableBeatAccentSplitting { get; set; } = true;

        // Single-hand expansion & rolling
        public bool AdaptiveTierMode { get; set; } = true;
        public RollingOrder RollingOrder { get; set; } = RollingOrder.ModernColumn;
        public RollDirection RollDirection { get; set; } = RollDirection.Inwards;

        // Release physics & biomechanical guardrails
        public ReleaseMode ReleaseMode { get; set; } = ReleaseMode.HandSwitchTogether;
        public double HoldTimeBpm { get; set; } = 1000.0; // 1000 BPM => 60 ms nominal hold
        public double MinHoldMs { get; set; } = 15.0;
        public double MaxHoldMs { get; set; } = 90.0;
        public double MinKeyResetCooldownMs { get; set; } = 22.0;
        public double MinActuatorSwitchMs { get; set; } = 18.0;
        public bool AllowHoldShorteningForFeasibility { get; set; } = true;
        public double ReverseReleaseStepMs { get; set; } = 4.0;
        public double TogetherReleaseSpreadMs { get; set; } = 0.0;

        // Optional human timing jitter (disabled by default for exact chart learning)
        public bool EnableHumanJitter { get; set; } = false;
        public double JitterSigmaMs { get; set; } = 4.0;
        public int JitterSeed { get; set; } = 20261216;

        // Per-chart manual tile overrides
        public List<TileOverrideRule> TileOverrides { get; set; } = new List<TileOverrideRule>();

        public static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public double NominalHoldMs
        {
            get
            {
                double minH = IsFinite(MinHoldMs) && MinHoldMs >= 1.0 ? MinHoldMs : 15.0;
                double maxH = IsFinite(MaxHoldMs) && MaxHoldMs >= minH ? MaxHoldMs : Math.Max(minH, 90.0);
                if (IsFinite(HoldTimeBpm) && HoldTimeBpm > 1e-3)
                    return Math.Max(minH, Math.Min(maxH, 60000.0 / HoldTimeBpm));
                return Math.Max(minH, Math.Min(maxH, 40.0));
            }
        }

        public List<ConfigValidationIssue> ValidateConfig(double? overridePlaybackSpeed = null)
        {
            var issues = new List<ConfigValidationIssue>();
            double speedToValidate = overridePlaybackSpeed ?? PlaybackSpeed;

            if (!IsFinite(MaxIndexBpm) || MaxIndexBpm <= 0.0 || MaxIndexBpm > 10000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_MAX_INDEX",
                    Message = $"MaxIndexBpm ({MaxIndexBpm}) 必须为有限数值且处于 (0, 10000] 范围内。"
                });
            }
            if (!IsFinite(HoldTimeBpm) || HoldTimeBpm <= 0.0 || HoldTimeBpm > 10000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_HOLD_TIME_BPM",
                    Message = $"HoldTimeBpm ({HoldTimeBpm}) 必须为有限数值且处于 (0, 10000] 范围内。"
                });
            }
            if (!IsFinite(MinHoldMs) || !IsFinite(MaxHoldMs) ||
                MinHoldMs < 1.0 || MinHoldMs > 1000.0 ||
                MaxHoldMs < MinHoldMs || MaxHoldMs > 5000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_HOLD_BOUNDS",
                    Message = $"按压时长范围无效（MinHoldMs={MinHoldMs}, MaxHoldMs={MaxHoldMs}，需有限且 1<=MinHoldMs<=1000, MinHoldMs<=MaxHoldMs<=5000）。"
                });
            }
            if (!IsFinite(MinKeyResetCooldownMs) || MinKeyResetCooldownMs < 0.0 || MinKeyResetCooldownMs > 1000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_KEY_COOLDOWN",
                    Message = $"MinKeyResetCooldownMs ({MinKeyResetCooldownMs}) 必须为有限数值且处于 [0, 1000] ms。"
                });
            }
            if (!IsFinite(MinActuatorSwitchMs) || MinActuatorSwitchMs < 0.0 || MinActuatorSwitchMs > 1000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_ACTUATOR_SWITCH",
                    Message = $"MinActuatorSwitchMs ({MinActuatorSwitchMs}) 必须为有限数值且处于 [0, 1000] ms。"
                });
            }
            if (!IsFinite(FixedIdleResetMs) || FixedIdleResetMs < 0.0 || FixedIdleResetMs > 10000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_IDLE_RESET",
                    Message = $"FixedIdleResetMs ({FixedIdleResetMs}) 必须为有限数值且处于 [0, 10000] ms。"
                });
            }
            if (!IsFinite(NeverRollBpm) || NeverRollBpm < 0.0 || NeverRollBpm > 100000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_NEVER_ROLL_BPM",
                    Message = $"NeverRollBpm ({NeverRollBpm}) 必须为有限数值且处于 [0, 100000]。"
                });
            }
            if (!IsFinite(AlwaysRollBpm) || AlwaysRollBpm < 0.0 || AlwaysRollBpm > 100000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_ALWAYS_ROLL_BPM",
                    Message = $"AlwaysRollBpm ({AlwaysRollBpm}) 必须为有限数值且处于 [0, 100000]。"
                });
            }
            if (!IsFinite(NeverIndexBpm) || NeverIndexBpm < 0.0 || NeverIndexBpm > 100000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_NEVER_INDEX_BPM",
                    Message = $"NeverIndexBpm ({NeverIndexBpm}) 必须为有限数值且处于 [0, 100000]。"
                });
            }
            if (!IsFinite(AlwaysIndexBpm) || AlwaysIndexBpm < 0.0 || AlwaysIndexBpm > 100000.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_ALWAYS_INDEX_BPM",
                    Message = $"AlwaysIndexBpm ({AlwaysIndexBpm}) 必须为有限数值且处于 [0, 100000]。"
                });
            }
            if (!IsFinite(ReverseReleaseStepMs) || ReverseReleaseStepMs < 0.0 || ReverseReleaseStepMs > 500.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_REVERSE_RELEASE_STEP",
                    Message = $"ReverseReleaseStepMs ({ReverseReleaseStepMs}) 必须为有限数值且处于 [0, 500] ms。"
                });
            }
            if (!IsFinite(TogetherReleaseSpreadMs) || TogetherReleaseSpreadMs < 0.0 || TogetherReleaseSpreadMs > 500.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_TOGETHER_RELEASE_SPREAD",
                    Message = $"TogetherReleaseSpreadMs ({TogetherReleaseSpreadMs}) 必须为有限数值且处于 [0, 500] ms。"
                });
            }
            if (!IsFinite(JitterSigmaMs) || JitterSigmaMs < 0.0 || JitterSigmaMs > 100.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_JITTER_SIGMA",
                    Message = $"JitterSigmaMs ({JitterSigmaMs}) 必须为有限数值且处于 [0, 100] ms。"
                });
            }
            if (IsFinite(NeverRollBpm) && IsFinite(AlwaysRollBpm) && NeverRollBpm > 0 && AlwaysRollBpm > 0 && AlwaysRollBpm <= NeverRollBpm)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "CONFLICT_ROLL_GATES",
                    Message = $"规则冲突：AlwaysRollBpm ({AlwaysRollBpm}) <= NeverRollBpm ({NeverRollBpm})，两项强制规则区间重叠矛盾。"
                });
            }
            if (IsFinite(NeverIndexBpm) && IsFinite(AlwaysIndexBpm) && NeverIndexBpm > 0 && AlwaysIndexBpm > 0 && AlwaysIndexBpm <= NeverIndexBpm)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "CONFLICT_INDEX_GATES",
                    Message = $"规则冲突：AlwaysIndexBpm ({AlwaysIndexBpm}) <= NeverIndexBpm ({NeverIndexBpm})，两项换手规则区间重叠矛盾。"
                });
            }
            if (IsFinite(NeverRollBpm) && IsFinite(MaxIndexBpm) && NeverRollBpm > 0 && MaxIndexBpm > 0 && NeverRollBpm > MaxIndexBpm)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = false,
                    Code = "WARN_NEVER_ROLL_OVERRIDES_MAX_INDEX",
                    Message = $"提示：NeverRollBpm ({NeverRollBpm}) 高于 MaxIndexBpm ({MaxIndexBpm})，在 ({MaxIndexBpm}, {NeverRollBpm}] 区间将按高优先级禁止合组。"
                });
            }
            if (!IsFinite(speedToValidate) || speedToValidate <= 0.05 || speedToValidate > 5.0)
            {
                issues.Add(new ConfigValidationIssue
                {
                    IsError = true,
                    Code = "INVALID_SPEED",
                    Message = $"PlaybackSpeed ({speedToValidate}) 必须为有限数值且处于合理范围 (0.05..5.0]。"
                });
            }
            return issues;
        }

        public string ComputeSettingsHash()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("v").Append(RulesVersion)
              .Append("|SH:").Append((int)StartingHand)
              .Append("|SM:").Append((int)SpeedMode)
              .Append("|MI:").Append(MaxIndexBpm.ToString("G17", inv))
              .Append("|IR:").Append(FixedIdleResetMs.ToString("G17", inv))
              .Append("|NR:").Append(NeverRollBpm.ToString("G17", inv))
              .Append("|AR:").Append(AlwaysRollBpm.ToString("G17", inv))
              .Append("|NI:").Append(NeverIndexBpm.ToString("G17", inv))
              .Append("|AI:").Append(AlwaysIndexBpm.ToString("G17", inv))
              .Append("|BR:").Append((int)BpmReference)
              .Append("|PD:").Append(EnablePatternDetection ? 1 : 0)
              .Append("|RP:").Append((int)RepeatPatternPolicy)
              .Append("|BA:").Append(EnableBeatAccentSplitting ? 1 : 0)
              .Append("|AT:").Append(AdaptiveTierMode ? 1 : 0)
              .Append("|RO:").Append((int)RollingOrder)
              .Append("|RD:").Append((int)RollDirection)
              .Append("|RM:").Append((int)ReleaseMode)
              .Append("|HB:").Append(HoldTimeBpm.ToString("G17", inv))
              .Append("|MnH:").Append(MinHoldMs.ToString("G17", inv))
              .Append("|MxH:").Append(MaxHoldMs.ToString("G17", inv))
              .Append("|CD:").Append(MinKeyResetCooldownMs.ToString("G17", inv))
              .Append("|AS:").Append(MinActuatorSwitchMs.ToString("G17", inv))
              .Append("|RS:").Append(ReverseReleaseStepMs.ToString("G17", inv))
              .Append("|TS:").Append(TogetherReleaseSpreadMs.ToString("G17", inv))
              .Append("|HS:").Append(AllowHoldShorteningForFeasibility ? 1 : 0)
              .Append("|HJ:").Append(EnableHumanJitter ? $"{JitterSigmaMs.ToString("G17", inv)}@{JitterSeed}" : "0");

            if (TileOverrides != null && TileOverrides.Count > 0)
            {
                sb.Append("|OV:");
                foreach (var ov in TileOverrides)
                    sb.Append(ov.ToHashToken()).Append(',');
            }

            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 16);
            }
        }
    }

    /// <summary>
    /// Full deterministic cache key for fingering plans. Deliberately excludes visual HUD settings
    /// and includes PlaybackSpeed ONLY when SpeedPlanningMode == ReplanForCurrentSpeed.
    /// </summary>
    public sealed class PlanCacheKey : IEquatable<PlanCacheKey>
    {
        public string ChartFingerprint { get; }
        public string KeyPoolHash { get; }
        public string AnatomyLayoutHash { get; }
        public string GameRulesToken { get; }
        public string PlannerSettingsHash { get; }
        public int QuantizedSpeedBps { get; } // 10000 = 1.0x; locked to 10000 under LockOriginal1x
        public string ReplanSpeedToken { get; } // full double precision under ReplanForCurrentSpeed; "1" under LockOriginal1x

        public PlanCacheKey(
            ChartTimeline chart,
            EffectiveKeyBudget budget,
            Key16Layout layout,
            EffectiveGameRules gameRules,
            PlannerSettings settings)
        {
            ChartFingerprint = chart != null && chart.Tiles != null && chart.Tiles.Count > 0
                ? ChartTimeline.ComputeExactCacheHash(chart.Tiles, chart.BaseBpm)
                : (!string.IsNullOrEmpty(chart?.ChartFingerprint) ? chart.ChartFingerprint : "NONE");
            KeyPoolHash = budget?.PoolHash ?? "NONE";
            AnatomyLayoutHash = layout?.ComputeAnatomyHash() ?? "NONE";
            GameRulesToken = (gameRules ?? new EffectiveGameRules()).ComputeHashToken();
            PlannerSettingsHash = (settings ?? new PlannerSettings()).ComputeSettingsHash();
            bool replanSpeed = settings != null && settings.SpeedMode == SpeedPlanningMode.ReplanForCurrentSpeed;
            QuantizedSpeedBps = replanSpeed
                ? (PlannerSettings.IsFinite(settings.PlaybackSpeed)
                    ? (int)Math.Round(Math.Max(-100000.0, Math.Min(100000.0, settings.PlaybackSpeed)) * 10000.0)
                    : 0)
                : 10000;
            ReplanSpeedToken = replanSpeed
                ? settings.PlaybackSpeed.ToString("G17", CultureInfo.InvariantCulture)
                : "1";
        }

        public string ToKeyString()
            => $"{ChartFingerprint}|{KeyPoolHash}|{AnatomyLayoutHash}|{GameRulesToken}|{PlannerSettingsHash}|SPD{ReplanSpeedToken}";

        public bool Equals(PlanCacheKey other)
            => other != null && string.Equals(ToKeyString(), other.ToKeyString(), StringComparison.Ordinal);

        public override bool Equals(object obj) => Equals(obj as PlanCacheKey);
        public override int GetHashCode() => ToKeyString().GetHashCode();
        public override string ToString() => ToKeyString();
    }
}
