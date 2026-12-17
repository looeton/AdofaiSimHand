using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Core.Chart
{
    /// <summary>Matches ADOFAI Assembly-CSharp HoldBehavior enum values exactly.</summary>
    public enum HoldBehaviorMode
    {
        Normal = 0,
        CanHitEnd = 1,
        NoHoldNeeded = 2
    }

    /// <summary>When HoldBehaviorMode == CanHitEnd, chooses the single strategy for the hold end.</summary>
    public enum AllowEndTapStrategy
    {
        ReleaseAtEnd = 0,
        TapAtEnd = 1
    }

    /// <summary>Matches ADOFAI Assembly-CSharp MultitapTileBehavior enum values exactly.</summary>
    public enum MultiTapBehaviorMode
    {
        Normal = 0,
        HitOnce = 1
    }

    public sealed class EffectiveGameRules
    {
        public HoldBehaviorMode HoldBehavior { get; init; } = HoldBehaviorMode.Normal;
        public AllowEndTapStrategy CanHitEndStrategy { get; init; } = AllowEndTapStrategy.ReleaseAtEnd;
        public MultiTapBehaviorMode MultiTapBehavior { get; init; } = MultiTapBehaviorMode.Normal;
        public double HoldEndDedupToleranceSec { get; init; } = 0.003;

        public string ComputeHashToken()
            => $"HB{(int)HoldBehavior}_ES{(int)CanHitEndStrategy}_MT{(int)MultiTapBehavior}_TOL{HoldEndDedupToleranceSec.ToString("G17", CultureInfo.InvariantCulture)}";
    }

    public sealed class TileEvent
    {
        public int TileIndex { get; init; }
        /// <summary>1.0x nominal target hit time in seconds.</summary>
        public double HitTime1xSec { get; init; }
        public double TileBpm { get; init; } = 120.0;
        public double AngleDeg { get; init; } = 180.0;
        public double BeatNumber { get; init; }
        public bool IsMidspin { get; init; }
        public bool IsAutoPlay { get; init; }
        public bool IsFreeRoam { get; init; }
        public bool IsHold { get; init; }
        /// <summary>1.0x nominal end time of hold (only valid if IsHold == true).</summary>
        public double HoldEndTime1xSec { get; init; }
        public int NumPlanets { get; init; } = 2;
        public int TapsNeeded { get; init; } = 1;
    }

    public sealed class ChartTimeline
    {
        public string ChartName { get; init; } = "Untitled";
        public string ChartFingerprint { get; init; }
        public double BaseBpm { get; init; } = 120.0;
        public double SongOffsetSec { get; init; }
        public IReadOnlyList<TileEvent> Tiles { get; init; } = Array.Empty<TileEvent>();

        public static string ComputeFingerprint(IReadOnlyList<TileEvent> tiles, double baseBpm)
        {
            var sb = new StringBuilder();
            sb.Append("v2|").Append(baseBpm.ToString("F3", CultureInfo.InvariantCulture)).Append('|');
            if (tiles != null)
            {
                foreach (var t in tiles)
                {
                    sb.Append(t.TileIndex).Append(':')
                      .Append(Math.Round(t.HitTime1xSec * 10000.0)).Append(':')
                      .Append(Math.Round(t.TileBpm * 100.0)).Append(':')
                      .Append(Math.Round(t.BeatNumber * 1000.0)).Append(':')
                      .Append(t.IsMidspin ? 'M' : '.')
                      .Append(t.IsAutoPlay ? 'A' : '.')
                      .Append(t.IsFreeRoam ? 'F' : '.')
                      .Append(t.IsHold ? $"H{Math.Round(t.HoldEndTime1xSec * 10000.0)}" : ".")
                      .Append($"T{t.TapsNeeded};");
                }
            }
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 16);
            }
        }

        /// <summary>
        /// High-precision exact content hash used exclusively by PlanCacheKey so sub-0.1ms threshold differences
        /// (e.g. 85.70ms vs 85.73ms across a 700 BPM boundary) NEVER collide in the planner cache,
        /// while keeping ChartFingerprint stable for persisted per-chart override filenames.
        /// </summary>
        public static string ComputeExactCacheHash(IReadOnlyList<TileEvent> tiles, double baseBpm)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("exact1|").Append(baseBpm.ToString("G17", inv)).Append('|');
            if (tiles != null)
            {
                foreach (var t in tiles)
                {
                    sb.Append(t.TileIndex).Append(':')
                      .Append(t.HitTime1xSec.ToString("G17", inv)).Append(':')
                      .Append(t.TileBpm.ToString("G17", inv)).Append(':')
                      .Append(t.BeatNumber.ToString("G17", inv)).Append(':')
                      .Append(t.IsMidspin ? 'M' : '.')
                      .Append(t.IsAutoPlay ? 'A' : '.')
                      .Append(t.IsFreeRoam ? 'F' : '.')
                      .Append(t.IsHold ? $"H{t.HoldEndTime1xSec.ToString("G17", inv)}" : ".")
                      .Append($"T{t.TapsNeeded};");
                }
            }
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 24);
            }
        }

        /// <summary>
        /// Legacy v1 fingerprint (prior to including TileBpm and BeatNumber) kept strictly for migrating
        /// pre-existing per-chart override JSON files seamlessly.
        /// </summary>
        public static string ComputeLegacyV1Fingerprint(IReadOnlyList<TileEvent> tiles, double baseBpm)
        {
            var sb = new StringBuilder();
            sb.Append(baseBpm.ToString("F3", CultureInfo.InvariantCulture)).Append('|');
            if (tiles != null)
            {
                foreach (var t in tiles)
                {
                    sb.Append(t.TileIndex).Append(':')
                      .Append(Math.Round(t.HitTime1xSec * 10000.0)).Append(':')
                      .Append(t.IsMidspin ? 'M' : '.')
                      .Append(t.IsAutoPlay ? 'A' : '.')
                      .Append(t.IsFreeRoam ? 'F' : '.')
                      .Append(t.IsHold ? $"H{Math.Round(t.HoldEndTime1xSec * 10000.0)}" : ".")
                      .Append($"T{t.TapsNeeded};");
                }
            }
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 16);
            }
        }
    }

    public enum ExpandedActionKind
    {
        Tap = 0,
        HoldStart = 1,
        HoldEndTap = 2,
        MultiTapMember = 3
    }

    public sealed class ExpandedInputAction
    {
        public int ActionIndex { get; init; }
        public int TileIndex { get; init; }
        public int ChordGroupId { get; init; }
        public int ChordSize { get; init; } = 1;
        public int ChordMemberIndex { get; init; }
        public ExpandedActionKind Kind { get; init; }
        public double TargetTime1xSec { get; init; }
        public bool IsMandatoryHold { get; init; }
        public double MandatoryHoldEnd1xSec { get; init; }
        public double TileBpm { get; init; }
        public double BeatNumber { get; init; }
        public bool IsBeatAccent { get; init; }
        /// <summary>1.0x time gap from previous distinct chronological hit group (NaN for first group).</summary>
        public double GapFromPrevGroup1xSec { get; init; } = double.NaN;
        /// <summary>1.0x time gap to next distinct chronological hit group (NaN for last group).</summary>
        public double GapToNextGroup1xSec { get; init; } = double.NaN;
        public double GapBpm => !double.IsNaN(GapFromPrevGroup1xSec) && GapFromPrevGroup1xSec > 1e-6
            ? 60.0 / GapFromPrevGroup1xSec
            : 0.0;
    }

    public enum UnsupportedSegmentKind
    {
        FreeRoam = 0
    }

    public sealed class UnsupportedSegment
    {
        public UnsupportedSegmentKind Kind { get; init; }
        public int StartTileIndex { get; init; }
        public int EndTileIndex { get; init; }
        public double StartTime1xSec { get; init; }
        public double EndTime1xSec { get; init; }
        public string Reason { get; init; }
    }

    public sealed class ExpandedActionStream
    {
        public ChartTimeline SourceChart { get; init; }
        public EffectiveGameRules Rules { get; init; }
        public IReadOnlyList<ExpandedInputAction> Actions { get; init; } = Array.Empty<ExpandedInputAction>();
        public IReadOnlyList<UnsupportedSegment> UnsupportedSegments { get; init; } = Array.Empty<UnsupportedSegment>();
    }

    public sealed class KeyBudgetConfig
    {
        /// <summary>Keys allowed by the game itself (null = all 16 layout keys allowed).</summary>
        public HashSet<VirtualKeyCode> GameAllowedKeys { get; init; }
        /// <summary>Keys allowed by external mods such as AdofaiTweaks ActiveKeys / ActiveAsyncKeys (null = unrestricted).</summary>
        public HashSet<VirtualKeyCode> ExternalModAllowedKeys { get; init; }
        /// <summary>Player-configured practice ceiling on total distinct keys across BOTH hands combined (0 or >=16 = unlimited).</summary>
        public int PracticeMaxTotalKeys { get; init; } = 16;
        public bool IsAsyncInputMode { get; init; }
    }

    public sealed class EffectiveKeyBudget
    {
        public HashSet<int> AllowedSlotIndices { get; init; } = new HashSet<int>();
        public HashSet<VirtualKeyCode> AllowedPhysicalKeys { get; init; } = new HashSet<VirtualKeyCode>();
        /// <summary>Hard upper bound on total distinct physical keys used across BOTH hands combined (supports 3+1, 2+2, etc.).</summary>
        public int TotalDistinctKeyLimit { get; init; }
        public string PoolHash { get; init; }
        public List<string> Diagnostics { get; init; } = new List<string>();

        public bool IsSlotAllowed(int slotIndex) => AllowedSlotIndices.Contains(slotIndex);
    }
}
