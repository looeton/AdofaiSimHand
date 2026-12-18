using System;
using System.Collections.Generic;
using System.Linq;
using AdofaiSimHand.Core.Chart;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using AdofaiSimHand.Mod.Game;
using AdofaiSimHand.Mod.Runtime;
using UnityEngine;

namespace AdofaiSimHand.Mod.UI
{
    /// <summary>
    /// Tabbed UMM IMGUI configuration panel covering:
    /// 0: Mode, Hotkeys & M3 Gate | 1: 16K Layout & JRP Preview Import | 2: 16K Rules & Conflict Alerts
    /// 3: Per-Tile Overrides | 4: HUD, Export & Isolation A/B Audit Log
    /// </summary>
    public static class ModSettingsGui
    {
        private static int _activeTab;
        private static readonly string[] Tabs = { "运行模式", "16键位与导入", "指法与物理规则", "局部段落覆写", "HUD与导出" };

        private static int _capturingSlot = -1;
        public static bool IsCapturingKey => _capturingSlot >= 0;
        public static void CancelKeyCapture() { _capturingSlot = -1; }
        private static JipperImportPreview _pendingImportPreview;
        private static string _statusBanner = "";
        private static bool _pendingPlanRebuild;
        private static bool _pendingSettingsSave;
        private static float _pendingFlushAtUnscaled;
        private const float SliderDebounceSec = 0.18f;

        public static void FlushPendingChanges()
        {
            if (!_pendingPlanRebuild && !_pendingSettingsSave)
                return;
            bool needRebuild = _pendingPlanRebuild;
            bool needSave = _pendingSettingsSave;
            _pendingPlanRebuild = false;
            _pendingSettingsSave = false;
            if (needRebuild)
                SimHandController.Instance?.InvalidateAndRebuildPlan(false);
            if (needSave)
                Main.Settings?.Save(Main.ModDir);
        }

        private static void ScheduleDeferredChange(bool requiresPlanRebuild)
        {
            if (requiresPlanRebuild) _pendingPlanRebuild = true;
            _pendingSettingsSave = true;
            _pendingFlushAtUnscaled = Time.unscaledTime + SliderDebounceSec;
        }

        private static void FlushPendingIfReady()
        {
            if (!_pendingPlanRebuild && !_pendingSettingsSave)
                return;
            if (!UnityEngine.Input.GetMouseButton(0) || Time.unscaledTime >= _pendingFlushAtUnscaled)
                FlushPendingChanges();
        }

        // New tile override form state
        private static string _ovStartStr = "1";
        private static string _ovEndStr = "-1";
        private static int _ovHandChoice = 0; // 0=不变, 1=左, 2=右
        private static string _ovTabubCapStr = "";

        public static void Draw()
        {
            var s = Main.Settings;
            var ctrl = SimHandController.Instance;
            if (s == null) return;

            ctrl?.JrpAdapter?.EnsureBound();

            int nextTab = GUILayout.Toolbar(_activeTab, Tabs);
            if (nextTab != _activeTab)
            {
                FlushPendingChanges();
                _activeTab = nextTab;
                _capturingSlot = -1;
            }
            GUILayout.Space(8);

            if (!string.IsNullOrEmpty(s.LoadWarning))
            {
                GUILayout.BeginHorizontal("box");
                GUILayout.Label("<color=yellow><b>[配置恢复提示]</b> " + s.LoadWarning + "</color>");
                if (GUILayout.Button("写回并关闭", GUILayout.Width(96)))
                {
                    s.Save(Main.ModDir);
                    s.ClearLoadWarning();
                    _statusBanner = "已写回当前配置并保留有效备份。";
                }
                if (GUILayout.Button("忽略", GUILayout.Width(52)))
                {
                    s.ClearLoadWarning();
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(4);
            }

            if (!string.IsNullOrEmpty(_statusBanner))
            {
                GUILayout.Label("<b>[提示]</b> " + _statusBanner);
                GUILayout.Space(4);
            }

            switch (_activeTab)
            {
                case 0: DrawModeAndSafetyTab(s, ctrl); break;
                case 1: DrawLayoutTab(s, ctrl); break;
                case 2: DrawRulesTab(s, ctrl); break;
                case 3: DrawOverridesTab(s, ctrl); break;
                case 4: DrawHudExportAuditTab(s, ctrl); break;
            }

            FlushPendingIfReady();
        }

        private static void DrawModeAndSafetyTab(ModSettings s, SimHandController ctrl)
        {
            GUILayout.Label("<b>运行模式</b>");
            string[] modeNames = { "关闭 (Off)", "纯指法提示跟打 (Coach)", "安全内注入演示 (推荐)", "真实系统 SendInput" };
            int curMode = (int)s.RunMode;
            int nextMode = GUILayout.SelectionGrid(curMode, modeNames, 2);
            if (nextMode != curMode)
            {
                if (ctrl != null)
                    ctrl.OnModeChangedFromGui((SimHandRunMode)nextMode);
                else
                    s.RunMode = (SimHandRunMode)nextMode;
                s.Save(Main.ModDir);
            }

            GUILayout.Space(6);
            var effective = ctrl != null ? ctrl.GetEffectiveMode() : SimHandRunMode.CoachOverlayOnly;
            GUILayout.Label($"当前实际生效模式: <b>{effective}</b>");

            var baseLayout = s.BuildActiveLayout();
            var (_, remapped) = Key16Presets.CreateSendInputSafeMapping(baseLayout, s.GetReservedHotkeyVirtualCodes());
            if (remapped.Count > 0)
            {
                string remappedDesc = string.Join(", ", remapped.Select(r => $"{VirtualKeyCodeInfo.ToShortLabel(r.OldKey)}->{VirtualKeyCodeInfo.ToShortLabel(r.NewKey)}"));
                GUILayout.Label($"<color=yellow>SendInput 映射提示</color>：当前布局含系统锁定/修饰键，使用 SendInput 时会自动切换为安全键位 ({remappedDesc}) 并重排；窗口失焦会立刻停手。");
                if (RDInput.useKeyLimiter)
                    GUILayout.Label("<color=orange>限键器联动提示</color>：当前已开启游戏/JRP 限键器，不在白名单中的重映射键将自动避开；若需完整 16 键与 0ms 异步精度，推荐直接使用「安全内注入演示」。");
            }

            GUILayout.Space(8);
            GUILayout.Label("<b>快捷键（默认避开 JipperResourcePack F1-F8 脚键）</b>");
            GUILayout.Label($"- 切模式: {(s.HotkeyCycleRequiresCtrlShift ? "Ctrl+Shift+" : "")}{s.HotkeyCycleMode}");
            GUILayout.Label($"- 开关 HUD: {(s.HotkeyToggleHudRequiresCtrlShift ? "Ctrl+Shift+" : "")}{s.HotkeyToggleHud}");
            GUILayout.Label($"- 急停松键: {s.HotkeyEmergencyStop}");
            GUILayout.Label($"- 导出指法表: {(s.HotkeyExportRequiresCtrlShift ? "Ctrl+Shift+" : "")}{s.HotkeyExportPlan}");

            var conflicts = s.DetectHotkeyConflicts(ctrl?.ActiveLayout ?? s.BuildActiveLayout());
            foreach (var c in conflicts)
                GUILayout.Label("<color=red>⚠ " + c + "</color>");

            GUILayout.Space(6);
            if (GUILayout.Button("立即急停并释放所有按键"))
            {
                if (ctrl != null)
                {
                    ctrl.TriggerEmergencyStopFromHotkey();
                }
                else
                {
                    s.RunMode = SimHandRunMode.CoachOverlayOnly;
                    s.Save(Main.ModDir);
                }
            }
        }

        private static void DrawLayoutTab(ModSettings s, SimHandController ctrl)
        {
            GUILayout.Label("<b>16 键预设选择（双排 8+8，可调参考打法）</b>");
            var presets = Key16Presets.GetAllPresetInfo();
            GUILayout.BeginHorizontal();
            foreach (var (id, name) in presets)
            {
                bool active = s.PresetId == id && s.CustomSlotKeys == null;
                if (GUILayout.Button(active ? $"[{name}]" : name))
                {
                    s.PresetId = id;
                    s.CustomSlotKeys = null;
                    _capturingSlot = -1;
                    ctrl?.InvalidateAndRebuildPlan(false);
                    s.Save(Main.ModDir);
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            // 1-click preview import from live JipperResourcePack 1.6.0.0!
            if (ctrl?.JrpAdapter != null && ctrl.JrpAdapter.IsAvailable)
            {
                if (GUILayout.Button("从本机 JipperResourcePack 1.6 读取 key16 并预览（按 BackSequence16 解码）"))
                {
                    if (ctrl.JrpAdapter.TryReadCurrentKey16(out var raw16, out var labels))
                        _pendingImportPreview = JipperConfigImporter.BuildPreviewFromKey16Array(raw16, "JipperResourcePack 1.6", labels);
                    else
                        _statusBanner = "未能读取 JipperResourcePack 当前 key16 配置。";
                }
            }

            if (_pendingImportPreview != null && _pendingImportPreview.Success)
            {
                GUILayout.BeginVertical("box");
                GUILayout.Label($"<b>导入预览（{_pendingImportPreview.SourceLabel}）— 核对无误后点击应用：</b>");
                DrawPreviewGrid(_pendingImportPreview.PreviewLayout);
                foreach (var w in _pendingImportPreview.Warnings)
                    GUILayout.Label("<color=yellow>• " + w + "</color>");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("确认应用该 16 键导入"))
                {
                    s.CustomSlotKeys = _pendingImportPreview.PreviewLayout.Slots.Select(sl => sl.PhysicalKey).ToArray();
                    _pendingImportPreview = null;
                    ctrl?.InvalidateAndRebuildPlan(false);
                    s.Save(Main.ModDir);
                    _statusBanner = "已应用 JipperResourcePack 16 键位配置。";
                }
                if (GUILayout.Button("取消预览"))
                    _pendingImportPreview = null;
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
            }

            GUILayout.Space(6);
            // Always edit & display the user's BASE 16K layout so rebinding a slot while in HardwareSendInput
            // NEVER permanently bakes temporary SendInput-remapped keys (Q/W) into CustomSlotKeys!
            var baseLayout = s.BuildActiveLayout();
            var activeLayout = ctrl?.ActiveLayout ?? baseLayout;
            GUILayout.Label($"<b>当前 2×8 键位与施力部位（点击任意键可重绑；当前预设：{baseLayout.DisplayName}）</b>");
            if (activeLayout.PresetId != baseLayout.PresetId)
                GUILayout.Label("<color=yellow>提示：当前处于 SendInput 安全映射运行时，下方编辑的是原始基础 16 键布局。</color>");
            GUILayout.Label($"<i>{baseLayout.CalibrationNote}</i>");

            // Capture key press if user clicked a slot (EmergencyStop ALWAYS takes priority and cancels capture!)
            if (_capturingSlot >= 0 && Event.current != null && Event.current.isKey && Event.current.type == EventType.KeyDown && Event.current.keyCode != KeyCode.None)
            {
                if (s.HotkeyEmergencyStop != KeyCode.None && Event.current.keyCode == s.HotkeyEmergencyStop)
                {
                    _capturingSlot = -1;
                    ctrl?.TriggerEmergencyStopFromHotkey();
                    _statusBanner = "已响应急停热键并取消录键。";
                    Event.current.Use();
                }
                else
                {
                    var vk = KeyCodeBridge.ToVirtualKeyCode(Event.current.keyCode);
                    if (vk != VirtualKeyCode.None && vk != VirtualKeyCode.Escape)
                    {
                        if (s.CustomSlotKeys == null || s.CustomSlotKeys.Length != 16)
                            s.CustomSlotKeys = baseLayout.Slots.Select(sl => sl.PhysicalKey).ToArray();
                        s.CustomSlotKeys[_capturingSlot] = vk;
                        _capturingSlot = -1;
                        ctrl?.InvalidateAndRebuildPlan(false);
                        s.Save(Main.ModDir);
                        Event.current.Use();
                    }
                    else if (vk == VirtualKeyCode.Escape)
                    {
                        _capturingSlot = -1;
                        Event.current.Use();
                    }
                }
            }

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 8; col++)
                {
                    if (col == 4) GUILayout.Space(14);
                    int idx = row * 8 + col;
                    var sl = baseLayout.Slots[idx];
                    string caption = _capturingSlot == idx
                        ? "[按键...]"
                        : $"{sl.DisplayLabel}\n<size=10>{ShortActuator(sl.DefaultActuator)}</size>";
                    if (GUILayout.Button(caption, GUILayout.Width(66), GUILayout.Height(40)))
                        _capturingSlot = (_capturingSlot == idx) ? -1 : idx;
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"练习总键数上限 (1-16, 16=不限): {s.PracticeMaxTotalKeys}", GUILayout.Width(260));
            int newCap = Mathf.RoundToInt(GUILayout.HorizontalSlider(s.PracticeMaxTotalKeys, 1, 16, GUILayout.Width(180)));
            if (newCap != s.PracticeMaxTotalKeys)
            {
                s.PracticeMaxTotalKeys = newCap;
                ScheduleDeferredChange(requiresPlanRebuild: true);
            }
            GUILayout.EndHorizontal();
        }

        private static void DrawRulesTab(ModSettings s, SimHandController ctrl)
        {
            bool changed = false;

            // Mutually exclusive SpeedPlanningMode
            GUILayout.Label("<b>倍速练习排指策略（互斥）</b>");
            int spMode = GUILayout.SelectionGrid((int)s.SpeedMode, new[] { "锁定 1.0x 原速指法（推荐：慢放练同一套指法）", "按当前实际倍速重新排指" }, 2);
            if (spMode != (int)s.SpeedMode) { s.SpeedMode = (SpeedPlanningMode)spMode; changed = true; }

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            GUILayout.Label("起手手:", GUILayout.Width(80));
            int sh = GUILayout.SelectionGrid((int)s.StartingHand, new[] { "左手起手", "右手起手" }, 2, GUILayout.Width(220));
            if (sh != (int)s.StartingHand) { s.StartingHand = (HandSide)sh; changed = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("双排展开:", GUILayout.Width(80));
            int ro = GUILayout.SelectionGrid((int)s.RollingOrder, new[] { "Modern 逐列滚", "Legacy 逐排滚" }, 2, GUILayout.Width(240));
            if (ro != (int)s.RollingOrder) { s.RollingOrder = (RollingOrder)ro; changed = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("滚指方向:", GUILayout.Width(80));
            int rd = GUILayout.SelectionGrid((int)s.RollDirection, new[] { "内滚", "外滚", "右楼梯", "左楼梯" }, 4, GUILayout.Width(320));
            if (rd != (int)s.RollDirection) { s.RollDirection = (RollDirection)rd; changed = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("抬键物理:", GUILayout.Width(80));
            int rm = GUILayout.SelectionGrid((int)s.ReleaseMode, new[] { "换手齐抬", "现代反序抬", "自适应固定" }, 3, GUILayout.Width(300));
            if (rm != (int)s.ReleaseMode) { s.ReleaseMode = (ReleaseMode)rm; changed = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("重复节奏策略:", GUILayout.Width(100));
            int rp = GUILayout.SelectionGrid((int)s.RepeatPatternPolicy, new[] { "保持换手 (LL->RR)", "每轮回起手 (LL->LL)" }, 2, GUILayout.Width(300));
            if (rp != (int)s.RepeatPatternPolicy) { s.RepeatPatternPolicy = (RepeatPatternHandPolicy)rp; changed = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("允许点尾长按策略:", GUILayout.Width(130));
            int cs = GUILayout.SelectionGrid((int)s.CanHitEndStrategy, new[] { "尾端松开", "尾端补点一次" }, 2, GUILayout.Width(260));
            if (cs != (int)s.CanHitEndStrategy) { s.CanHitEndStrategy = (AllowEndTapStrategy)cs; changed = true; }
            GUILayout.EndHorizontal();

            bool sliderChanged = false;
            sliderChanged |= SliderDouble("基准 MaxIndex BPM（单一默认校准阈值）", ref s.MaxIndexBpm, 200, 1600, "F0");
            sliderChanged |= SliderDouble("额外禁滚门槛 NeverRoll BPM (0=关)", ref s.NeverRollBpm, 0, 2000, "F0");
            sliderChanged |= SliderDouble("额外必滚门槛 AlwaysRoll BPM (0=关)", ref s.AlwaysRollBpm, 0, 2000, "F0");
            sliderChanged |= SliderDouble("固定停顿回起手 IdleReset ms (0=自动公式)", ref s.FixedIdleResetMs, 0, 600, "F0");
            sliderChanged |= SliderDouble("基准按压 HoldTime BPM (1000=60ms)", ref s.HoldTimeBpm, 400, 2500, "F0");
            sliderChanged |= SliderDouble("最小物理按压 MinHold ms", ref s.MinHoldMs, 8, 40, "F0");
            sliderChanged |= SliderDouble("单键回弹冷却 Cooldown ms", ref s.MinKeyResetCooldownMs, 8, 60, "F0");

            bool adaptive = GUILayout.Toggle(s.AdaptiveTierMode, " 阶梯自适应（1-4 连优先舒适单排，5-8 连/超高速展开双排 16K）");
            if (adaptive != s.AdaptiveTierMode) { s.AdaptiveTierMode = adaptive; changed = true; }
            bool pat = GUILayout.Toggle(s.EnablePatternDetection, " 周期重复节奏识别（优先于 IdleReset，防止打断连续伪双押）");
            if (pat != s.EnablePatternDetection) { s.EnablePatternDetection = pat; changed = true; }
            bool accent = GUILayout.Toggle(s.EnableBeatAccentSplitting, " 节拍重音竞分拆串（例如 9 连允许 3+3+3 与 5+4 竞争）");
            if (accent != s.EnableBeatAccentSplitting) { s.EnableBeatAccentSplitting = accent; changed = true; }
            bool shorten = GUILayout.Toggle(s.AllowHoldShorteningForFeasibility, " 容量紧张时允许缩短普通键按压时长至 MinHold（绝不缩短长按砖）");
            if (shorten != s.AllowHoldShorteningForFeasibility) { s.AllowHoldShorteningForFeasibility = shorten; changed = true; }
            bool jitter = GUILayout.Toggle(s.EnableHumanJitter, $" 启用可选拟人时间微抖动 (σ={s.JitterSigmaMs:F1}ms, 学习打谱建议关闭)");
            if (jitter != s.EnableHumanJitter) { s.EnableHumanJitter = jitter; changed = true; }

            // Live config conflict validator (covers both PlannerSettings and ModSettings fields)!
            var issues = s.ValidateModSettings();
            foreach (var iss in issues)
            {
                string col = iss.IsError ? "red" : "yellow";
                GUILayout.Label($"<color={col}>[{iss.Code}] {iss.Message}</color>");
            }

            if (changed)
            {
                _pendingPlanRebuild = false;
                _pendingSettingsSave = false;
                ctrl?.InvalidateAndRebuildPlan(false);
                s.Save(Main.ModDir);
            }
            else if (sliderChanged)
            {
                ScheduleDeferredChange(requiresPlanRebuild: true);
            }
        }

        private static void DrawOverridesTab(ModSettings s, SimHandController ctrl)
        {
            if (ctrl?.CurrentContext == null)
            {
                GUILayout.Label("请先进入一张关卡，再按砖块号添加该谱面的局部指法微调规则。");
                return;
            }

            GUILayout.Label($"<b>当前谱面:</b> {ctrl.CurrentContext.Timeline.ChartName} (指纹: {ctrl.CurrentContext.Timeline.ChartFingerprint})");
            if (!string.IsNullOrEmpty(ctrl.OverrideLoadWarning))
            {
                GUILayout.BeginHorizontal("box");
                GUILayout.Label($"<color=yellow>{ctrl.OverrideLoadWarning}</color>");
                if (ctrl.CurrentChartOverrides.Count > 0 && GUILayout.Button("写回修复主文件", GUILayout.Width(116)))
                {
                    ctrl.TryApplyChartOverrides(new List<TileOverrideRule>(ctrl.CurrentChartOverrides), out string repairMsg);
                    _statusBanner = repairMsg;
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label("起始砖:", GUILayout.Width(52));
            _ovStartStr = GUILayout.TextField(_ovStartStr, GUILayout.Width(60));
            GUILayout.Label("结束砖(-1=至尾):", GUILayout.Width(100));
            _ovEndStr = GUILayout.TextField(_ovEndStr, GUILayout.Width(60));
            _ovHandChoice = GUILayout.SelectionGrid(_ovHandChoice, new[] { "不限手", "强制左", "强制右" }, 3, GUILayout.Width(210));
            GUILayout.Label("单手键上限:", GUILayout.Width(76));
            _ovTabubCapStr = GUILayout.TextField(_ovTabubCapStr, GUILayout.Width(40));
            if (GUILayout.Button("添加覆写", GUILayout.Width(80)))
            {
                if (int.TryParse(_ovStartStr, out int st) && st >= 1)
                {
                    int en = int.TryParse(_ovEndStr, out int parsedEnd) ? parsedEnd : -1;
                    if (en == 0) en = -1;
                    if (en >= 0 && en < st)
                    {
                        _statusBanner = $"无效覆写区间：结束砖 ({en}) 不能小于起始砖 ({st})。";
                    }
                    else
                    {
                        int? cap = int.TryParse(_ovTabubCapStr, out int cVal) && cVal >= 1 && cVal <= 8 ? cVal : (int?)null;
                        var candidate = new List<TileOverrideRule>(ctrl.CurrentChartOverrides);
                        candidate.Add(new TileOverrideRule
                        {
                            StartTileIndex = st,
                            EndTileIndex = en,
                            ForceHand = _ovHandChoice == 1 ? HandSide.Left : (_ovHandChoice == 2 ? HandSide.Right : (HandSide?)null),
                            MaxKeysPerHand = cap
                        });
                        ctrl.TryApplyChartOverrides(candidate, out string applyMsg);
                        _statusBanner = applyMsg;
                    }
                }
                else
                {
                    _statusBanner = "起始砖号必须是大于等于 1 的整数。";
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            for (int i = 0; i < ctrl.CurrentChartOverrides.Count; i++)
            {
                var r = ctrl.CurrentChartOverrides[i];
                GUILayout.BeginHorizontal("box");
                GUILayout.Label($"#{r.StartTileIndex}..{(r.EndTileIndex < 0 ? "EOF" : r.EndTileIndex.ToString())} | 手:{(r.ForceHand?.ToString() ?? "自动")} | 单手上限:{(r.MaxKeysPerHand?.ToString() ?? "默认")}");
                if (GUILayout.Button("删除", GUILayout.Width(60)))
                {
                    var candidate = new List<TileOverrideRule>(ctrl.CurrentChartOverrides);
                    candidate.RemoveAt(i);
                    ctrl.TryApplyChartOverrides(candidate, out string applyMsg);
                    _statusBanner = applyMsg;
                    break;
                }
                GUILayout.EndHorizontal();
            }
        }

        private static void DrawHudExportAuditTab(ModSettings s, SimHandController ctrl)
        {
            GUILayout.Label("<b>自绘教学 HUD 设置（修改纯视觉参数不会触发指法重排）</b>");
            bool visToggleChanged = false;
            bool nextShowHud = GUILayout.Toggle(s.ShowTeachingHud, " 显示自绘 2×8 教学键盘 HUD");
            if (nextShowHud != s.ShowTeachingHud) { s.ShowTeachingHud = nextShowHud; visToggleChanged = true; }
            bool nextRain = GUILayout.Toggle(s.EnableHudRain, " 启用 HUD 按键雨滴");
            if (nextRain != s.EnableHudRain) { s.EnableHudRain = nextRain; visToggleChanged = true; }
            bool nextJrp = GUILayout.Toggle(s.EnableJipperResourcePackBridge, " 安全内注入时联动本机 JipperResourcePack 1.6（允许其正常累计按键计数）");
            if (nextJrp != s.EnableJipperResourcePackBridge) { s.EnableJipperResourcePackBridge = nextJrp; visToggleChanged = true; }
            bool nextKv = GUILayout.Toggle(s.EnableStandaloneKeyViewerBridge, " 安全内注入时兼容独立版 KeyViewer");
            if (nextKv != s.EnableStandaloneKeyViewerBridge) { s.EnableStandaloneKeyViewerBridge = nextKv; visToggleChanged = true; }
            bool visSliderChanged = false;
            visSliderChanged |= SliderFloat("HUD 缩放", ref s.HudScale, 0.5f, 1.8f);
            visSliderChanged |= SliderFloat("HUD 不透明度", ref s.HudOpacity, 0.25f, 1.0f);
            visSliderChanged |= SliderFloat("HUD 水平位置 X", ref s.HudPosX, 0.1f, 0.9f);
            visSliderChanged |= SliderFloat("HUD 垂直位置 Y", ref s.HudPosY, 0.08f, 0.92f);
            visSliderChanged |= SliderDouble("预告提前量 Lookahead (ms)", ref s.LookaheadMs, 150, 900, "F0");
            visSliderChanged |= SliderDouble("最小视觉亮灯时长 (ms, 防60FPS丢闪)", ref s.MinVisualFlashMs, 15, 80, "F0");
            if (visToggleChanged)
            {
                _pendingSettingsSave = false;
                s.Save(Main.ModDir);
            }
            else if (visSliderChanged)
            {
                ScheduleDeferredChange(requiresPlanRebuild: false);
            }

            GUILayout.Space(6);
            GUILayout.Label("<b>导出当前谱面 16K 逐击诊断表</b>");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("导出 Markdown (.md)"))
                _statusBanner = "已导出: " + (ctrl?.ExportCurrentPlan("md") ?? "请先加载关卡");
            if (GUILayout.Button("导出 CSV (.csv)"))
                _statusBanner = "已导出: " + (ctrl?.ExportCurrentPlan("csv") ?? "请先加载关卡");
            if (GUILayout.Button("导出 JSON (.json)"))
                _statusBanner = "已导出: " + (ctrl?.ExportCurrentPlan("json") ?? "请先加载关卡");
            if (GUILayout.Button("立即保存逐拍误差日志"))
                _statusBanner = "已保存日志: " + (ctrl?.FlushTimingLog("ManualDump") ?? "暂无运行记录");
            GUILayout.EndHorizontal();
        }

        private static void DrawPreviewGrid(Key16Layout layout)
        {
            for (int r = 0; r < 2; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 8; c++)
                {
                    if (c == 4) GUILayout.Space(12);
                    GUILayout.Box(layout.Slots[r * 8 + c].DisplayLabel, GUILayout.Width(54));
                }
                GUILayout.EndHorizontal();
            }
        }

        private static bool SliderDouble(string label, ref double val, double min, double max, string fmt)
        {
            bool finite = PlannerSettings.IsFinite(val);
            float sliderVal = finite ? Mathf.Clamp((float)val, (float)min, (float)max) : (float)min;
            GUILayout.BeginHorizontal();
            GUILayout.Label(finite ? $"{label}: {val.ToString(fmt)}" : $"{label}: <color=red>{val}</color>", GUILayout.Width(280));
            float next = GUILayout.HorizontalSlider(sliderVal, (float)min, (float)max, GUILayout.Width(180));
            GUILayout.EndHorizontal();
            if (Math.Abs(next - sliderVal) > 0.5f)
            {
                val = Math.Round(next);
                return true;
            }
            return false;
        }

        private static bool SliderFloat(string label, ref float val, float min, float max)
        {
            bool finite = ModSettings.IsFiniteFloat(val);
            float sliderVal = finite ? Mathf.Clamp(val, min, max) : min;
            GUILayout.BeginHorizontal();
            GUILayout.Label(finite ? $"{label}: {val:F2}" : $"{label}: <color=red>{val}</color>", GUILayout.Width(280));
            float next = Mathf.Round(GUILayout.HorizontalSlider(sliderVal, min, max, GUILayout.Width(180)) * 100f) / 100f;
            GUILayout.EndHorizontal();
            if (Math.Abs(next - sliderVal) >= 0.01f)
            {
                val = next;
                return true;
            }
            return false;
        }

        private static string ShortActuator(ActuatorId a)
        {
            switch (a)
            {
                case ActuatorId.LeftPinky: return "L小指";
                case ActuatorId.LeftRing: return "L无名";
                case ActuatorId.LeftMiddle: return "L中指";
                case ActuatorId.LeftIndex: return "L食指";
                case ActuatorId.LeftThumb: return "L拇指";
                case ActuatorId.LeftPalm: return "L掌侧";
                case ActuatorId.RightThumb: return "R拇指";
                case ActuatorId.RightIndex: return "R食指";
                case ActuatorId.RightMiddle: return "R中指";
                case ActuatorId.RightRing: return "R无名";
                case ActuatorId.RightPinky: return "R小指";
                case ActuatorId.RightPalm: return "R掌侧";
                default: return a.ToString();
            }
        }
    }
}
