using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Core.Planner;
using AdofaiSimHand.Core.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace AdofaiSimHand.Mod.UI
{
    /// <summary>
    /// Standalone uGUI 2x8 16K Teaching Keyboard HUD (zero dependency on any external KeyViewer mod).
    /// - Event-driven press counting & pooled upward rain (never drops counts on 60 FPS sub-frame presses);
    /// - Independent minimum visual flash duration (>= MinVisualFlashMs) so every keystroke is readable at 60 FPS;
    /// - Adaptive lookahead: 1/2/3 order badges on normal passages, switching to Current Tabub + Next Tabub
    ///   focus highlighting during dense sections;
    /// - Persistent corner isolation watermark when current Attempt is contaminated.
    /// </summary>
    public sealed class TeachingHudOverlay : MonoBehaviour
    {
        private sealed class KeyCellUi
        {
            public int SlotIndex;
            public RectTransform Rect;
            public Image Bg;
            public Image Border;
            public Image LookaheadFill;
            public Text KeyLabelText;
            public Text BadgeText;
            public Text CountText;
            public Color BaseIdleColor;
            public Color BasePressedColor;
            public bool LogicalHeld;
            public float FlashUntilUnscaled;
            public float PlayerFeedbackUntilUnscaled;
            public bool PlayerFeedbackCorrect;
            public int PressCount;
        }

        private sealed class RainBar
        {
            public RectTransform Rect;
            public Image Img;
            public int SlotIndex;
            public bool Active;
            public bool Rising;
            public float Y;
            public float Height;
        }

        private Canvas _canvas;
        private RectTransform _panelRoot;
        private CanvasGroup _canvasGroup;
        private Text _headerText;
        private Text _subStatsText;
        private Text _warningText;
        private GameObject _floatingWarnGo;
        private Text _floatingWarnText;

        private readonly KeyCellUi[] _cells = new KeyCellUi[16];
        private readonly List<RainBar> _rainPool = new List<RainBar>(64);
        private readonly Queue<float> _recentPressTimestamps = new Queue<float>();
        private Font _uiFont;

        private const float KeyW = 58f;
        private const float KeyH = 54f;
        private const float GapX = 6f;
        private const float GapY = 6f;
        private const float HandSplitGap = 18f;
        private const float RainSpeedPxPerSec = 260f;
        private const float RainMaxHeight = 140f;

        private bool _built;

        private void Awake()
        {
            _uiFont = LoadBuiltinFont();
            BuildUi();
        }

        private static Font LoadBuiltinFont()
        {
            Font f = null;
            try { f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }
            if (f == null)
            {
                try { f = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { }
            }
            if (f == null)
                f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "Segoe UI", "Arial" }, 16);
            return f;
        }

        private void BuildUi()
        {
            if (_built) return;
            _built = true;

            var canvasGo = new GameObject("AdofaiSimHand_HudCanvas");
            canvasGo.transform.SetParent(transform, false);
            _canvas = canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 5500;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            // Compact floating alert banner shown in top-right when main HUD is hidden so critical warnings are never invisible!
            _floatingWarnGo = new GameObject("FloatingWarningBanner");
            _floatingWarnGo.transform.SetParent(canvasGo.transform, false);
            var fwRect = _floatingWarnGo.AddComponent<RectTransform>();
            fwRect.anchorMin = new Vector2(1f, 1f);
            fwRect.anchorMax = new Vector2(1f, 1f);
            fwRect.pivot = new Vector2(1f, 1f);
            fwRect.anchoredPosition = new Vector2(-16f, -14f);
            fwRect.sizeDelta = new Vector2(560f, 30f);
            var fwBg = _floatingWarnGo.AddComponent<Image>();
            fwBg.color = new Color(0.18f, 0.08f, 0.08f, 0.88f);
            _floatingWarnText = CreateText(_floatingWarnGo.transform, "", 13, TextAnchor.MiddleRight, new Color(1f, 0.72f, 0.45f), FontStyle.Bold);
            _floatingWarnGo.SetActive(false);

            // Main draggable 2x8 teaching panel
            float totalW = 8 * KeyW + 6 * GapX + HandSplitGap + 24f;
            float totalH = 2 * KeyH + GapY + 86f;

            var panelGo = new GameObject("TeachingHudPanel");
            panelGo.transform.SetParent(canvasGo.transform, false);
            _panelRoot = panelGo.AddComponent<RectTransform>();
            _panelRoot.sizeDelta = new Vector2(totalW, totalH);
            _canvasGroup = panelGo.AddComponent<CanvasGroup>();
            _canvasGroup.blocksRaycasts = false;
            _canvasGroup.interactable = false;

            var panelBg = panelGo.AddComponent<Image>();
            panelBg.color = new Color(0.06f, 0.08f, 0.12f, 0.82f);

            // Header bar (Tier + Tabub + Mode + KPS)
            var headerGo = new GameObject("HeaderText");
            headerGo.transform.SetParent(panelGo.transform, false);
            var hRect = headerGo.AddComponent<RectTransform>();
            hRect.anchorMin = new Vector2(0f, 1f);
            hRect.anchorMax = new Vector2(1f, 1f);
            hRect.pivot = new Vector2(0.5f, 1f);
            hRect.anchoredPosition = new Vector2(0f, -6f);
            hRect.sizeDelta = new Vector2(-16f, 24f);
            _headerText = CreateText(headerGo.transform, "SimHand 16K | 纯指法提示跟打", 15, TextAnchor.MiddleLeft, new Color(0.92f, 0.96f, 1f), FontStyle.Bold);

            // Sub stats bar (Coach timing & fingering accuracy)
            var subGo = new GameObject("SubStatsText");
            subGo.transform.SetParent(panelGo.transform, false);
            var sRect = subGo.AddComponent<RectTransform>();
            sRect.anchorMin = new Vector2(0f, 1f);
            sRect.anchorMax = new Vector2(1f, 1f);
            sRect.pivot = new Vector2(0.5f, 1f);
            sRect.anchoredPosition = new Vector2(0f, -30f);
            sRect.sizeDelta = new Vector2(-16f, 20f);
            _subStatsText = CreateText(subGo.transform, "", 13, TextAnchor.MiddleLeft, new Color(0.74f, 0.82f, 0.92f), FontStyle.Normal);

            // Warning banner (FreeRoam / Infeasible / Hold checkpoint)
            var warnGo = new GameObject("WarningBanner");
            warnGo.transform.SetParent(panelGo.transform, false);
            var wRect = warnGo.AddComponent<RectTransform>();
            wRect.anchorMin = new Vector2(0f, 1f);
            wRect.anchorMax = new Vector2(1f, 1f);
            wRect.pivot = new Vector2(0.5f, 1f);
            wRect.anchoredPosition = new Vector2(0f, -50f);
            wRect.sizeDelta = new Vector2(-16f, 20f);
            _warningText = CreateText(warnGo.transform, "", 13, TextAnchor.MiddleCenter, new Color(1f, 0.42f, 0.35f), FontStyle.Bold);

            // Rain container sitting above top row
            var rainContainer = new GameObject("RainContainer");
            rainContainer.transform.SetParent(panelGo.transform, false);
            var rcRect = rainContainer.AddComponent<RectTransform>();
            rcRect.anchorMin = new Vector2(0f, 1f);
            rcRect.anchorMax = new Vector2(1f, 1f);
            rcRect.pivot = new Vector2(0.5f, 0f);
            rcRect.anchoredPosition = new Vector2(0f, 4f);
            rcRect.sizeDelta = new Vector2(totalW, RainMaxHeight);

            // Pre-allocate 64 pooled rain bars (zero hot-path GC)
            for (int i = 0; i < 64; i++)
            {
                var rGo = new GameObject("Rain_" + i);
                rGo.transform.SetParent(rainContainer.transform, false);
                var rr = rGo.AddComponent<RectTransform>();
                rr.anchorMin = new Vector2(0f, 0f);
                rr.anchorMax = new Vector2(0f, 0f);
                rr.pivot = new Vector2(0.5f, 0f);
                var rImg = rGo.AddComponent<Image>();
                rGo.SetActive(false);
                _rainPool.Add(new RainBar { Rect = rr, Img = rImg, Active = false });
            }

            // Build 2x8 key grid (Left 4 columns cool cyan/blue, Right 4 columns warm amber/coral)
            float startX = 12f;
            float row0Y = 12f + KeyH + GapY;
            float row1Y = 12f;

            for (int slot = 0; slot < 16; slot++)
            {
                int row = slot / 8;
                int col = slot % 8;
                bool isLeft = col < 4;
                int handCol = isLeft ? col : (7 - col); // 0=outer pinky .. 3=inner index

                float x = startX + col * (KeyW + GapX) + (isLeft ? 0f : (HandSplitGap - GapX));
                float y = row == 0 ? row0Y : row1Y;

                Color idleCol = isLeft
                    ? Color.Lerp(new Color(0.08f, 0.18f, 0.30f, 0.92f), new Color(0.11f, 0.30f, 0.45f, 0.92f), handCol / 3f)
                    : Color.Lerp(new Color(0.30f, 0.15f, 0.10f, 0.92f), new Color(0.45f, 0.24f, 0.11f, 0.92f), handCol / 3f);

                Color pressedCol = isLeft
                    ? new Color(0.24f, 0.85f, 1.00f, 1.0f)
                    : new Color(1.00f, 0.64f, 0.22f, 1.0f);

                var cellGo = new GameObject("KeySlot_" + slot);
                cellGo.transform.SetParent(panelGo.transform, false);
                var rect = cellGo.AddComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.zero;
                rect.pivot = Vector2.zero;
                rect.anchoredPosition = new Vector2(x, y);
                rect.sizeDelta = new Vector2(KeyW, KeyH);

                var borderImg = cellGo.AddComponent<Image>();
                borderImg.color = new Color(0.25f, 0.30f, 0.38f, 0.9f);

                var bgGo = new GameObject("Bg");
                bgGo.transform.SetParent(cellGo.transform, false);
                var bgRect = bgGo.AddComponent<RectTransform>();
                bgRect.anchorMin = Vector2.zero;
                bgRect.anchorMax = Vector2.one;
                bgRect.offsetMin = new Vector2(2f, 2f);
                bgRect.offsetMax = new Vector2(-2f, -2f);
                var bgImg = bgGo.AddComponent<Image>();
                bgImg.color = idleCol;

                var fillGo = new GameObject("LookaheadFill");
                fillGo.transform.SetParent(bgGo.transform, false);
                var fillRect = fillGo.AddComponent<RectTransform>();
                fillRect.anchorMin = Vector2.zero;
                fillRect.anchorMax = new Vector2(1f, 0f);
                fillRect.offsetMin = Vector2.zero;
                fillRect.offsetMax = Vector2.zero;
                var fillImg = fillGo.AddComponent<Image>();
                fillImg.color = isLeft ? new Color(0.3f, 0.9f, 1f, 0.32f) : new Color(1f, 0.72f, 0.25f, 0.32f);

                var lblText = CreateText(bgGo.transform, "-", 16, TextAnchor.MiddleCenter, Color.white, FontStyle.Bold);
                var badgeGo = new GameObject("Badge");
                badgeGo.transform.SetParent(bgGo.transform, false);
                var bRect = badgeGo.AddComponent<RectTransform>();
                bRect.anchorMin = new Vector2(0f, 1f);
                bRect.anchorMax = new Vector2(1f, 1f);
                bRect.pivot = new Vector2(0.5f, 1f);
                bRect.anchoredPosition = new Vector2(0f, -1f);
                bRect.sizeDelta = new Vector2(-4f, 16f);
                var badgeText = CreateText(badgeGo.transform, "", 12, TextAnchor.UpperRight, new Color(1f, 0.96f, 0.45f), FontStyle.Bold);

                var cntGo = new GameObject("Count");
                cntGo.transform.SetParent(bgGo.transform, false);
                var cRect = cntGo.AddComponent<RectTransform>();
                cRect.anchorMin = new Vector2(0f, 0f);
                cRect.anchorMax = new Vector2(1f, 0f);
                cRect.pivot = new Vector2(0.5f, 0f);
                cRect.anchoredPosition = new Vector2(0f, 1f);
                cRect.sizeDelta = new Vector2(-4f, 14f);
                var countText = CreateText(cntGo.transform, "", 10, TextAnchor.LowerCenter, new Color(0.8f, 0.85f, 0.92f, 0.85f), FontStyle.Normal);

                _cells[slot] = new KeyCellUi
                {
                    SlotIndex = slot,
                    Rect = rect,
                    Bg = bgImg,
                    Border = borderImg,
                    LookaheadFill = fillImg,
                    KeyLabelText = lblText,
                    BadgeText = badgeText,
                    CountText = countText,
                    BaseIdleColor = idleCol,
                    BasePressedColor = pressedCol
                };
            }
        }

        private Text CreateText(Transform parent, string content, int size, TextAnchor align, Color color, FontStyle style)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            var t = go.AddComponent<Text>();
            t.font = _uiFont;
            t.fontSize = size;
            t.alignment = align;
            t.color = color;
            t.fontStyle = style;
            t.text = content;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            return t;
        }

        public void ApplyLayout(Key16Layout layout)
        {
            if (!_built || layout == null) return;
            for (int i = 0; i < 16; i++)
            {
                _cells[i].KeyLabelText.text = layout.Slots[i].DisplayLabel;
            }
        }

        public void ResetCounts()
        {
            _recentPressTimestamps.Clear();
            for (int i = 0; i < 16; i++)
            {
                if (_cells[i] == null) continue;
                _cells[i].PressCount = 0;
                _cells[i].LogicalHeld = false;
                _cells[i].FlashUntilUnscaled = 0f;
                _cells[i].CountText.text = "";
            }
            foreach (var r in _rainPool)
            {
                r.Active = false;
                r.Rising = false;
                r.Rect.gameObject.SetActive(false);
            }
        }

        public void ReleaseAllVisualHeld()
        {
            if (!_built) return;
            for (int i = 0; i < 16; i++)
            {
                if (_cells[i] != null)
                    _cells[i].LogicalHeld = false;
            }
            for (int i = 0; i < _rainPool.Count; i++)
            {
                if (_rainPool[i].Active && _rainPool[i].Rising)
                    _rainPool[i].Rising = false;
            }
        }

        /// <summary>Event-driven press notification (never drops counts even on sub-frame 60 FPS presses).</summary>
        public void NotifyKeyEdge(int slotIndex, bool pressed, float minFlashSec, bool spawnRain)
        {
            if (!_built || slotIndex < 0 || slotIndex >= 16) return;
            var cell = _cells[slotIndex];
            float now = Time.unscaledTime;
            float safeFlashSec = SafeClamp(minFlashSec, 0f, 1.0f, 0.035f);

            if (pressed)
            {
                cell.LogicalHeld = true;
                cell.PressCount++;
                cell.CountText.text = cell.PressCount.ToString();
                cell.FlashUntilUnscaled = Math.Max(cell.FlashUntilUnscaled, now + safeFlashSec);
                _recentPressTimestamps.Enqueue(now);

                if (spawnRain) SpawnRainBar(slotIndex);
            }
            else
            {
                cell.LogicalHeld = false;
                ReleaseRainBar(slotIndex);
            }
        }

        public void NotifyCoachPlayerFeedback(int slotIndex, bool exactCorrect)
        {
            if (!_built || slotIndex < 0 || slotIndex >= 16) return;
            _cells[slotIndex].PlayerFeedbackCorrect = exactCorrect;
            _cells[slotIndex].PlayerFeedbackUntilUnscaled = Time.unscaledTime + 0.16f;
        }

        public void UpdateHudFrame(
            ModSettings settings,
            SimHandRunMode mode,
            double currentProjectedSec,
            int currentSeqId,
            FingeringPlan plan,
            PlaybackSchedulerCore scheduler,
            LiveCoachMatcher coachMatcher,
            string extraWarning)
        {
            if (!_built) return;

            bool showHud = settings.ShowTeachingHud && mode != SimHandRunMode.Off;
            if (_panelRoot.gameObject.activeSelf != showHud)
                _panelRoot.gameObject.SetActive(showHud);

            // If main HUD is hidden, surface any active warning in the top-right floating banner!
            bool showFloatingWarn = !showHud && mode != SimHandRunMode.Off && !string.IsNullOrEmpty(extraWarning);
            if (_floatingWarnGo != null)
            {
                if (_floatingWarnGo.activeSelf != showFloatingWarn)
                    _floatingWarnGo.SetActive(showFloatingWarn);
                if (showFloatingWarn)
                    _floatingWarnText.text = "[SimHand 提示] " + extraWarning + "  ";
            }
            if (!showHud) return;

            // Update panel transform & opacity (safe against NaN/Infinity config values)
            float posX = SafeClamp(settings.HudPosX, 0.0f, 1.0f, 0.5f);
            float posY = SafeClamp(settings.HudPosY, 0.0f, 1.0f, 0.21f);
            float scale = SafeClamp(settings.HudScale, 0.5f, 2.0f, 1.0f);
            float opacity = SafeClamp(settings.HudOpacity, 0.2f, 1.0f, 0.92f);
            double lookaheadSec = SafeClampDouble(settings.LookaheadMs, 50.0, 5000.0, 450.0) / 1000.0;

            _panelRoot.anchorMin = new Vector2(posX, posY);
            _panelRoot.anchorMax = new Vector2(posX, posY);
            _panelRoot.pivot = new Vector2(0.5f, 0.5f);
            _panelRoot.anchoredPosition = Vector2.zero;
            _panelRoot.localScale = Vector3.one * scale;
            _canvasGroup.alpha = opacity;

            // Compute live KPS (1-second rolling window)
            float now = Time.unscaledTime;
            while (_recentPressTimestamps.Count > 0 && now - _recentPressTimestamps.Peek() > 1.0f)
                _recentPressTimestamps.Dequeue();
            int kps = _recentPressTimestamps.Count;

            // Update rain bars
            UpdateRainBars(SafeClamp(Time.unscaledDeltaTime, 0f, 0.25f, 0f), settings.EnableHudRain);

            // Reset lookahead indicators
            for (int i = 0; i < 16; i++)
            {
                _cells[i].BadgeText.text = "";
                _cells[i].LookaheadFill.rectTransform.anchorMax = new Vector2(1f, 0f);
                _cells[i].Border.color = new Color(0.24f, 0.30f, 0.38f, 0.85f);
            }

            // Highlight upcoming cues: normal mode shows 1..N badges; dense sections focus on Current Tabub + Next Tabub!
            string tabubBanner = "-";
            string tierBanner = "16K";
            if (plan != null && scheduler != null)
            {
                var focus = scheduler.GetCurrentAndNextTabub(currentProjectedSec);
                if (focus.CurrentTabubHits.Count > 0)
                {
                    var first = focus.CurrentTabubHits[0];
                    tierBanner = first.ActiveTier.ToString().Replace("K", "") + "K";
                    string curHand = first.AssignedHand == HandSide.Left ? "L" : "R";
                    tabubBanner = $"{curHand}{focus.CurrentTabubHits.Count}";
                    if (focus.NextTabubHits.Count > 0)
                    {
                        string nextHand = focus.NextTabubHits[0].AssignedHand == HandSide.Left ? "L" : "R";
                        tabubBanner += $" -> {nextHand}{focus.NextTabubHits.Count}";
                    }
                }

                if (focus.IsDenseSection && focus.CurrentTabubHits.Count > 0)
                {
                    // Dense focus mode: highlight Current Tabub (bright gold/cyan border + step index) & Next Tabub (soft border)
                    for (int i = 0; i < focus.NextTabubHits.Count; i++)
                    {
                        var h = focus.NextTabubHits[i];
                        if (h.SlotIndex >= 0 && h.SlotIndex < 16)
                            _cells[h.SlotIndex].Border.color = new Color(0.70f, 0.78f, 0.95f, 0.85f);
                    }
                    for (int i = 0; i < focus.CurrentTabubHits.Count; i++)
                    {
                        var h = focus.CurrentTabubHits[i];
                        if (h.SlotIndex < 0 || h.SlotIndex >= 16) continue;
                        var cell = _cells[h.SlotIndex];
                        cell.Border.color = h.IsExecutable ? new Color(1f, 0.92f, 0.30f, 1f) : new Color(1f, 0.25f, 0.25f, 1f);
                        if (string.IsNullOrEmpty(cell.BadgeText.text))
                            cell.BadgeText.text = (i + 1).ToString();
                        float prog = ComputeApproachProgress(currentProjectedSec, h.PressTimeSec, lookaheadSec);
                        cell.LookaheadFill.rectTransform.anchorMax = new Vector2(1f, prog);
                    }
                }
                else
                {
                    var upcoming = scheduler.GetUpcomingHits(currentProjectedSec, lookaheadSec, 6);
                    for (int i = 0; i < upcoming.Count; i++)
                    {
                        var h = upcoming[i];
                        if (h.SlotIndex < 0 || h.SlotIndex >= 16) continue;
                        var cell = _cells[h.SlotIndex];
                        if (string.IsNullOrEmpty(cell.BadgeText.text))
                        {
                            cell.BadgeText.text = (i + 1).ToString();
                            cell.Border.color = !h.IsExecutable
                                ? new Color(1f, 0.22f, 0.22f, 1f)
                                : (i == 0 ? new Color(1f, 0.95f, 0.35f, 1f) : new Color(0.65f, 0.88f, 1f, 0.9f));
                            float prog = ComputeApproachProgress(currentProjectedSec, h.PressTimeSec, lookaheadSec);
                            cell.LookaheadFill.rectTransform.anchorMax = new Vector2(1f, prog);
                        }
                    }
                }
            }

            // Apply pressed / visual flash / coach feedback colors
            for (int i = 0; i < 16; i++)
            {
                var c = _cells[i];
                bool visuallyLit = c.LogicalHeld || now < c.FlashUntilUnscaled;
                if (visuallyLit)
                {
                    c.Bg.color = c.BasePressedColor;
                    c.KeyLabelText.color = Color.black;
                }
                else if (now < c.PlayerFeedbackUntilUnscaled)
                {
                    c.Bg.color = c.PlayerFeedbackCorrect
                        ? new Color(0.22f, 0.75f, 0.42f, 0.95f)
                        : new Color(0.85f, 0.28f, 0.28f, 0.95f);
                    c.KeyLabelText.color = Color.white;
                }
                else
                {
                    c.Bg.color = c.BaseIdleColor;
                    c.KeyLabelText.color = Color.white;
                }
            }

            // Header & stats text
            string modeStr = mode switch
            {
                SimHandRunMode.CoachOverlayOnly => "纯指法提示跟打",
                SimHandRunMode.SafeInternal => "安全内注入演示",
                SimHandRunMode.HardwareSendInput => "SendInput 受限发键",
                _ => "关闭"
            };
            _headerText.text = $"[{modeStr}]  档位:{tierBanner}  串:{tabubBanner}  砖:#{currentSeqId}  KPS:{kps}";

            if (mode == SimHandRunMode.CoachOverlayOnly && coachMatcher != null)
            {
                var rp = coachMatcher.RealPlayerStats;
                _subStatsText.text = rp.TotalEvents == 0
                    ? $"跟打统计: 实按 0 | 推荐已过 {coachMatcher.RecommendedCoachStats.TotalEvents}（等待按键，绝不自评分）"
                    : $"跟打统计: 实按 {rp.TotalEvents} | 命中 {rp.MatchedCount} | 平均偏差 {rp.MeanSignedOffsetMs:+0.0;-0.0;0.0}ms (|Δ| {rp.MeanAbsOffsetMs:0.0}ms) | 手准 {rp.HandAccuracyRate * 100:0}% | 键准 {rp.KeyAccuracyRate * 100:0}% | 漏 {rp.MissedRecommendedCount}";
            }
            else if (scheduler != null)
            {
                var tel = scheduler.ComputeTelemetrySummary();
                string judgedStr = tel.GameJudgedAbsErrorP95Ms.HasValue
                    ? $"判定P95 {tel.GameJudgedAbsErrorP95Ms.Value:0.0}ms"
                    : $"判定未知({tel.UnknownGameJudgmentCount})";
                string failStr = tel.SendFailedKeyDownCount > 0 ? $" | 发送失败 {tel.SendFailedKeyDownCount}" : "";
                _subStatsText.text = $"遥测: 已发 {tel.DispatchedKeyDowns}{failStr} | 迟弃 {tel.DroppedLateCount} | 拦截不可行 {tel.BlockedInfeasibleCount} | 派发P95 {tel.DispatchAbsErrorP95Ms:0.0}ms | Max {tel.DispatchAbsErrorMaxMs:0.0}ms | {judgedStr}";
            }

            _warningText.text = extraWarning ?? "";
        }

        private static float SafeClamp(float value, float min, float max, float fallback)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static double SafeClampDouble(double value, double min, double max, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static float ComputeApproachProgress(double nowSec, double targetSec, double lookaheadSec)
        {
            if (!PlannerSettings.IsFinite(nowSec) || !PlannerSettings.IsFinite(targetSec) || !PlannerSettings.IsFinite(lookaheadSec))
                return 0f;
            if (lookaheadSec <= 1e-3) return 1f;
            double rem = targetSec - nowSec;
            if (rem <= 0) return 1f;
            if (rem >= lookaheadSec) return 0f;
            return (float)(1.0 - rem / lookaheadSec);
        }

        private void SpawnRainBar(int slotIndex)
        {
            RainBar free = null;
            for (int i = 0; i < _rainPool.Count; i++)
            {
                if (!_rainPool[i].Active)
                {
                    free = _rainPool[i];
                    break;
                }
            }
            if (free == null) return;

            var cell = _cells[slotIndex];
            float centerX = cell.Rect.anchoredPosition.x + KeyW * 0.5f;
            free.SlotIndex = slotIndex;
            free.Active = true;
            free.Rising = true;
            free.Y = 0f;
            free.Height = 6f;
            free.Img.color = new Color(cell.BasePressedColor.r, cell.BasePressedColor.g, cell.BasePressedColor.b, 0.72f);
            free.Rect.anchoredPosition = new Vector2(centerX, 0f);
            free.Rect.sizeDelta = new Vector2(KeyW * 0.65f, 6f);
            free.Rect.gameObject.SetActive(true);
        }

        private void ReleaseRainBar(int slotIndex)
        {
            for (int i = 0; i < _rainPool.Count; i++)
            {
                if (_rainPool[i].Active && _rainPool[i].Rising && _rainPool[i].SlotIndex == slotIndex)
                    _rainPool[i].Rising = false;
            }
        }

        private void UpdateRainBars(float dt, bool enabled)
        {
            if (!enabled)
            {
                foreach (var r in _rainPool)
                {
                    if (r.Active)
                    {
                        r.Active = false;
                        r.Rect.gameObject.SetActive(false);
                    }
                }
                return;
            }

            float step = RainSpeedPxPerSec * dt;
            for (int i = 0; i < _rainPool.Count; i++)
            {
                var r = _rainPool[i];
                if (!r.Active) continue;

                if (r.Rising)
                {
                    r.Height = Math.Min(RainMaxHeight, r.Height + step);
                }
                else
                {
                    r.Y += step;
                }

                if (r.Y >= RainMaxHeight)
                {
                    r.Active = false;
                    r.Rect.gameObject.SetActive(false);
                    continue;
                }

                float visibleH = Math.Min(r.Height, RainMaxHeight - r.Y);
                r.Rect.anchoredPosition = new Vector2(r.Rect.anchoredPosition.x, r.Y);
                r.Rect.sizeDelta = new Vector2(r.Rect.sizeDelta.x, Math.Max(2f, visibleH));
            }
        }
    }
}
