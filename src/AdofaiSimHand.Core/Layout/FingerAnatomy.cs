using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AdofaiSimHand.Core.Layout
{
    public enum HandSide
    {
        Left = 0,
        Right = 1
    }

    public enum ActuatorId
    {
        LeftPinky = 0,
        LeftRing = 1,
        LeftMiddle = 2,
        LeftIndex = 3,
        LeftThumb = 4,
        LeftPalm = 5,
        RightThumb = 6,
        RightIndex = 7,
        RightMiddle = 8,
        RightRing = 9,
        RightPinky = 10,
        RightPalm = 11
    }

    public enum ActuatorPairKind
    {
        /// <summary>Sequential rolling slide across two adjacent keys with the same actuator.</summary>
        RollSlide = 0,
        /// <summary>One actuator intentionally depressing two keys simultaneously.</summary>
        SimultaneousDoublePress = 1
    }

    public enum RollingOrder
    {
        ModernColumn = 0,
        LegacyRow = 1
    }

    public enum RollDirection
    {
        Inwards = 0,
        Outwards = 1,
        StaircaseRight = 2,
        StaircaseLeft = 3
    }

    public enum ReleaseMode
    {
        HandSwitchTogether = 0,
        ModernReverse = 1,
        FixedAdaptive = 2
    }

    public sealed class ActuatorPairRule
    {
        public ActuatorId Actuator { get; init; }
        public int FromSlot { get; init; }
        public int ToSlot { get; init; }
        public ActuatorPairKind Kind { get; init; }
        public double MinTransitionMs { get; init; } = 0.0;

        public bool Matches(ActuatorId actuator, int fromSlot, int toSlot, bool allowSimultaneousOnly = false)
        {
            if (actuator != Actuator) return false;
            if (allowSimultaneousOnly && Kind != ActuatorPairKind.SimultaneousDoublePress) return false;
            if (FromSlot == fromSlot && ToSlot == toSlot) return true;
            if (Kind == ActuatorPairKind.SimultaneousDoublePress && FromSlot == toSlot && ToSlot == fromSlot) return true;
            return false;
        }
    }

    public sealed class Key16Slot
    {
        /// <summary>Display row-major slot index 0..15 (0..7 = Row 0 Left->Right, 8..15 = Row 1 Left->Right).</summary>
        public int SlotIndex { get; init; }
        public int DisplayRow { get; init; }
        public int DisplayCol { get; init; }
        public HandSide Hand { get; init; }
        /// <summary>0 = outermost column (pinky side), 3 = innermost column (index/thumb side).</summary>
        public int HandCol { get; init; }
        public ActuatorId DefaultActuator { get; init; }
        public ActuatorId[] CandidateActuators { get; init; }
        public VirtualKeyCode PhysicalKey { get; set; }
        public string DisplayLabel { get; set; }

        public IReadOnlyList<ActuatorId> GetEffectiveCandidates()
        {
            if (CandidateActuators != null && CandidateActuators.Length > 0)
                return CandidateActuators;
            return new[] { DefaultActuator };
        }

        public Key16Slot Clone()
        {
            return new Key16Slot
            {
                SlotIndex = SlotIndex,
                DisplayRow = DisplayRow,
                DisplayCol = DisplayCol,
                Hand = Hand,
                HandCol = HandCol,
                DefaultActuator = DefaultActuator,
                CandidateActuators = CandidateActuators != null ? (ActuatorId[])CandidateActuators.Clone() : new[] { DefaultActuator },
                PhysicalKey = PhysicalKey,
                DisplayLabel = DisplayLabel
            };
        }
    }

    /// <summary>
    /// Explicit candidate sequence specification for a single hand's 1..8 note roll.
    /// </summary>
    public sealed class HandRollSequenceSpec
    {
        public HandSide Hand { get; init; }
        public int Length { get; init; }
        public int[] SlotIndices { get; init; }
        public ReleaseMode DefaultReleaseMode { get; init; } = ReleaseMode.HandSwitchTogether;
        public double MaxHoldMs { get; init; } = 90.0;
    }

    public sealed class Key16Layout
    {
        public string PresetId { get; init; }
        public string DisplayName { get; init; }
        public bool IsReferencePreset { get; init; } = true;
        public string CalibrationNote { get; init; } = "可调参考打法（未绑定特定录像逐帧标定，支持按手癖自定义）";
        public Key16Slot[] Slots { get; init; }
        public List<ActuatorPairRule> AllowedActuatorPairs { get; init; } = new List<ActuatorPairRule>();

        /// <summary>
        /// Explicit preferred sequences for Left/Right 1..8 notes in Inwards direction (ModernColumn / LegacyRow).
        /// Other directions derive cleanly from physical column symmetry unless overridden here.
        /// </summary>
        public Dictionary<(HandSide Hand, RollingOrder Order, RollDirection Direction, int Length), int[]> SequenceOverrides { get; init; }
            = new Dictionary<(HandSide, RollingOrder, RollDirection, int), int[]>();

        public Key16Slot GetSlot(int slotIndex) => Slots[slotIndex];

        public Key16Slot GetSlotByGrid(HandSide hand, int row, int handCol)
        {
            int displayCol = hand == HandSide.Left ? handCol : (7 - handCol);
            int idx = row * 8 + displayCol;
            return Slots[idx];
        }

        public Key16Slot FindSlotByPhysicalKey(VirtualKeyCode key)
        {
            if (key == VirtualKeyCode.None) return null;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].PhysicalKey == key)
                    return Slots[i];
            }
            return null;
        }

        public IReadOnlyList<Key16Slot> GetHandSlots(HandSide hand)
        {
            var list = new List<Key16Slot>(8);
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Hand == hand)
                    list.Add(Slots[i]);
            }
            return list;
        }

        /// <summary>
        /// Returns the ordered candidate slot sequence (length 1..8) for a given hand, rolling order, and direction.
        /// Explicitly distinguishes finger rolling order from visual display order (e.g., Left Inwards 2-note: 2->E; Right Inwards 2-note: =->P).
        /// </summary>
        public int[] GetRollSequence(HandSide hand, int length, RollingOrder order, RollDirection direction, bool adaptiveTier)
        {
            int clamped = Math.Max(1, Math.Min(8, length));
            if (SequenceOverrides != null && SequenceOverrides.TryGetValue((hand, order, direction, clamped), out int[] custom) && custom != null && custom.Length == clamped)
                return (int[])custom.Clone();

            // Determine column order (handCol: 0=pinky/outer, 3=index/inner)
            bool outerToInner = direction switch
            {
                RollDirection.Inwards => true,
                RollDirection.Outwards => false,
                RollDirection.StaircaseRight => hand == HandSide.Left,
                RollDirection.StaircaseLeft => hand == HandSide.Right,
                _ => true
            };

            // Short sequences (1..4) in adaptiveTier mode prefer inner comfortable columns (index/middle/ring/pinky)
            // rather than slicing from the outermost pinky!
            if (adaptiveTier && clamped <= 4)
            {
                // Comfort columns: 1->{3}, 2->{2,3}, 3->{1,2,3}, 4->{0,1,2,3}
                int[] cols = clamped switch
                {
                    1 => new[] { 3 },
                    2 => outerToInner ? new[] { 2, 3 } : new[] { 3, 2 },
                    3 => outerToInner ? new[] { 1, 2, 3 } : new[] { 3, 2, 1 },
                    _ => outerToInner ? new[] { 0, 1, 2, 3 } : new[] { 3, 2, 1, 0 }
                };
                int[] result = new int[clamped];
                for (int i = 0; i < clamped; i++)
                    result[i] = GetSlotByGrid(hand, 0, cols[i]).SlotIndex;
                return result;
            }

            // Full 8-key expansion (5..8 notes, or non-adaptive full roll)
            int[] fullCols = outerToInner ? new[] { 0, 1, 2, 3 } : new[] { 3, 2, 1, 0 };
            var fullOrder = new List<int>(8);
            if (order == RollingOrder.ModernColumn)
            {
                // Column-by-column: top key then bottom key of each column
                foreach (int col in fullCols)
                {
                    fullOrder.Add(GetSlotByGrid(hand, 0, col).SlotIndex);
                    fullOrder.Add(GetSlotByGrid(hand, 1, col).SlotIndex);
                }
                if (clamped < 8)
                {
                    // Take the last `clamped` keys when rolling inwards so index/inner fingers finish on beat,
                    // or first `clamped` keys when rolling outwards so index initiates.
                    int start = outerToInner ? (8 - clamped) : 0;
                    return fullOrder.GetRange(start, clamped).ToArray();
                }
                return fullOrder.ToArray();
            }
            else
            {
                // LegacyRow: top row 4 keys first, then bottom row 4 keys
                foreach (int col in fullCols)
                    fullOrder.Add(GetSlotByGrid(hand, 0, col).SlotIndex);
                foreach (int col in fullCols)
                    fullOrder.Add(GetSlotByGrid(hand, 1, col).SlotIndex);
                return fullOrder.GetRange(0, clamped).ToArray();
            }
        }

        public bool HasDuplicatePhysicalKeys(out List<VirtualKeyCode> duplicates)
        {
            var seen = new HashSet<VirtualKeyCode>();
            duplicates = new List<VirtualKeyCode>();
            foreach (var s in Slots)
            {
                if (s.PhysicalKey == VirtualKeyCode.None) continue;
                if (!seen.Add(s.PhysicalKey) && !duplicates.Contains(s.PhysicalKey))
                    duplicates.Add(s.PhysicalKey);
            }
            return duplicates.Count > 0;
        }

        public List<Key16Slot> GetUnsafeSendInputSlots()
        {
            var list = new List<Key16Slot>();
            foreach (var s in Slots)
            {
                if (VirtualKeyCodeInfo.IsUnsafeForSendInput(s.PhysicalKey))
                    list.Add(s);
            }
            return list;
        }

        public string ComputeAnatomyHash()
        {
            var sb = new StringBuilder();
            sb.Append(PresetId).Append('|');
            foreach (var s in Slots)
            {
                sb.Append(s.SlotIndex).Append(':')
                  .Append((int)s.Hand).Append(':')
                  .Append((int)s.DefaultActuator).Append(':')
                  .Append(string.Join(",", s.GetEffectiveCandidates().Select(a => (int)a))).Append(':')
                  .Append((int)s.PhysicalKey).Append(';');
            }
            sb.Append("|pairs:");
            foreach (var p in AllowedActuatorPairs)
            {
                sb.Append((int)p.Actuator).Append(':').Append(p.FromSlot).Append('>').Append(p.ToSlot)
                  .Append(':').Append((int)p.Kind).Append(':').Append(p.MinTransitionMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
            }
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(hash).Replace("-", "").Substring(0, 16);
            }
        }

        public Key16Layout Clone(string newPresetId = null, string newDisplayName = null)
        {
            var clonedSlots = new Key16Slot[Slots.Length];
            for (int i = 0; i < Slots.Length; i++)
                clonedSlots[i] = Slots[i].Clone();

            var clonedPairs = new List<ActuatorPairRule>(AllowedActuatorPairs.Count);
            foreach (var p in AllowedActuatorPairs)
            {
                clonedPairs.Add(new ActuatorPairRule
                {
                    Actuator = p.Actuator,
                    FromSlot = p.FromSlot,
                    ToSlot = p.ToSlot,
                    Kind = p.Kind,
                    MinTransitionMs = p.MinTransitionMs
                });
            }

            var clonedOverrides = new Dictionary<(HandSide, RollingOrder, RollDirection, int), int[]>();
            foreach (var kv in SequenceOverrides)
                clonedOverrides[kv.Key] = (int[])kv.Value.Clone();

            return new Key16Layout
            {
                PresetId = newPresetId ?? PresetId,
                DisplayName = newDisplayName ?? DisplayName,
                IsReferencePreset = IsReferencePreset,
                CalibrationNote = CalibrationNote,
                Slots = clonedSlots,
                AllowedActuatorPairs = clonedPairs,
                SequenceOverrides = clonedOverrides
            };
        }
    }
}
