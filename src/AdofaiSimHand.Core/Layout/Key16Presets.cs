using System;
using System.Collections.Generic;
using System.Linq;

namespace AdofaiSimHand.Core.Layout
{
    public static class Key16Presets
    {
        public static Key16Layout CreateById(string presetId)
        {
            switch (presetId)
            {
                case "Jipper16K_RShift": return CreateJipper16KRShift();
                case "QwertyUpperMid16K": return CreateQwertyUpperMid16K();
                case "QwertyMidLower16K": return CreateQwertyMidLower16K();
                case "Jipper16K_JrpDefault":
                default:
                    return CreateJipper16KJrpDefault();
            }
        }

        public static IReadOnlyList<(string Id, string Name)> GetAllPresetInfo() => new[]
        {
            ("Jipper16K_JrpDefault", "Jipper 16K (JRP 默认: 右下 H)"),
            ("Jipper16K_RShift", "Jipper 16K (变体: 右下 RShift)"),
            ("QwertyUpperMid16K", "标准字母区中上排 (QWER/ASDF + UIOP/JKL;)"),
            ("QwertyMidLower16K", "标准字母区中下排 (ASDF/ZXCV + HJKL/NM,.)")
        };

        /// <summary>
        /// Exact match for JipperResourcePack 1.6.0.0 key16 display layout:
        /// Row 0: Tab, 1, 2, E  |  P, =, Backspace, \
        /// Row 1: CapsLock, LShift, C, Space  |  Comma, Period, Return, H
        /// </summary>
        public static Key16Layout CreateJipper16KJrpDefault()
        {
            var top = new[]
            {
                (VirtualKeyCode.Tab, ActuatorId.LeftPinky, new[] { ActuatorId.LeftPinky }),
                (VirtualKeyCode.Alpha1, ActuatorId.LeftRing, new[] { ActuatorId.LeftRing }),
                (VirtualKeyCode.Alpha2, ActuatorId.LeftMiddle, new[] { ActuatorId.LeftMiddle }),
                (VirtualKeyCode.E, ActuatorId.LeftIndex, new[] { ActuatorId.LeftIndex }),
                (VirtualKeyCode.P, ActuatorId.RightIndex, new[] { ActuatorId.RightIndex }),
                (VirtualKeyCode.Equals, ActuatorId.RightMiddle, new[] { ActuatorId.RightMiddle }),
                (VirtualKeyCode.Backspace, ActuatorId.RightRing, new[] { ActuatorId.RightRing }),
                (VirtualKeyCode.Backslash, ActuatorId.RightPinky, new[] { ActuatorId.RightPinky }),
            };

            // Bottom row: explicit single default actuator per slot (with optional candidate actuator for ergonomic resolution).
            // CapsLock/LShift are palm/outer-pinky cluster; C/Space are thumb/index-alt cluster.
            var bottom = new[]
            {
                (VirtualKeyCode.CapsLock, ActuatorId.LeftPalm, new[] { ActuatorId.LeftPalm, ActuatorId.LeftPinky }),
                (VirtualKeyCode.LeftShift, ActuatorId.LeftPalm, new[] { ActuatorId.LeftPalm, ActuatorId.LeftRing }),
                (VirtualKeyCode.C, ActuatorId.LeftThumb, new[] { ActuatorId.LeftThumb, ActuatorId.LeftIndex }),
                (VirtualKeyCode.Space, ActuatorId.LeftThumb, new[] { ActuatorId.LeftThumb }),
                (VirtualKeyCode.Comma, ActuatorId.RightThumb, new[] { ActuatorId.RightThumb }),
                (VirtualKeyCode.Period, ActuatorId.RightThumb, new[] { ActuatorId.RightThumb, ActuatorId.RightIndex }),
                (VirtualKeyCode.Return, ActuatorId.RightPalm, new[] { ActuatorId.RightPalm, ActuatorId.RightRing }),
                (VirtualKeyCode.H, ActuatorId.RightPalm, new[] { ActuatorId.RightPalm, ActuatorId.RightPinky }),
            };

            var slots = BuildSlots(top, bottom);
            var layout = new Key16Layout
            {
                PresetId = "Jipper16K_JrpDefault",
                DisplayName = "Jipper 16K (JRP 默认)",
                IsReferencePreset = true,
                CalibrationNote = "可调参考打法：严格匹配 JipperResourcePack 1.6.0.0 key16 + BackSequence16 显示排布；实际物理键可能因个人键盘重映射而异。",
                Slots = slots,
                AllowedActuatorPairs = new List<ActuatorPairRule>
                {
                    // Explicit roll/slide pairs on lower palm/thumb clusters (Inwards & Outwards; >=2.0ms supports real 3.7ms 16K pseudos while still blocking 0ms unwhitelisted simultaneous chords):
                    new ActuatorPairRule { Actuator = ActuatorId.LeftPalm, FromSlot = 8, ToSlot = 9, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.LeftPalm, FromSlot = 9, ToSlot = 8, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.LeftThumb, FromSlot = 10, ToSlot = 11, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.LeftThumb, FromSlot = 11, ToSlot = 10, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.RightPalm, FromSlot = 15, ToSlot = 14, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.RightPalm, FromSlot = 14, ToSlot = 15, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.RightThumb, FromSlot = 13, ToSlot = 12, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                    new ActuatorPairRule { Actuator = ActuatorId.RightThumb, FromSlot = 12, ToSlot = 13, Kind = ActuatorPairKind.RollSlide, MinTransitionMs = 2.0 },
                }
            };
            return layout;
        }

        public static Key16Layout CreateJipper16KRShift()
        {
            var layout = CreateJipper16KJrpDefault().Clone("Jipper16K_RShift", "Jipper 16K (右下 RShift)");
            layout.Slots[15].PhysicalKey = VirtualKeyCode.RightShift;
            layout.Slots[15].DisplayLabel = VirtualKeyCodeInfo.ToShortLabel(VirtualKeyCode.RightShift);
            return layout;
        }

        /// <summary>
        /// Standard QWERTY Upper+Home rows:
        /// Row 0: Q W E R | U I O P
        /// Row 1: A S D F | J K L ;
        /// Each column strictly shares ONE finger ActuatorId and AllowedActuatorPairs is EMPTY by default,
        /// preventing physically impossible same-finger overlapping Q(0ms)+A(10ms) sequences.
        /// </summary>
        public static Key16Layout CreateQwertyUpperMid16K()
        {
            var top = new[]
            {
                (VirtualKeyCode.Q, ActuatorId.LeftPinky, new[] { ActuatorId.LeftPinky }),
                (VirtualKeyCode.W, ActuatorId.LeftRing, new[] { ActuatorId.LeftRing }),
                (VirtualKeyCode.E, ActuatorId.LeftMiddle, new[] { ActuatorId.LeftMiddle }),
                (VirtualKeyCode.R, ActuatorId.LeftIndex, new[] { ActuatorId.LeftIndex }),
                (VirtualKeyCode.U, ActuatorId.RightIndex, new[] { ActuatorId.RightIndex }),
                (VirtualKeyCode.I, ActuatorId.RightMiddle, new[] { ActuatorId.RightMiddle }),
                (VirtualKeyCode.O, ActuatorId.RightRing, new[] { ActuatorId.RightRing }),
                (VirtualKeyCode.P, ActuatorId.RightPinky, new[] { ActuatorId.RightPinky }),
            };
            var bottom = new[]
            {
                (VirtualKeyCode.A, ActuatorId.LeftPinky, new[] { ActuatorId.LeftPinky }),
                (VirtualKeyCode.S, ActuatorId.LeftRing, new[] { ActuatorId.LeftRing }),
                (VirtualKeyCode.D, ActuatorId.LeftMiddle, new[] { ActuatorId.LeftMiddle }),
                (VirtualKeyCode.F, ActuatorId.LeftIndex, new[] { ActuatorId.LeftIndex }),
                (VirtualKeyCode.J, ActuatorId.RightIndex, new[] { ActuatorId.RightIndex }),
                (VirtualKeyCode.K, ActuatorId.RightMiddle, new[] { ActuatorId.RightMiddle }),
                (VirtualKeyCode.L, ActuatorId.RightRing, new[] { ActuatorId.RightRing }),
                (VirtualKeyCode.Semicolon, ActuatorId.RightPinky, new[] { ActuatorId.RightPinky }),
            };
            return new Key16Layout
            {
                PresetId = "QwertyUpperMid16K",
                DisplayName = "标准字母区中上排 (QWER/ASDF + UIOP/JKL;)",
                IsReferencePreset = true,
                CalibrationNote = "可调参考打法：同列上下默认绑定同一手指且禁止未授权同指双压/滑压，防止产出反人类重叠指法。",
                Slots = BuildSlots(top, bottom),
                AllowedActuatorPairs = new List<ActuatorPairRule>()
            };
        }

        public static Key16Layout CreateQwertyMidLower16K()
        {
            var top = new[]
            {
                (VirtualKeyCode.A, ActuatorId.LeftPinky, new[] { ActuatorId.LeftPinky }),
                (VirtualKeyCode.S, ActuatorId.LeftRing, new[] { ActuatorId.LeftRing }),
                (VirtualKeyCode.D, ActuatorId.LeftMiddle, new[] { ActuatorId.LeftMiddle }),
                (VirtualKeyCode.F, ActuatorId.LeftIndex, new[] { ActuatorId.LeftIndex }),
                (VirtualKeyCode.H, ActuatorId.RightIndex, new[] { ActuatorId.RightIndex }),
                (VirtualKeyCode.J, ActuatorId.RightMiddle, new[] { ActuatorId.RightMiddle }),
                (VirtualKeyCode.K, ActuatorId.RightRing, new[] { ActuatorId.RightRing }),
                (VirtualKeyCode.L, ActuatorId.RightPinky, new[] { ActuatorId.RightPinky }),
            };
            var bottom = new[]
            {
                (VirtualKeyCode.Z, ActuatorId.LeftPinky, new[] { ActuatorId.LeftPinky }),
                (VirtualKeyCode.X, ActuatorId.LeftRing, new[] { ActuatorId.LeftRing }),
                (VirtualKeyCode.C, ActuatorId.LeftMiddle, new[] { ActuatorId.LeftMiddle, ActuatorId.LeftThumb }),
                (VirtualKeyCode.V, ActuatorId.LeftIndex, new[] { ActuatorId.LeftIndex, ActuatorId.LeftThumb }),
                (VirtualKeyCode.N, ActuatorId.RightIndex, new[] { ActuatorId.RightIndex, ActuatorId.RightThumb }),
                (VirtualKeyCode.M, ActuatorId.RightMiddle, new[] { ActuatorId.RightMiddle, ActuatorId.RightThumb }),
                (VirtualKeyCode.Comma, ActuatorId.RightRing, new[] { ActuatorId.RightRing }),
                (VirtualKeyCode.Period, ActuatorId.RightPinky, new[] { ActuatorId.RightPinky }),
            };
            return new Key16Layout
            {
                PresetId = "QwertyMidLower16K",
                DisplayName = "标准字母区中下排 (ASDF/ZXCV + HJKL/NM,.)",
                IsReferencePreset = true,
                CalibrationNote = "可调参考打法：中下排字母区布局，默认禁止未授权同指双压。",
                Slots = BuildSlots(top, bottom),
                AllowedActuatorPairs = new List<ActuatorPairRule>()
            };
        }

        /// <summary>
        /// Builds an upfront SendInput-safe layout by replacing any lock/modifier/hotkey-conflicting keys
        /// BEFORE planning (never silently dropping keys at send time).
        /// </summary>
        public static (Key16Layout SafeLayout, List<(int SlotIndex, VirtualKeyCode OldKey, VirtualKeyCode NewKey)> RemappedKeys)
            CreateSendInputSafeMapping(Key16Layout source, ISet<VirtualKeyCode> reservedHotkeys = null)
        {
            var safe = source.Clone(source.PresetId + "_SendInputSafe", source.DisplayName + " [SendInput安全映射]");
            var used = new HashSet<VirtualKeyCode>();
            if (reservedHotkeys != null)
            {
                foreach (var hk in reservedHotkeys) used.Add(hk);
            }

            // Collect currently safe keys first to avoid colliding with them.
            var needsReplacement = new List<int>();
            for (int i = 0; i < safe.Slots.Length; i++)
            {
                var k = safe.Slots[i].PhysicalKey;
                bool conflict = VirtualKeyCodeInfo.IsUnsafeForSendInput(k)
                                || VirtualKeyCodeInfo.IsDefaultFootKey(k)
                                || (reservedHotkeys != null && reservedHotkeys.Contains(k))
                                || !used.Add(k);
                if (conflict)
                    needsReplacement.Add(i);
            }

            VirtualKeyCode[] fallbackPool =
            {
                VirtualKeyCode.Q, VirtualKeyCode.W, VirtualKeyCode.A, VirtualKeyCode.S,
                VirtualKeyCode.D, VirtualKeyCode.F, VirtualKeyCode.G, VirtualKeyCode.Z,
                VirtualKeyCode.X, VirtualKeyCode.V, VirtualKeyCode.B, VirtualKeyCode.N,
                VirtualKeyCode.M, VirtualKeyCode.J, VirtualKeyCode.K, VirtualKeyCode.L,
                VirtualKeyCode.U, VirtualKeyCode.I, VirtualKeyCode.O, VirtualKeyCode.R,
                VirtualKeyCode.T, VirtualKeyCode.Y, VirtualKeyCode.Semicolon, VirtualKeyCode.Quote,
                VirtualKeyCode.LeftBracket, VirtualKeyCode.RightBracket, VirtualKeyCode.Slash,
                VirtualKeyCode.Alpha3, VirtualKeyCode.Alpha4, VirtualKeyCode.Alpha5, VirtualKeyCode.Alpha6
            };

            var remapped = new List<(int, VirtualKeyCode, VirtualKeyCode)>();
            int poolCursor = 0;
            foreach (int slotIdx in needsReplacement)
            {
                VirtualKeyCode oldKey = safe.Slots[slotIdx].PhysicalKey;
                VirtualKeyCode chosen = VirtualKeyCode.None;
                while (poolCursor < fallbackPool.Length)
                {
                    var cand = fallbackPool[poolCursor++];
                    if (!VirtualKeyCodeInfo.IsUnsafeForSendInput(cand) && used.Add(cand))
                    {
                        chosen = cand;
                        break;
                    }
                }
                if (chosen == VirtualKeyCode.None)
                    throw new InvalidOperationException("No safe fallback key remaining for SendInput mapping.");

                safe.Slots[slotIdx].PhysicalKey = chosen;
                safe.Slots[slotIdx].DisplayLabel = VirtualKeyCodeInfo.ToShortLabel(chosen);
                remapped.Add((slotIdx, oldKey, chosen));
            }

            return (safe, remapped);
        }

        private static Key16Slot[] BuildSlots(
            (VirtualKeyCode Key, ActuatorId DefaultAct, ActuatorId[] Cands)[] top,
            (VirtualKeyCode Key, ActuatorId DefaultAct, ActuatorId[] Cands)[] bottom)
        {
            var slots = new Key16Slot[16];
            for (int col = 0; col < 8; col++)
            {
                HandSide hand = col < 4 ? HandSide.Left : HandSide.Right;
                int handCol = hand == HandSide.Left ? col : (7 - col);
                slots[col] = new Key16Slot
                {
                    SlotIndex = col,
                    DisplayRow = 0,
                    DisplayCol = col,
                    Hand = hand,
                    HandCol = handCol,
                    DefaultActuator = top[col].DefaultAct,
                    CandidateActuators = top[col].Cands,
                    PhysicalKey = top[col].Key,
                    DisplayLabel = VirtualKeyCodeInfo.ToShortLabel(top[col].Key)
                };
                slots[8 + col] = new Key16Slot
                {
                    SlotIndex = 8 + col,
                    DisplayRow = 1,
                    DisplayCol = col,
                    Hand = hand,
                    HandCol = handCol,
                    DefaultActuator = bottom[col].DefaultAct,
                    CandidateActuators = bottom[col].Cands,
                    PhysicalKey = bottom[col].Key,
                    DisplayLabel = VirtualKeyCodeInfo.ToShortLabel(bottom[col].Key)
                };
            }
            return slots;
        }
    }
}
