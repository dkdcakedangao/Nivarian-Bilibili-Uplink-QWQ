using System;
using Nivarian.Helper;
using Nivarian_Race.Code.UI;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // 复用涅瓦莲本体上行链路视觉规范：深空底板、冰青导轨框、九宫格科技按钮与自绘冰青进度条。
    internal static class BilibiliUplinkStyle
    {
        internal static readonly Color Accent = NivarianUIConst.Accent;
        internal static readonly Color Surface = NivarianUIConst.ChromeSurface;
        internal static readonly Color DeepSurface = NivarianUIConst.DeepBackground;
        internal static readonly Color TrackBg = new Color(0.11f, 0.14f, 0.18f, 0.95f);
        internal static readonly Color BufferedTrack = new Color(0.24f, 0.56f, 0.68f, 0.58f);
        internal static readonly Color TrackBorder = new Color(0.28f, 0.45f, 0.54f, 0.7f);
        internal static readonly Color MutedText = new Color(0.72f, 0.80f, 0.86f, 0.85f);
        internal static readonly Color TitleText = NivarianUIConst.ChromeTitle;
        internal static readonly Color ErrorText = new Color(1f, 0.46f, 0.42f, 1f);
        internal static readonly Color PauseBadgeBg = new Color(0.05f, 0.08f, 0.11f, 0.78f);

        internal static void DrawPanel(Rect rect, bool active = false, bool hovered = false, float railLength = 90f)
        {
            NivarianVisualHelper.DrawOpenUIPanel(rect, Surface, active, hovered, railLength);
        }

        internal static void DrawFrame(Rect rect, bool hovered = false, float railLength = 90f, float alpha = 1f)
        {
            Color tint = new Color(Accent.r, Accent.g, Accent.b, Accent.a * Mathf.Clamp01(alpha));
            NivarianVisualHelper.DrawOpenUIFrame(rect, tint, hovered, railLength);
        }

        internal static void DrawTitleMark(Rect headerRect)
        {
            NivarianVisualHelper.DrawUITitleMark(headerRect, 8f);
        }

        internal static bool DrawButton(Rect rect, string label, bool active = true, bool highlighted = false)
        {
            Color prevColor = GUI.color;
            try
            {
                if (highlighted && active)
                {
                    GUI.color = Accent;
                }

                return NivarianVisualHelper.DrawNivarianTechBtn(rect, label, TextAnchor.MiddleCenter, active);
            }
            finally
            {
                GUI.color = prevColor;
            }
        }

        internal static void DrawProgressBar(Rect rect, float fillPercent)
        {
            float clamped = Mathf.Clamp01(fillPercent);
            Widgets.DrawBoxSolid(rect, TrackBg);
            if (clamped > 0.001f)
            {
                Rect fill = new Rect(rect.x, rect.y, rect.width * clamped, rect.height);
                Widgets.DrawBoxSolid(fill, Accent);
            }

            Color prev = GUI.color;
            try
            {
                GUI.color = TrackBorder;
                Widgets.DrawBox(rect, 1);
            }
            finally
            {
                GUI.color = prev;
            }
        }

        // 支持点击与按住拖动的冰青轨道滑条；松手时 committed=true；可选绘制已缓存区段底条。
        internal static float DrawScrubBar(
            Rect hitRect,
            float value,
            bool interactive,
            ref bool dragging,
            out bool changed,
            out bool committed,
            float bufferedRatio = 0f)
        {
            changed = false;
            committed = false;
            float clamped = Mathf.Clamp01(value);
            float buffered = Mathf.Clamp01(bufferedRatio);

            float trackHeight = 6f;
            Rect trackRect = new Rect(hitRect.x, hitRect.center.y - trackHeight * 0.5f, hitRect.width, trackHeight);

            Event ev = Event.current;
            if (interactive && ev != null)
            {
                if (ev.type == EventType.MouseDown && ev.button == 0 && hitRect.Contains(ev.mousePosition))
                {
                    dragging = true;
                    clamped = ComputeRatio(trackRect, ev.mousePosition.x);
                    changed = true;
                    ev.Use();
                }
                else if (dragging && ev.type == EventType.MouseDrag && ev.button == 0)
                {
                    clamped = ComputeRatio(trackRect, ev.mousePosition.x);
                    changed = true;
                    ev.Use();
                }
                else if (dragging && (ev.type == EventType.MouseUp || ev.rawType == EventType.MouseUp))
                {
                    dragging = false;
                    clamped = ComputeRatio(trackRect, ev.mousePosition.x);
                    changed = true;
                    committed = true;
                    if (ev.type == EventType.MouseUp)
                    {
                        ev.Use();
                    }
                }
                else if (dragging && !Input.GetMouseButton(0))
                {
                    // 非 MouseUp 阶段（如 Layout）绝不重算 ev.mousePosition，沿用上次有效拖动值提交。
                    dragging = false;
                    committed = true;
                }
            }
            else if (!interactive)
            {
                dragging = false;
            }

            bool hovered = interactive && (dragging || Mouse.IsOver(hitRect));
            Widgets.DrawBoxSolid(trackRect, TrackBg);
            if (buffered > 0.001f)
            {
                Rect bufFill = new Rect(trackRect.x, trackRect.y, trackRect.width * buffered, trackRect.height);
                Widgets.DrawBoxSolid(bufFill, BufferedTrack);
            }

            if (clamped > 0.001f)
            {
                Rect fill = new Rect(trackRect.x, trackRect.y, trackRect.width * clamped, trackRect.height);
                Widgets.DrawBoxSolid(fill, interactive ? Accent : MutedText);
            }

            Color prev = GUI.color;
            try
            {
                GUI.color = hovered ? Accent : TrackBorder;
                Widgets.DrawBox(trackRect, 1);
            }
            finally
            {
                GUI.color = prev;
            }

            if (interactive)
            {
                float thumbSize = hovered ? 12f : 10f;
                float thumbX = trackRect.x + trackRect.width * clamped - thumbSize * 0.5f;
                Rect thumbRect = new Rect(thumbX, hitRect.center.y - thumbSize * 0.5f, thumbSize, thumbSize);
                Widgets.DrawBoxSolid(thumbRect, hovered ? Color.white : Accent);
            }

            return clamped;
        }

        internal static string FormatTime(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0.0)
            {
                seconds = 0.0;
            }

            int total = (int)Math.Floor(seconds);
            int hours = total / 3600;
            int minutes = (total % 3600) / 60;
            int secs = total % 60;
            return hours > 0
                ? string.Format("{0:D2}:{1:D2}:{2:D2}", hours, minutes, secs)
                : string.Format("{0:D2}:{1:D2}", minutes, secs);
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes <= 0)
            {
                return "0 B";
            }

            const double mb = 1024.0 * 1024.0;
            if (bytes >= mb)
            {
                return (bytes / mb).ToString("0.0") + " MB";
            }

            return (bytes / 1024.0).ToString("0") + " KB";
        }

        private static float ComputeRatio(Rect track, float mouseX)
        {
            if (track.width <= 1f)
            {
                return 0f;
            }

            return Mathf.Clamp01((mouseX - track.x) / track.width);
        }
    }
}
