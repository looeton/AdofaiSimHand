using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Core.Chart
{
    /// <summary>
    /// Resolves the effective allowed key slots and global distinct key limit from:
    /// 1) Game-allowed keys, 2) External mod limits (e.g. AdofaiTweaks ActiveKeys / ActiveAsyncKeys),
    /// 3) Player's practice key ceiling. Preserves total-key conservation without forcing 2+2 symmetry.
    /// </summary>
    public static class KeyBudgetResolver
    {
        public static EffectiveKeyBudget Resolve(Key16Layout layout, KeyBudgetConfig config)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            config = config ?? new KeyBudgetConfig();

            var allowedSlots = new HashSet<int>();
            var allowedKeys = new HashSet<VirtualKeyCode>();
            var diagnostics = new List<string>();

            for (int i = 0; i < layout.Slots.Length; i++)
            {
                var slot = layout.Slots[i];
                var key = slot.PhysicalKey;
                if (key == VirtualKeyCode.None) continue;

                if (config.GameAllowedKeys != null && config.GameAllowedKeys.Count > 0 && !config.GameAllowedKeys.Contains(key))
                    continue;
                if (config.ExternalModAllowedKeys != null && config.ExternalModAllowedKeys.Count > 0 && !config.ExternalModAllowedKeys.Contains(key))
                    continue;

                allowedSlots.Add(slot.SlotIndex);
                allowedKeys.Add(key);
            }

            int practiceCap = (config.PracticeMaxTotalKeys <= 0 || config.PracticeMaxTotalKeys > 16)
                ? 16
                : config.PracticeMaxTotalKeys;

            int totalLimit = Math.Min(allowedKeys.Count, practiceCap);
            if (allowedSlots.Count == 0)
            {
                diagnostics.Add("有效键池为空：当前布局与游戏/外部限键器交集为 0，无法排出合法指法。");
            }
            else if (totalLimit < practiceCap && config.ExternalModAllowedKeys != null)
            {
                diagnostics.Add($"外部限键交集仅余 {allowedKeys.Count} 颗可用键（{(config.IsAsyncInputMode ? "异步" : "同步")}键池），总键上限收缩为 {totalLimit}。");
            }

            var sb = new StringBuilder();
            sb.Append("L").Append(totalLimit).Append('|');
            foreach (int s in allowedSlots.OrderBy(x => x))
                sb.Append(s).Append(':').Append((int)layout.Slots[s].PhysicalKey).Append(',');

            string poolHash;
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                poolHash = BitConverter.ToString(bytes).Replace("-", "").Substring(0, 12);
            }

            return new EffectiveKeyBudget
            {
                AllowedSlotIndices = allowedSlots,
                AllowedPhysicalKeys = allowedKeys,
                TotalDistinctKeyLimit = totalLimit,
                PoolHash = poolHash,
                Diagnostics = diagnostics
            };
        }
    }
}
