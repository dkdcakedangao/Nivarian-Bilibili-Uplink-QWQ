using System;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // 右下角可拖动悬浮小窗：支持渐入/渐出（Alpha + 0.92↔1.0 缩放）、拖动记位、悬停播停/放大/关闭。
    internal sealed class Window_BilibiliPip : Window
    {
        private const float FrameThickness = 4f;
        private const float BaseVideoWidth = 336f;
        private const float BaseVideoHeight = 189f;
        private const float DefaultRightMargin = 24f;
        private const float DefaultBottomMargin = 68f;
        private const float AnimDuration = 0.20f;
        private const float HoverFadeDuration = 0.14f;
        private const float MinScale = 0.92f;

        private float animProgress;
        private float hoverAlpha;
        private float lastRealtime;
        private bool closing;
        private bool dragging;
        private Vector2 dragOffset;
        private float appliedScale = 1f;
        private float lastScreenWidth;
        private float lastScreenHeight;

        public override Vector2 InitialSize => ComputeWindowSize(GetConfiguredScale());
        protected override float Margin => 0f;

        internal bool IsClosing => closing;

        internal Window_BilibiliPip()
        {
            layer = WindowLayer.SubSuper;
            doCloseX = false;
            doCloseButton = false;
            closeOnCancel = false;
            closeOnAccept = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = false;
            preventCameraMotion = false;
            focusWhenOpened = false;
            drawShadow = false;
            doWindowBackground = false;
            draggable = false;
            onlyOneOfTypeAllowed = true;
            lastRealtime = Time.realtimeSinceStartup;
        }

        protected override void SetInitialSizeAndPosition()
        {
            appliedScale = GetConfiguredScale();
            Vector2 size = ComputeWindowSize(appliedScale);
            float defaultX = UI.screenWidth - size.x - DefaultRightMargin;
            float defaultY = UI.screenHeight - size.y - DefaultBottomMargin;

            float x = defaultX;
            float y = defaultY;
            if (BilibiliUplinkMod.Settings != null
                && BilibiliUplinkMod.Settings.PipX >= 0f
                && BilibiliUplinkMod.Settings.PipY >= 0f)
            {
                x = BilibiliUplinkMod.Settings.PipX;
                y = BilibiliUplinkMod.Settings.PipY;
            }

            windowRect = ClampRectToScreen(new Rect(x, y, size.x, size.y));
            lastScreenWidth = UI.screenWidth;
            lastScreenHeight = UI.screenHeight;
        }

        internal void BeginFadeOutClose()
        {
            closing = true;
            dragging = false;
        }

        internal void CancelFadeOutAndShow()
        {
            closing = false;
        }

        internal void CloseImmediately()
        {
            dragging = false;
            closing = true;
            animProgress = 0f;
            Close(doCloseSound: false);
        }

        public override void WindowUpdate()
        {
            base.WindowUpdate();

            float targetScale = GetConfiguredScale();
            if (!Mathf.Approximately(targetScale, appliedScale))
            {
                appliedScale = targetScale;
                Vector2 newSize = ComputeWindowSize(appliedScale);
                float anchorRight = windowRect.xMax;
                float anchorBottom = windowRect.yMax;
                windowRect = ClampRectToScreen(new Rect(anchorRight - newSize.x, anchorBottom - newSize.y, newSize.x, newSize.y));
                if (BilibiliUplinkMod.Settings != null && BilibiliUplinkMod.Settings.PipX >= 0f && BilibiliUplinkMod.Settings.PipY >= 0f)
                {
                    BilibiliUplinkMod.Settings.PipX = windowRect.x;
                    BilibiliUplinkMod.Settings.PipY = windowRect.y;
                }
            }

            if (!Mathf.Approximately(lastScreenWidth, UI.screenWidth) || !Mathf.Approximately(lastScreenHeight, UI.screenHeight))
            {
                windowRect = ClampRectToScreen(windowRect);
                lastScreenWidth = UI.screenWidth;
                lastScreenHeight = UI.screenHeight;
            }

            float now = Time.realtimeSinceStartup;
            float dt = Mathf.Clamp(now - lastRealtime, 0f, 0.05f);
            lastRealtime = now;

            if (closing)
            {
                animProgress = Mathf.Max(0f, animProgress - dt / AnimDuration);
                if (animProgress <= 0.001f)
                {
                    Close(doCloseSound: false);
                    return;
                }
            }
            else
            {
                animProgress = Mathf.Min(1f, animProgress + dt / AnimDuration);
            }

            bool hovered = !closing && !dragging && windowRect.Contains(UI.MousePositionOnUIInverted);
            float targetHover = hovered ? 1f : 0f;
            float hoverStep = dt / HoverFadeDuration;
            hoverAlpha = Mathf.MoveTowards(hoverAlpha, targetHover, hoverStep);
        }

        public override void DoWindowContents(Rect inRect)
        {
            float ease = EaseOutCubic(animProgress);
            float alpha = Mathf.Clamp01(ease);
            float scale = Mathf.Lerp(MinScale, 1f, ease);

            Rect videoRect = inRect.ContractedBy(FrameThickness);
            float topBtnSize = Mathf.Clamp(Mathf.Round(26f * appliedScale), 22f, 34f);
            float topPad = Mathf.Clamp(Mathf.Round(6f * appliedScale), 4f, 10f);
            float playBtnSize = Mathf.Clamp(Mathf.Round(52f * appliedScale), 36f, 68f);

            Rect closeBtnRect = new Rect(videoRect.xMax - topBtnSize - topPad, videoRect.y + topPad, topBtnSize, topBtnSize);
            Rect expandBtnRect = new Rect(closeBtnRect.x - topBtnSize - topPad, videoRect.y + topPad, topBtnSize, topBtnSize);
            Rect playBtnRect = new Rect(videoRect.center.x - playBtnSize * 0.5f, videoRect.center.y - playBtnSize * 0.5f, playBtnSize, playBtnSize);

            bool hoverClose = !closing && !dragging && hoverAlpha > 0.05f && Mouse.IsOver(closeBtnRect);
            bool hoverExpand = !closing && !dragging && hoverAlpha > 0.05f && Mouse.IsOver(expandBtnRect);
            bool hoverPlay = !closing && !dragging && hoverAlpha > 0.05f && Mouse.IsOver(playBtnRect);

            // 交互处理在未变换的真实坐标下完成，仅绘制阶段应用缩放与淡入淡出。
            if (!closing)
            {
                HandleInteractions(inRect, playBtnRect, expandBtnRect, closeBtnRect);
            }

            Matrix4x4 prevMatrix = GUI.matrix;
            try
            {
                if (Mathf.Abs(scale - 1f) > 0.001f)
                {
                    GUIUtility.ScaleAroundPivot(new Vector2(scale, scale), inRect.center);
                }

                DrawVisuals(inRect, videoRect, playBtnRect, expandBtnRect, closeBtnRect, alpha, hoverPlay, hoverExpand, hoverClose);
            }
            finally
            {
                GUI.matrix = prevMatrix;
            }
        }

        private void HandleInteractions(Rect inRect, Rect playBtnRect, Rect expandBtnRect, Rect closeBtnRect)
        {
            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;
            Event ev = Event.current;

            if (hoverAlpha > 0.05f && !dragging)
            {
                TooltipHandler.TipRegion(closeBtnRect, "NBU_PipCloseTip".Translate());
                TooltipHandler.TipRegion(expandBtnRect, "NBU_PipExpandTip".Translate());
                TooltipHandler.TipRegion(playBtnRect, (controller.WillPlayWhenReady ? "NBU_BtnPause" : "NBU_BtnPlay").Translate());

                if (Widgets.ButtonInvisible(closeBtnRect))
                {
                    controller.StopAndClear();
                    BeginFadeOutClose();
                    return;
                }

                if (Widgets.ButtonInvisible(expandBtnRect))
                {
                    if (BilibiliUplinkTabAdapter.OpenBilibiliTab())
                    {
                        BeginFadeOutClose();
                    }

                    return;
                }

                if (controller.HasActiveMedia && Widgets.ButtonInvisible(playBtnRect))
                {
                    controller.TogglePlayPause();
                    return;
                }
            }

            if (ev == null)
            {
                return;
            }

            Vector2 screenPos = UI.MousePositionOnUIInverted;
            if (ev.type == EventType.MouseDown && ev.button == 0 && inRect.Contains(ev.mousePosition))
            {
                bool onButton = hoverAlpha > 0.05f
                    && (closeBtnRect.Contains(ev.mousePosition)
                        || expandBtnRect.Contains(ev.mousePosition)
                        || (controller.HasActiveMedia && playBtnRect.Contains(ev.mousePosition)));
                if (!onButton)
                {
                    dragging = true;
                    dragOffset = screenPos - windowRect.position;
                    ev.Use();
                }
            }
            else if (dragging && ev.type == EventType.MouseDrag && ev.button == 0)
            {
                windowRect = ClampRectToScreen(new Rect(screenPos.x - dragOffset.x, screenPos.y - dragOffset.y, windowRect.width, windowRect.height));
                ev.Use();
            }
            else if (dragging && (ev.type == EventType.MouseUp || ev.rawType == EventType.MouseUp))
            {
                dragging = false;
                windowRect = ClampRectToScreen(new Rect(screenPos.x - dragOffset.x, screenPos.y - dragOffset.y, windowRect.width, windowRect.height));
                SavePipPosition();
                if (ev.type == EventType.MouseUp)
                {
                    ev.Use();
                }
            }
            else if (dragging && !Input.GetMouseButton(0))
            {
                dragging = false;
                SavePipPosition();
            }
        }

        private void DrawVisuals(
            Rect inRect,
            Rect videoRect,
            Rect playBtnRect,
            Rect expandBtnRect,
            Rect closeBtnRect,
            float windowAlpha,
            bool hoverPlay,
            bool hoverExpand,
            bool hoverClose)
        {
            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;

            // 外底与深空视口
            Widgets.DrawBoxSolid(inRect, WithAlpha(BilibiliUplinkStyle.Surface, 0.96f * windowAlpha));
            Widgets.DrawBoxSolid(videoRect, WithAlpha(BilibiliUplinkStyle.DeepSurface, windowAlpha));

            RenderTexture tex = controller.VideoTexture;
            if (tex != null && controller.HasActiveMedia)
            {
                Color prevColor = GUI.color;
                try
                {
                    GUI.color = new Color(1f, 1f, 1f, windowAlpha);
                    GUI.DrawTexture(videoRect, tex, ScaleMode.ScaleToFit, false);
                }
                finally
                {
                    GUI.color = prevColor;
                }
            }

            // 悬停叠加层（半透明暗幕 + 细进度条 + 居中播停 + 右上放大与关闭）
            float overlayAlpha = hoverAlpha * windowAlpha;
            if (overlayAlpha > 0.01f)
            {
                Widgets.DrawBoxSolid(videoRect, new Color(0.03f, 0.05f, 0.08f, 0.42f * overlayAlpha));

                // 底部 3px 细进度条（含已缓存区段底条）
                double duration = controller.Duration;
                float ratio = duration > 0.1 ? Mathf.Clamp01((float)(controller.CurrentTime / duration)) : 0f;
                float bufRatio = duration > 0.1 ? Mathf.Clamp01((float)(controller.BufferedTime / duration)) : 0f;
                Rect thinBar = new Rect(videoRect.x, videoRect.yMax - 3f, videoRect.width, 3f);
                Widgets.DrawBoxSolid(thinBar, new Color(0.12f, 0.16f, 0.22f, 0.85f * overlayAlpha));
                if (bufRatio > 0.001f)
                {
                    Widgets.DrawBoxSolid(new Rect(thinBar.x, thinBar.y, thinBar.width * bufRatio, thinBar.height), WithAlpha(BilibiliUplinkStyle.BufferedTrack, overlayAlpha));
                }
                if (ratio > 0.001f)
                {
                    Widgets.DrawBoxSolid(new Rect(thinBar.x, thinBar.y, thinBar.width * ratio, thinBar.height), WithAlpha(BilibiliUplinkStyle.Accent, overlayAlpha));
                }

                // 右上放大按钮 & X 关闭按钮
                DrawTopIconButton(expandBtnRect, overlayAlpha, isClose: false, hovered: hoverExpand);
                DrawTopIconButton(closeBtnRect, overlayAlpha, isClose: true, hovered: hoverClose);

                // 居中播/停切换按钮（非缓冲中时显示，避免与缓冲徽章重叠）
                if (controller.HasActiveMedia && !controller.IsBuffering)
                {
                    DrawCenterPlayPauseButton(playBtnRect, controller.WillPlayWhenReady, overlayAlpha, hovered: hoverPlay);
                }
            }

            // 缓冲中常驻提示置于暗幕之后，确保悬停时文字仍清晰可读。
            if (controller.IsBuffering && windowAlpha > 0.05f)
            {
                int pct = Mathf.RoundToInt(Mathf.Clamp01(controller.BufferSliceProgress) * 100f);
                float pillW = Mathf.Min(videoRect.width - 20f, 136f);
                Rect pill = new Rect(videoRect.center.x - pillW * 0.5f, videoRect.center.y - 16f, pillW, 32f);
                Widgets.DrawBoxSolid(pill, WithAlpha(BilibiliUplinkStyle.PauseBadgeBg, windowAlpha));
                Color prevColor = GUI.color;
                TextAnchor prevAnchor = Text.Anchor;
                GameFont prevFont = Text.Font;
                try
                {
                    GUI.color = WithAlpha(BilibiliUplinkStyle.Accent, windowAlpha);
                    Widgets.DrawBox(pill, 1);
                    Text.Font = GameFont.Small;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    GUI.color = WithAlpha(BilibiliUplinkStyle.TitleText, windowAlpha);
                    Widgets.Label(pill, "NBU_StateBufferingShort".Translate(pct));
                }
                finally
                {
                    GUI.color = prevColor;
                    Text.Anchor = prevAnchor;
                    Text.Font = prevFont;
                }
            }

            // 涅瓦莲冰蓝科技外框（同步 windowAlpha 淡入淡出）
            BilibiliUplinkStyle.DrawFrame(inRect, hovered: hoverAlpha > 0.5f || dragging, railLength: 56f, alpha: windowAlpha);
        }

        private static void DrawTopIconButton(Rect rect, float alpha, bool isClose, bool hovered)
        {
            Color bg = isClose && hovered
                ? new Color(0.55f, 0.14f, 0.16f, 0.90f * alpha)
                : new Color(0.07f, 0.10f, 0.14f, (hovered ? 0.92f : 0.78f) * alpha);
            Color border = isClose && hovered
                ? new Color(1f, 0.42f, 0.40f, alpha)
                : WithAlpha(hovered ? BilibiliUplinkStyle.Accent : BilibiliUplinkStyle.TrackBorder, alpha);
            Color iconColor = WithAlpha(hovered ? Color.white : BilibiliUplinkStyle.TitleText, alpha);

            Widgets.DrawBoxSolid(rect, bg);
            Color prev = GUI.color;
            try
            {
                GUI.color = border;
                Widgets.DrawBox(rect, 1);

                if (isClose)
                {
                    float pad = Mathf.Max(5f, rect.width * 0.27f);
                    Vector2 tl = new Vector2(rect.x + pad, rect.y + pad);
                    Vector2 tr = new Vector2(rect.xMax - pad, rect.y + pad);
                    Vector2 bl = new Vector2(rect.x + pad, rect.yMax - pad);
                    Vector2 br = new Vector2(rect.xMax - pad, rect.yMax - pad);
                    Widgets.DrawLine(tl, br, iconColor, 2f);
                    Widgets.DrawLine(tr, bl, iconColor, 2f);
                }
                else
                {
                    // 放大图标：底框 + 右上扩展箭头（随按钮尺寸自适应）
                    float boxSize = Mathf.Max(9f, rect.width * 0.46f);
                    float leftPad = Mathf.Max(4.5f, rect.width * 0.22f);
                    Rect box = new Rect(rect.x + leftPad, rect.yMax - leftPad - boxSize, boxSize, boxSize);
                    GUI.color = iconColor;
                    Widgets.DrawBox(box, 1);
                    float arrowPad = Mathf.Max(4.5f, rect.width * 0.21f);
                    float headLen = Mathf.Max(4.5f, rect.width * 0.21f);
                    Vector2 from = new Vector2(rect.center.x - 1f, rect.center.y + 1f);
                    Vector2 tip = new Vector2(rect.xMax - arrowPad, rect.y + arrowPad);
                    Widgets.DrawLine(from, tip, iconColor, 2f);
                    Widgets.DrawLine(tip, new Vector2(tip.x - headLen, tip.y), iconColor, 1.8f);
                    Widgets.DrawLine(tip, new Vector2(tip.x, tip.y + headLen), iconColor, 1.8f);
                }
            }
            finally
            {
                GUI.color = prev;
            }
        }

        private static void DrawCenterPlayPauseButton(Rect rect, bool isPlaying, float alpha, bool hovered)
        {
            Color bg = new Color(0.05f, 0.09f, 0.13f, (hovered ? 0.90f : 0.76f) * alpha);
            Color border = WithAlpha(hovered ? Color.white : BilibiliUplinkStyle.Accent, alpha);
            Color iconColor = WithAlpha(hovered ? Color.white : BilibiliUplinkStyle.Accent, alpha);

            Widgets.DrawBoxSolid(rect, bg);
            Color prev = GUI.color;
            try
            {
                GUI.color = border;
                Widgets.DrawBox(rect, hovered ? 2 : 1);

                float unit = rect.width / 52f;
                if (isPlaying)
                {
                    float barW = Mathf.Max(3.5f, 5f * unit);
                    float barH = Mathf.Max(14f, 20f * unit);
                    float gapHalf = Mathf.Max(2f, 3f * unit);
                    float y = rect.center.y - barH * 0.5f;
                    Widgets.DrawBoxSolid(new Rect(rect.center.x - gapHalf - barW, y, barW, barH), iconColor);
                    Widgets.DrawBoxSolid(new Rect(rect.center.x + gapHalf, y, barW, barH), iconColor);
                }
                else
                {
                    // 水平阶梯绘制实心右指三角，避免依赖字体 glyph 缺字。
                    float height = Mathf.Max(15f, 22f * unit);
                    float width = Mathf.Max(12f, 18f * unit);
                    float left = rect.center.x - width * 0.40f;
                    int steps = 11;
                    float sliceH = height / steps;
                    for (int i = 0; i < steps; i++)
                    {
                        float t = (i + 0.5f) / steps;
                        float distFromMid = Mathf.Abs(t - 0.5f) * 2f;
                        float w = Mathf.Max(2f, width * (1f - distFromMid));
                        float y = rect.center.y - height * 0.5f + i * sliceH;
                        Widgets.DrawBoxSolid(new Rect(left, y, w, sliceH + 0.5f), iconColor);
                    }
                }
            }
            finally
            {
                GUI.color = prev;
            }
        }

        private static float GetConfiguredScale()
        {
            return BilibiliUplinkSettings.ClampAndSnapPipScale(BilibiliUplinkMod.Settings != null ? BilibiliUplinkMod.Settings.PipScale : 1f);
        }

        private static Vector2 ComputeWindowSize(float scale)
        {
            float width = Mathf.Round(BaseVideoWidth * scale) + FrameThickness * 2f;
            float height = Mathf.Round(BaseVideoHeight * scale) + FrameThickness * 2f;
            return new Vector2(width, height);
        }

        private void SavePipPosition()
        {
            if (BilibiliUplinkMod.Settings == null)
            {
                return;
            }

            BilibiliUplinkMod.Settings.PipX = windowRect.x;
            BilibiliUplinkMod.Settings.PipY = windowRect.y;
            BilibiliUplinkMod.SaveSettings();
        }

        private static Rect ClampRectToScreen(Rect rect)
        {
            float maxX = Mathf.Max(0f, UI.screenWidth - rect.width);
            float maxY = Mathf.Max(0f, UI.screenHeight - rect.height);
            rect.x = Mathf.Clamp(rect.x, 0f, maxX);
            rect.y = Mathf.Clamp(rect.y, 0f, maxY);
            return rect;
        }

        private static float EaseOutCubic(float t)
        {
            float clamped = Mathf.Clamp01(t);
            float inv = 1f - clamped;
            return 1f - inv * inv * inv;
        }

        private static Color WithAlpha(Color color, float alpha)
        {
            return new Color(color.r, color.g, color.b, color.a * Mathf.Clamp01(alpha));
        }
    }
}
