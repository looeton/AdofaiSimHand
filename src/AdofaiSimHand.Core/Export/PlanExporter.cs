using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;

namespace AdofaiSimHand.Core.Export
{
    public sealed class ReferenceSamplePoint
    {
        public int TileIndex { get; init; }
        public HandSide Hand { get; init; }
        public int TabubSize { get; init; }
        public VirtualKeyCode Key { get; init; }
    }

    public sealed class SampleComparisonReport
    {
        public int ComparedHits { get; init; }
        public double HandSwitchAgreementRate { get; init; }
        public double TabubSizeAgreementRate { get; init; }
        public double ExactKeyAgreementRate { get; init; }
    }

    public static class PlanExporter
    {
        public static string ToMarkdown(FingeringPlan plan)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine($"# AdofaiSimHand 16K 指法诊断表 — {EscapeMdLine(plan.ChartName)}");
            sb.AppendLine();
            sb.AppendLine($"- 布局预设: {EscapeMdCode(plan.LayoutPresetId)}");
            sb.AppendLine($"- 倍速: `{plan.PlaybackSpeed.ToString("F2", inv)}x` | 实际动用不同键数: `{plan.DistinctKeysUsedCount}` | 总动作数: `{plan.Hits.Count}`");
            sb.AppendLine($"- 可自动执行: `{(plan.CanAutoExecute ? "是" : "否（存在不可解冲突或配置错误）")}`");
            sb.AppendLine();

            if (plan.Diagnostics.Count > 0)
            {
                sb.AppendLine("## 物理冲突与诊断警告");
                foreach (var d in plan.Diagnostics)
                    sb.AppendLine($"- **[砖 #{d.TileIndex} / Action #{d.ActionIndex}] {EscapeMdCode(d.Code)}**: {EscapeMdLine(d.Message)}");
                sb.AppendLine();
            }

            sb.AppendLine("| Action | Tile | 1x时刻(ms) | 实际时刻(ms) | 抬起时刻(ms) | Tabub | 档位 | 手 | 施力部位 | 键位 | 可执行 | 选择原因 | 诊断 |");
            sb.AppendLine("|---:|---:|---:|---:|---:|:---:|:---:|:---:|:---:|:---:|:---:|---|---|");
            foreach (var h in plan.Hits)
            {
                sb.Append("| ").Append(h.ActionIndex)
                  .Append(" | #").Append(h.TileIndex)
                  .Append(" | ").Append((h.TargetTime1xSec * 1000.0).ToString("F1", inv))
                  .Append(" | ").Append((h.PressTimeSec * 1000.0).ToString("F1", inv))
                  .Append(" | ").Append((h.ReleaseTimeSec * 1000.0).ToString("F1", inv))
                  .Append(" | T").Append(h.TabubId).Append("(").Append(h.IndexInTabub + 1).Append("/").Append(h.TabubLength).Append(")")
                  .Append(" | ").Append(h.ActiveTier)
                  .Append(" | ").Append(h.AssignedHand == HandSide.Left ? "左" : "右")
                  .Append(" | ").Append(h.ResolvedActuator)
                  .Append(" | ").Append(EscapeMdTableCode(h.KeyLabel))
                  .Append(" | ").Append(h.IsExecutable ? "YES" : "**NO**")
                  .Append(" | ").Append(EscapeMd(h.SelectionReason))
                  .Append(" | ").Append(EscapeMd(h.DiagnosticWarning ?? ""))
                  .AppendLine(" |");
            }
            return sb.ToString();
        }

        public static string ToCsv(FingeringPlan plan)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("ActionIndex,TileIndex,TargetTime1xMs,PressTimeMs,ReleaseTimeMs,TabubId,TabubLen,IndexInTabub,Tier,Hand,Actuator,Key,Executable,SelectionReason,DiagnosticWarning");
            foreach (var h in plan.Hits)
            {
                sb.Append(h.ActionIndex).Append(',')
                  .Append(h.TileIndex).Append(',')
                  .Append((h.TargetTime1xSec * 1000.0).ToString("F2", inv)).Append(',')
                  .Append((h.PressTimeSec * 1000.0).ToString("F2", inv)).Append(',')
                  .Append((h.ReleaseTimeSec * 1000.0).ToString("F2", inv)).Append(',')
                  .Append(h.TabubId).Append(',')
                  .Append(h.TabubLength).Append(',')
                  .Append(h.IndexInTabub).Append(',')
                  .Append(h.ActiveTier).Append(',')
                  .Append(h.AssignedHand).Append(',')
                  .Append(h.ResolvedActuator).Append(',')
                  .Append(CsvEscape(h.KeyLabel)).Append(',')
                  .Append(h.IsExecutable ? "true" : "false").Append(',')
                  .Append(CsvEscape(h.SelectionReason)).Append(',')
                  .AppendLine(CsvEscape(h.DiagnosticWarning ?? ""));
            }
            return sb.ToString();
        }

        public static string ToJson(FingeringPlan plan)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"chartName\": {JsonStr(plan.ChartName)},");
            sb.AppendLine($"  \"layoutPresetId\": {JsonStr(plan.LayoutPresetId)},");
            sb.AppendLine($"  \"playbackSpeed\": {JsonNum(plan.PlaybackSpeed, "F4", inv)},");
            sb.AppendLine($"  \"distinctKeysUsed\": {plan.DistinctKeysUsedCount},");
            sb.AppendLine($"  \"canAutoExecute\": {(plan.CanAutoExecute ? "true" : "false")},");
            sb.AppendLine("  \"hits\": [");
            for (int i = 0; i < plan.Hits.Count; i++)
            {
                var h = plan.Hits[i];
                sb.Append("    {")
                  .Append($"\"action\":{h.ActionIndex},")
                  .Append($"\"tile\":{h.TileIndex},")
                  .Append($"\"target1xMs\":{JsonNum(h.TargetTime1xSec * 1000.0, "F2", inv)},")
                  .Append($"\"pressMs\":{JsonNum(h.PressTimeSec * 1000.0, "F2", inv)},")
                  .Append($"\"releaseMs\":{JsonNum(h.ReleaseTimeSec * 1000.0, "F2", inv)},")
                  .Append($"\"tabub\":{h.TabubId},")
                  .Append($"\"hand\":{JsonStr(h.AssignedHand.ToString())},")
                  .Append($"\"actuator\":{JsonStr(h.ResolvedActuator.ToString())},")
                  .Append($"\"key\":{JsonStr(h.KeyLabel)},")
                  .Append($"\"executable\":{(h.IsExecutable ? "true" : "false")},")
                  .Append($"\"reason\":{JsonStr(h.SelectionReason)}")
                  .Append("}")
                  .AppendLine(i + 1 < plan.Hits.Count ? "," : "");
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        public static SampleComparisonReport CompareWithReferenceSample(
            FingeringPlan plan,
            IReadOnlyList<ReferenceSamplePoint> sample)
        {
            if (plan == null || sample == null || sample.Count == 0)
                return new SampleComparisonReport();

            int compared = 0;
            int handSwitchTransitions = 0;
            int handSwitchMatched = 0;
            int tabubMatched = 0;
            int keyMatched = 0;

            var hitsByTile = new Dictionary<int, List<PlannedHit>>();
            foreach (var h in plan.Hits)
            {
                if (!hitsByTile.TryGetValue(h.TileIndex, out var list))
                {
                    list = new List<PlannedHit>(1);
                    hitsByTile[h.TileIndex] = list;
                }
                list.Add(h);
            }

            var sampleIndicesByTile = new Dictionary<int, List<int>>();
            for (int i = 0; i < sample.Count; i++)
            {
                int tileIdx = sample[i].TileIndex;
                if (!hitsByTile.ContainsKey(tileIdx)) continue;
                if (!sampleIndicesByTile.TryGetValue(tileIdx, out var sList))
                {
                    sList = new List<int>(1);
                    sampleIndicesByTile[tileIdx] = sList;
                }
                sList.Add(i);
            }

            // Match multi-member chords 1-to-1 per tile (order-independent, never reusing a PlannedHit).
            var matchedPlanHits = new PlannedHit[sample.Count];
            foreach (var kv in sampleIndicesByTile)
            {
                var planHits = hitsByTile[kv.Key];
                var sampleIndices = kv.Value;
                var usedPlan = new bool[planHits.Count];

                void AssignPass(Func<ReferenceSamplePoint, PlannedHit, bool> predicate)
                {
                    for (int si = 0; si < sampleIndices.Count; si++)
                    {
                        int sIdx = sampleIndices[si];
                        if (matchedPlanHits[sIdx] != null) continue;
                        var sp = sample[sIdx];
                        for (int pi = 0; pi < planHits.Count; pi++)
                        {
                            if (usedPlan[pi]) continue;
                            if (predicate(sp, planHits[pi]))
                            {
                                usedPlan[pi] = true;
                                matchedPlanHits[sIdx] = planHits[pi];
                                break;
                            }
                        }
                    }
                }

                AssignPass((sp, ph) => ph.PhysicalKey == sp.Key && ph.AssignedHand == sp.Hand && ph.TabubLength == sp.TabubSize);
                AssignPass((sp, ph) => ph.PhysicalKey == sp.Key);
                AssignPass((sp, ph) => ph.AssignedHand == sp.Hand && ph.TabubLength == sp.TabubSize);
                AssignPass((sp, ph) => ph.AssignedHand == sp.Hand);
                AssignPass((sp, ph) => ph.TabubLength == sp.TabubSize);
                AssignPass((_, _) => true);
            }

            PlannedHit prevPlan = null;
            ReferenceSamplePoint prevRef = null;
            for (int i = 0; i < sample.Count; i++)
            {
                var ph = matchedPlanHits[i];
                if (ph == null) continue;
                var sp = sample[i];

                compared++;
                if (ph.TabubLength == sp.TabubSize) tabubMatched++;
                if (ph.PhysicalKey == sp.Key) keyMatched++;

                if (prevPlan != null && prevRef != null)
                {
                    handSwitchTransitions++;
                    bool planSwitched = ph.AssignedHand != prevPlan.AssignedHand;
                    bool refSwitched = sp.Hand != prevRef.Hand;
                    if (planSwitched == refSwitched) handSwitchMatched++;
                }

                prevPlan = ph;
                prevRef = sp;
            }

            return new SampleComparisonReport
            {
                ComparedHits = compared,
                HandSwitchAgreementRate = handSwitchTransitions > 0 ? (double)handSwitchMatched / handSwitchTransitions : 1.0,
                TabubSizeAgreementRate = compared > 0 ? (double)tabubMatched / compared : 0.0,
                ExactKeyAgreementRate = compared > 0 ? (double)keyMatched / compared : 0.0
            };
        }

        private static string EscapeMdLine(string s)
            => (s ?? "").Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");

        private static string EscapeMd(string s)
            => EscapeMdLine(s).Replace("|", "\\|");

        private static string EscapeMdCode(string s)
        {
            string clean = EscapeMdLine(s);
            if (clean.IndexOf('`') < 0)
                return "`" + clean + "`";
            return "`` " + clean.Replace("``", "` `") + " ``";
        }

        private static string EscapeMdTableCode(string s)
            => EscapeMdCode(s).Replace("|", "\\|");

        private static string CsvEscape(string s)
        {
            s = s ?? "";
            if (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private static string JsonNum(double v, string fmt, CultureInfo inv)
            => PlannerSettings.IsFinite(v) ? v.ToString(fmt, inv) : "null";

        private static string JsonStr(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "\"\"";

            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
