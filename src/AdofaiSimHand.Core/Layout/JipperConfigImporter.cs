using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Json;

namespace AdofaiSimHand.Core.Layout
{
    public sealed class JipperImportPreview
    {
        public bool Success { get; init; }
        public string SourceLabel { get; init; }
        public Key16Layout PreviewLayout { get; init; }
        public List<string> Warnings { get; init; } = new List<string>();
        public string ErrorMessage { get; init; }
    }

    /// <summary>
    /// Imports key16 arrays from JipperResourcePack 1.6.0.0 or standalone JipperKeyViewer JSON settings,
    /// accurately applying BackSequence16 = [12, 13, 9, 8, 10, 11, 14, 15] to reconstruct visual display order.
    /// </summary>
    public static class JipperConfigImporter
    {
        /// <summary>
        /// Exact storage-to-display index mapping for JipperResourcePack / JipperKeyViewer 16K bottom row.
        /// Front row uses storage indices [0..7]; back row displays indices [12, 13, 9, 8, 10, 11, 14, 15].
        /// </summary>
        public static readonly int[] BackSequence16 = { 12, 13, 9, 8, 10, 11, 14, 15 };

        public static JipperImportPreview BuildPreviewFromKey16Array(
            IReadOnlyList<VirtualKeyCode> rawKey16,
            string sourceLabel = "JipperResourcePack",
            IReadOnlyList<string> rawLabels = null)
        {
            if (rawKey16 == null || rawKey16.Count < 16)
            {
                return new JipperImportPreview
                {
                    Success = false,
                    SourceLabel = sourceLabel,
                    ErrorMessage = $"Expected 16 keys in key16 array, got {rawKey16?.Count ?? 0}."
                };
            }

            var layout = Key16Presets.CreateJipper16KJrpDefault().Clone(
                "Imported_" + sourceLabel,
                $"导入自 {sourceLabel} (待确认预览)");

            var warnings = new List<string>();
            // Front row: display slots 0..7 <- storage 0..7
            for (int col = 0; col < 8; col++)
            {
                VirtualKeyCode k = rawKey16[col];
                layout.Slots[col].PhysicalKey = k;
                string customLabel = rawLabels != null && col < rawLabels.Count ? rawLabels[col] : null;
                layout.Slots[col].DisplayLabel = !string.IsNullOrWhiteSpace(customLabel)
                    ? customLabel.Trim()
                    : VirtualKeyCodeInfo.ToShortLabel(k);
            }

            // Back row: display slots 8..15 <- storage BackSequence16[0..7]
            for (int col = 0; col < 8; col++)
            {
                int rawIdx = BackSequence16[col];
                VirtualKeyCode k = rawKey16[rawIdx];
                layout.Slots[8 + col].PhysicalKey = k;
                string customLabel = rawLabels != null && rawIdx < rawLabels.Count ? rawLabels[rawIdx] : null;
                layout.Slots[8 + col].DisplayLabel = !string.IsNullOrWhiteSpace(customLabel)
                    ? customLabel.Trim()
                    : VirtualKeyCodeInfo.ToShortLabel(k);
            }

            if (layout.HasDuplicatePhysicalKeys(out var dupes))
                warnings.Add("导入的 16 键存在重复按键: " + string.Join(", ", dupes));

            var unsafeKeys = layout.GetUnsafeSendInputSlots();
            if (unsafeKeys.Count > 0)
            {
                var names = new List<string>();
                foreach (var s in unsafeKeys) names.Add(s.DisplayLabel);
                warnings.Add("包含锁定/修饰键（仅安全内注入/纯提示可原样使用，SendInput 需切换安全映射）: " + string.Join(", ", names));
            }

            return new JipperImportPreview
            {
                Success = true,
                SourceLabel = sourceLabel,
                PreviewLayout = layout,
                Warnings = warnings
            };
        }

        public static JipperImportPreview BuildPreviewFromJson(string jsonText, string sourceLabel = "Jipper JSON")
        {
            try
            {
                var root = LenientJson.Parse(jsonText) as Dictionary<string, object>;
                if (root == null)
                    return new JipperImportPreview { Success = false, SourceLabel = sourceLabel, ErrorMessage = "JSON root is not an object." };

                List<object> rawList = FindKey16Array(root);
                if (rawList == null || rawList.Count < 16)
                    return new JipperImportPreview { Success = false, SourceLabel = sourceLabel, ErrorMessage = "Could not find a 16-element 'key16' array in JSON." };

                var keys = new VirtualKeyCode[16];
                var warnings = new List<string>();
                for (int i = 0; i < 16; i++)
                {
                    object item = rawList[i];
                    if (item is double d)
                    {
                        int iv = (int)Math.Round(d);
                        keys[i] = Enum.IsDefined(typeof(VirtualKeyCode), iv) ? (VirtualKeyCode)iv : VirtualKeyCode.None;
                    }
                    else if (item is string str && VirtualKeyCodeInfo.TryParseUnityKeyName(str, out var parsed))
                    {
                        keys[i] = parsed;
                    }
                    else
                    {
                        keys[i] = VirtualKeyCode.None;
                        warnings.Add($"key16[{i}] 无法解析值 '{item}'，已置空。");
                    }
                }

                List<string> labels = null;
                if (root.TryGetValue("key16Text", out object lblObj) && lblObj is List<object> lblList)
                {
                    labels = new List<string>(lblList.Count);
                    foreach (var l in lblList) labels.Add(l?.ToString() ?? "");
                }

                var preview = BuildPreviewFromKey16Array(keys, sourceLabel, labels);
                preview.Warnings.InsertRange(0, warnings);
                return preview;
            }
            catch (Exception ex)
            {
                return new JipperImportPreview { Success = false, SourceLabel = sourceLabel, ErrorMessage = ex.Message };
            }
        }

        private static List<object> FindKey16Array(Dictionary<string, object> obj)
        {
            if (obj.TryGetValue("key16", out object val) && val is List<object> list)
                return list;
            foreach (var kv in obj)
            {
                if (kv.Value is Dictionary<string, object> nested)
                {
                    var found = FindKey16Array(nested);
                    if (found != null) return found;
                }
            }
            return null;
        }
    }
}
