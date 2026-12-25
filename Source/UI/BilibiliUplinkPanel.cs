using System;
using System.Collections.Generic;
using Nivarian_Race.Code.UI;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // 上行链路哔哩哔哩分页：精简终端风大窗，所有播放状态读写自 BilibiliPlaybackController。
    internal sealed class BilibiliUplinkPanel
    {
        internal const string UrlFieldControlName = "NBU_UrlInput";
        private const float TopBarHeight = 46f;
        private const float InfoBarHeight = 32f;
        private const float ControlBarHeight = 80f;
        private const float Gap = 8f;

        private string urlInput = string.Empty;
        private bool scrubbingProgress;
        private float scrubRatio;
        private bool draggingVolume;
        private float draggingVolumeValue;

        internal bool IsUrlFieldFocused { get; private set; }

        internal void ResetDragState()
        {
            scrubbingProgress = false;
            draggingVolume = false;
            IsUrlFieldFocused = false;
        }

        internal void SubmitCurrentUrl()
        {
            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;
            string cleaned = SanitizeUrlInput(urlInput);
            urlInput = cleaned;
            if (controller.IsLoading || string.IsNullOrWhiteSpace(cleaned))
            {
                return;
            }

            ClearUrlFocus();
            controller.LoadUrl(cleaned);
        }

        private void ClearUrlFocus()
        {
            IsUrlFieldFocused = false;
            GUI.FocusControl(null);
            GUIUtility.keyboardControl = 0;
        }

        private static string SanitizeUrlInput(string raw)
        {
            return string.IsNullOrEmpty(raw)
                ? string.Empty
                : raw.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        }

        internal void Draw(Rect content, UplinkTabDrawContext context)
        {
            // 本体 content 已距 inRect.yMax 留 10px；再避让左下 Konami 栏(26px侵入)与右下图标(SideUtilityPadding-14px侵入)。
            float bottomReserve = Mathf.Max((context != null ? context.SideUtilityPadding : 0f) - 4f, 34f);
            Rect area = new Rect(content.x, content.y, content.width, Mathf.Max(0f, content.height - bottomReserve));

            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;
            Rect topRect = new Rect(area.x, area.y, area.width, TopBarHeight);
            Rect bottomRect = new Rect(area.x, Mathf.Max(topRect.yMax + Gap, area.yMax - ControlBarHeight), area.width, ControlBarHeight);

            float middleAvailable = Mathf.Max(0f, bottomRect.y - topRect.yMax - Gap * 2f);
            bool showInfoBar = controller.CurrentVideo != null && middleAvailable >= InfoBarHeight + Gap + 40f;
            float infoHeight = showInfoBar ? InfoBarHeight + Gap : 0f;
            Rect stageArea = new Rect(
                area.x,
                topRect.yMax + Gap,
                area.width,
                Mathf.Max(0f, middleAvailable - infoHeight));

            DrawTopBar(topRect, controller);
            BilibiliUplinkTabAdapter.TryHandlePlaybackShortcuts(Event.current, IsUrlFieldFocused);
            if (stageArea.height > 1f)
            {
                DrawVideoStage(stageArea, controller);
            }

            if (showInfoBar)
            {
                Rect infoRect = new Rect(area.x, stageArea.yMax + Gap, area.width, InfoBarHeight);
                DrawVideoInfoBar(infoRect, controller);
            }

            DrawControlBar(bottomRect, controller);
        }

        private void DrawTopBar(Rect rect, BilibiliPlaybackController controller)
        {
            BilibiliUplinkStyle.DrawPanel(rect, active: false, hovered: Mouse.IsOver(rect), railLength: 120f);
            BilibiliUplinkStyle.DrawTitleMark(rect);

            Rect inner = rect.ContractedBy(8f);
            inner.xMin += 6f;

            float actionBtnWidth = 88f;
            float pasteBtnWidth = 72f;
            float spacing = 6f;

            Rect actionRect = new Rect(inner.xMax - actionBtnWidth, inner.y, actionBtnWidth, inner.height);
            Rect pasteRect = new Rect(actionRect.x - spacing - pasteBtnWidth, inner.y, pasteBtnWidth, inner.height);
            Rect inputRect = new Rect(inner.x, inner.y, Mathf.Max(120f, pasteRect.x - spacing - inner.x), inner.height);

            Event ev = Event.current;
            bool canLoad = !string.IsNullOrWhiteSpace(urlInput);
            bool submitByEnter = !controller.IsLoading
                && canLoad
                && ev != null
                && ev.type == EventType.KeyDown
                && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter)
                && GUI.GetNameOfFocusedControl() == UrlFieldControlName;

            if (submitByEnter)
            {
                ev.Use();
            }

            GUI.SetNextControlName(UrlFieldControlName);
            string edited = Widgets.TextField(inputRect, urlInput ?? string.Empty);
            urlInput = edited.Replace("\r", string.Empty).Replace("\n", string.Empty);
            IsUrlFieldFocused = string.Equals(GUI.GetNameOfFocusedControl(), UrlFieldControlName, StringComparison.Ordinal);

            if (string.IsNullOrEmpty(urlInput) && Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color prevColor = GUI.color;
                TextAnchor prevAnchor = Text.Anchor;
                try
                {
                    GUI.color = BilibiliUplinkStyle.MutedText;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Rect hintRect = new Rect(inputRect.x + 8f, inputRect.y, inputRect.width - 12f, inputRect.height);
                    Widgets.Label(hintRect, "NBU_UrlPlaceholder".Translate());
                }
                finally
                {
                    GUI.color = prevColor;
                    Text.Anchor = prevAnchor;
                }
            }

            if (BilibiliUplinkStyle.DrawButton(pasteRect, "NBU_BtnPaste".Translate(), active: !controller.IsLoading))
            {
                string clip = GUIUtility.systemCopyBuffer;
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    urlInput = clip.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                }
            }

            if (controller.IsLoading)
            {
                if (BilibiliUplinkStyle.DrawButton(actionRect, "NBU_BtnCancel".Translate(), active: true, highlighted: true))
                {
                    controller.CancelLoading();
                }
            }
            else
            {
                bool ready = !string.IsNullOrWhiteSpace(urlInput);
                if (submitByEnter || BilibiliUplinkStyle.DrawButton(actionRect, "NBU_BtnParse".Translate(), active: ready, highlighted: ready))
                {
                    SubmitCurrentUrl();
                }
            }
        }

        private void DrawVideoStage(Rect rect, BilibiliPlaybackController controller)
        {
            Widgets.DrawBoxSolid(rect, BilibiliUplinkStyle.DeepSurface);
            BilibiliUplinkStyle.DrawFrame(rect, hovered: Mouse.IsOver(rect), railLength: 140f);

            Rect inner = rect.ContractedBy(4f);
            RenderTexture texture = controller.VideoTexture;

            if (texture != null && controller.HasActiveMedia)
            {
                Rect viewport = FitAspect16x9(inner, controller.VideoWidth, controller.VideoHeight);
                GUI.DrawTexture(viewport, texture, ScaleMode.ScaleToFit, false);

                if (Widgets.ButtonInvisible(viewport))
                {
                    ClearUrlFocus();
                    controller.TogglePlayPause();
                }

                if (controller.IsBuffering)
                {
                    int pct = Mathf.RoundToInt(Mathf.Clamp01(controller.BufferSliceProgress) * 100f);
                    DrawCenterBadge(viewport, "NBU_StateBuffering".Translate(pct), BilibiliUplinkStyle.Accent, width: 204f);
                }
                else if (controller.IsPaused)
                {
                    DrawCenterBadge(viewport, "NBU_StatePaused".Translate(), BilibiliUplinkStyle.Accent);
                }

                if (controller.IsSwitchingQuality)
                {
                    DrawTopRightBanner(inner, "NBU_StateSwitchingQuality".Translate(Mathf.RoundToInt(Mathf.Clamp01(controller.DownloadProgress) * 100f)), BilibiliUplinkStyle.Accent);
                }
                else if (!string.IsNullOrEmpty(controller.NoticeMessage))
                {
                    DrawTopRightBanner(inner, controller.NoticeMessage, BilibiliUplinkStyle.Accent);
                }

                return;
            }

            if (controller.State == BilibiliPlaybackState.Buffering)
            {
                int pct = Mathf.RoundToInt(Mathf.Clamp01(controller.BufferSliceProgress) * 100f);
                DrawCenterStatus(inner, "NBU_StateBuffering".Translate(pct), showProgress: true, progress: controller.BufferSliceProgress, subtext: null);
                return;
            }

            if (controller.State == BilibiliPlaybackState.Resolving)
            {
                DrawCenterStatus(inner, "NBU_StateResolving".Translate(), showProgress: false, progress: 0f, subtext: null);
                return;
            }

            if (controller.State == BilibiliPlaybackState.Downloading)
            {
                bool hasTotalBytes = controller.TotalBytes > 0;
                string title = controller.IsDashInitialBuffering
                    ? "NBU_StateDownloadingFirstSlice".Translate()
                    : "NBU_StateDownloading".Translate();
                string detail = hasTotalBytes
                    ? string.Format("{0} / {1} ({2}%)",
                        BilibiliUplinkStyle.FormatBytes(controller.DownloadedBytes),
                        BilibiliUplinkStyle.FormatBytes(controller.TotalBytes),
                        Mathf.RoundToInt(Mathf.Clamp01(controller.DownloadProgress) * 100f))
                    : (controller.IsDashInitialBuffering && controller.DownloadProgress > 0.001f
                        ? Mathf.RoundToInt(Mathf.Clamp01(controller.DownloadProgress) * 100f) + "%"
                        : BilibiliUplinkStyle.FormatBytes(controller.DownloadedBytes));
                DrawCenterStatus(inner, title, showProgress: true, progress: controller.DownloadProgress, subtext: detail);
                return;
            }

            if (controller.State == BilibiliPlaybackState.Preparing)
            {
                DrawCenterStatus(inner, "NBU_StatePreparing".Translate(), showProgress: false, progress: 0f, subtext: null);
                return;
            }

            if (controller.State == BilibiliPlaybackState.Error)
            {
                DrawCenterError(inner, controller.ErrorMessage ?? "NBU_UnknownError".Translate().ToString());
                return;
            }

            DrawCenterStatus(inner, "NBU_IdleHint".Translate(), showProgress: false, progress: 0f, subtext: "NBU_IdleSubHint".Translate());
        }

        private void DrawVideoInfoBar(Rect rect, BilibiliPlaybackController controller)
        {
            BilibiliUplinkStyle.DrawPanel(rect, active: false, hovered: false, railLength: 60f);
            BilibiliVideoInfo video = controller.CurrentVideo;
            Rect inner = rect.ContractedBy(6f);

            bool hasMultiPage = video.Pages != null && video.Pages.Count > 1;
            float pageBtnWidth = hasMultiPage ? 150f : 0f;

            if (hasMultiPage)
            {
                Rect pageRect = new Rect(inner.xMax - pageBtnWidth, inner.y, pageBtnWidth, inner.height);
                BilibiliVideoPage currentPage = video.Pages[Mathf.Clamp(controller.CurrentPageIndex, 0, video.Pages.Count - 1)];
                string pageLabel = "NBU_PageSelector".Translate(currentPage.Page, video.Pages.Count);
                if (BilibiliUplinkStyle.DrawButton(pageRect, pageLabel, active: !controller.IsLoading))
                {
                    OpenPageMenu(controller, video);
                }

                inner.xMax = pageRect.x - 8f;
            }

            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            bool prevWrap = Text.WordWrap;
            try
            {
                Text.WordWrap = false;
                Text.Anchor = TextAnchor.MiddleLeft;
                string authorPart = string.IsNullOrEmpty(video.Author) ? string.Empty : "  ·  UP: " + video.Author;
                GUI.color = BilibiliUplinkStyle.TitleText;
                Widgets.Label(inner, video.Title + authorPart);
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
                Text.WordWrap = prevWrap;
            }
        }

        private void DrawControlBar(Rect rect, BilibiliPlaybackController controller)
        {
            BilibiliUplinkStyle.DrawPanel(rect, active: false, hovered: false, railLength: 100f);
            Rect inner = rect.ContractedBy(8f);

            // 第一行：时间 + 可拖动进度条
            Rect timelineRow = new Rect(inner.x, inner.y, inner.width, 24f);
            float timeWidth = 64f;
            Rect leftTimeRect = new Rect(timelineRow.x, timelineRow.y, timeWidth, timelineRow.height);
            Rect rightTimeRect = new Rect(timelineRow.xMax - timeWidth, timelineRow.y, timeWidth, timelineRow.height);
            Rect scrubRect = new Rect(leftTimeRect.xMax + 6f, timelineRow.y, Mathf.Max(60f, rightTimeRect.x - leftTimeRect.xMax - 12f), timelineRow.height);

            double duration = controller.Duration;
            bool canSeek = controller.HasActiveMedia && duration > 0.1;
            float liveRatio = canSeek ? Mathf.Clamp01((float)(controller.CurrentTime / duration)) : 0f;
            float bufferedRatio = canSeek ? Mathf.Clamp01((float)(controller.BufferedTime / duration)) : 0f;
            float displayRatio = scrubbingProgress ? scrubRatio : liveRatio;

            float updatedRatio = BilibiliUplinkStyle.DrawScrubBar(
                scrubRect,
                displayRatio,
                canSeek,
                ref scrubbingProgress,
                out bool ratioChanged,
                out bool ratioCommitted,
                bufferedRatio);

            if (ratioChanged)
            {
                scrubRatio = updatedRatio;
            }

            if (ratioCommitted && canSeek)
            {
                controller.Seek(duration * updatedRatio);
            }

            double shownTime = scrubbingProgress && canSeek ? duration * scrubRatio : controller.CurrentTime;
            DrawTimeLabel(leftTimeRect, BilibiliUplinkStyle.FormatTime(shownTime), TextAnchor.MiddleRight);
            DrawTimeLabel(rightTimeRect, BilibiliUplinkStyle.FormatTime(duration), TextAnchor.MiddleLeft);

            // 第二行：播放按钮 + 登录状态徽章（左） + 倍速/清晰度/音量（右），窄窗按比例收缩避免左右重叠
            Rect btnRow = new Rect(inner.x, timelineRow.yMax + 8f, inner.width, Mathf.Max(26f, inner.yMax - timelineRow.yMax - 8f));
            float gap = btnRow.width < 720f ? 4f : 6f;
            float scale = Mathf.Clamp(btnRow.width / 720f, 0.70f, 1f);
            float playW = Mathf.Round(70f * scale);
            float seekW = Mathf.Round(58f * scale);
            float stopW = Mathf.Round(58f * scale);
            float authW = Mathf.Round(74f * scale);
            float speedW = Mathf.Round(62f * scale);
            float qualityW = Mathf.Round(82f * scale);
            float muteW = Mathf.Round(54f * scale);

            float x = btnRow.x;
            bool hasMedia = controller.HasActiveMedia;
            bool showPause = controller.WillPlayWhenReady;
            string playPauseLabel = showPause ? "NBU_BtnPause".Translate() : "NBU_BtnPlay".Translate();
            Rect playRect = new Rect(x, btnRow.y, playW, btnRow.height);
            if (BilibiliUplinkStyle.DrawButton(playRect, playPauseLabel, active: hasMedia, highlighted: showPause))
            {
                controller.TogglePlayPause();
            }
            x = playRect.xMax + gap;

            Rect backRect = new Rect(x, btnRow.y, seekW, btnRow.height);
            if (BilibiliUplinkStyle.DrawButton(backRect, "-10s", active: hasMedia))
            {
                controller.SeekRelative(-10.0);
            }
            x = backRect.xMax + gap;

            Rect fwdRect = new Rect(x, btnRow.y, seekW, btnRow.height);
            if (BilibiliUplinkStyle.DrawButton(fwdRect, "+10s", active: hasMedia))
            {
                controller.SeekRelative(10.0);
            }
            x = fwdRect.xMax + gap;

            Rect stopRect = new Rect(x, btnRow.y, stopW, btnRow.height);
            if (BilibiliUplinkStyle.DrawButton(stopRect, "NBU_BtnStop".Translate(), active: hasMedia || controller.IsLoading))
            {
                controller.StopAndClear();
            }
            x = stopRect.xMax + gap;

            // 左下角按钮右侧：仅展示“已登录 / 未登录”（隐藏昵称/UID 防录屏泄露），点击直达 Mod 选项页
            bool loggedIn = BilibiliAuthManager.Instance.IsLoggedIn;
            Rect authRect = new Rect(x, btnRow.y, authW, btnRow.height);
            TooltipHandler.TipRegion(authRect, (loggedIn ? "NBU_AuthBadgeLoggedInTip" : "NBU_AuthBadgeLoggedOutTip").Translate());
            string authLabel = (loggedIn ? "NBU_AuthStatusLoggedIn" : "NBU_AuthStatusLoggedOut").Translate();
            if (BilibiliUplinkStyle.DrawButton(authRect, authLabel, active: true, highlighted: loggedIn))
            {
                ClearUrlFocus();
                BilibiliUplinkMod.OpenSettingsWindow();
            }

            // 右侧从右往左排布：音量条 -> 静音 -> 清晰度 -> 倍速
            float fixedRight = muteW + qualityW + speedW + gap * 3f;
            float maxVolW = Mathf.Max(48f, btnRow.xMax - authRect.xMax - gap * 2f - fixedRight);
            float volBarWidth = Mathf.Min(100f, maxVolW);

            float rightX = btnRow.xMax;
            Rect volBarRect = new Rect(rightX - volBarWidth, btnRow.y, volBarWidth, btnRow.height);
            float shownVolume = draggingVolume ? draggingVolumeValue : (controller.IsMuted ? 0f : controller.Volume);
            float newVol = BilibiliUplinkStyle.DrawScrubBar(
                volBarRect,
                shownVolume,
                interactive: true,
                ref draggingVolume,
                out bool volChanged,
                out bool volCommitted);
            if (volChanged)
            {
                draggingVolumeValue = newVol;
            }
            if (volChanged || volCommitted)
            {
                controller.SetVolume(newVol, persist: volCommitted);
            }
            rightX = volBarRect.x - gap;

            Rect muteRect = new Rect(rightX - muteW, btnRow.y, muteW, btnRow.height);
            string muteLabel = controller.IsMuted || controller.Volume <= 0.001f ? "NBU_BtnMuted".Translate() : "NBU_BtnSound".Translate();
            if (BilibiliUplinkStyle.DrawButton(muteRect, muteLabel, active: true, highlighted: controller.IsMuted))
            {
                controller.ToggleMute();
            }
            rightX = muteRect.x - gap;

            bool hasQualities = controller.AvailableQualities != null && controller.AvailableQualities.Count > 0;
            Rect qualityRect = new Rect(rightX - qualityW, btnRow.y, qualityW, btnRow.height);
            string qualityLabel = ResolveQualityLabel(controller);
            if (BilibiliUplinkStyle.DrawButton(qualityRect, qualityLabel, active: hasQualities && !controller.IsLoading))
            {
                OpenQualityMenu(controller);
            }
            rightX = qualityRect.x - gap;

            Rect speedRect = new Rect(rightX - speedW, btnRow.y, speedW, btnRow.height);
            string speedLabel = controller.PlaybackSpeed.ToString("0.##") + "x";
            if (BilibiliUplinkStyle.DrawButton(speedRect, speedLabel, active: true, highlighted: !Mathf.Approximately(controller.PlaybackSpeed, 1f)))
            {
                OpenSpeedMenu(controller);
            }
        }

        private static void OpenSpeedMenu(BilibiliPlaybackController controller)
        {
            List<FloatMenuOption> options = new List<FloatMenuOption>();
            foreach (float speed in BilibiliPlaybackController.SpeedPresets)
            {
                float captured = speed;
                string label = captured.ToString("0.##") + "x";
                options.Add(new FloatMenuOption(label, delegate { controller.SetPlaybackSpeed(captured); }));
            }

            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void OpenQualityMenu(BilibiliPlaybackController controller)
        {
            List<FloatMenuOption> options = new List<FloatMenuOption>();
            foreach (BilibiliQualityOption quality in controller.AvailableQualities)
            {
                int qn = quality.Qn;
                string label = qn == controller.CurrentQuality ? "* " + quality.Description : quality.Description;
                options.Add(new FloatMenuOption(label, delegate { controller.SelectQuality(qn); }));
            }

            if (options.Count > 0)
            {
                Find.WindowStack.Add(new FloatMenu(options));
            }
        }

        private static void OpenPageMenu(BilibiliPlaybackController controller, BilibiliVideoInfo video)
        {
            List<FloatMenuOption> options = new List<FloatMenuOption>();
            for (int i = 0; i < video.Pages.Count; i++)
            {
                int index = i;
                BilibiliVideoPage page = video.Pages[i];
                string prefix = index == controller.CurrentPageIndex ? "* " : string.Empty;
                string badge = string.IsNullOrWhiteSpace(page.Badge) ? string.Empty : " [" + page.Badge + "]";
                string label = string.Format("{0}P{1} {2}{3}", prefix, page.Page, page.PartTitle, badge);
                options.Add(new FloatMenuOption(label, delegate { controller.SelectPage(index); }));
            }

            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static string ResolveQualityLabel(BilibiliPlaybackController controller)
        {
            if (controller.AvailableQualities != null)
            {
                foreach (BilibiliQualityOption q in controller.AvailableQualities)
                {
                    if (q.Qn == controller.CurrentQuality)
                    {
                        return q.Description;
                    }
                }
            }

            return controller.CurrentQuality > 0
                ? controller.CurrentQuality + "P"
                : "NBU_BtnQuality".Translate().ToString();
        }

        private static Rect FitAspect16x9(Rect bounds, int videoWidth, int videoHeight)
        {
            float aspect = (videoWidth > 0 && videoHeight > 0) ? (float)videoWidth / videoHeight : (16f / 9f);
            float boundsAspect = bounds.width / Mathf.Max(1f, bounds.height);
            if (boundsAspect > aspect)
            {
                float width = bounds.height * aspect;
                return new Rect(bounds.center.x - width * 0.5f, bounds.y, width, bounds.height);
            }

            float height = bounds.width / aspect;
            return new Rect(bounds.x, bounds.center.y - height * 0.5f, bounds.width, height);
        }

        private static void DrawCenterStatus(Rect rect, string title, bool showProgress, float progress, string subtext)
        {
            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            GameFont prevFont = Text.Font;
            try
            {
                float blockHeight = showProgress ? 84f : 56f;
                float top = rect.center.y - blockHeight * 0.5f;

                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = BilibiliUplinkStyle.TitleText;
                Widgets.Label(new Rect(rect.x + 24f, top, rect.width - 48f, 30f), title);

                if (showProgress)
                {
                    float barWidth = Mathf.Min(360f, rect.width - 80f);
                    Rect barRect = new Rect(rect.center.x - barWidth * 0.5f, top + 36f, barWidth, 12f);
                    float animatedFill = progress >= 0f ? progress : Mathf.PingPong(Time.realtimeSinceStartup * 0.6f, 1f);
                    BilibiliUplinkStyle.DrawProgressBar(barRect, animatedFill);
                }

                if (!string.IsNullOrEmpty(subtext))
                {
                    Text.Font = GameFont.Small;
                    GUI.color = BilibiliUplinkStyle.MutedText;
                    float subTop = showProgress ? top + 54f : top + 32f;
                    Widgets.Label(new Rect(rect.x + 24f, subTop, rect.width - 48f, 24f), subtext);
                }
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
                Text.Font = prevFont;
            }
        }

        private static void DrawCenterError(Rect rect, string errorMessage)
        {
            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            try
            {
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = BilibiliUplinkStyle.ErrorText;
                Widgets.Label(rect.ContractedBy(32f), "NBU_ErrorPrefix".Translate(errorMessage));
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
            }
        }

        private static void DrawCenterBadge(Rect rect, string text, Color borderColor, float width = 144f)
        {
            Rect badge = new Rect(rect.center.x - width * 0.5f, rect.center.y - 22f, width, 44f);
            Widgets.DrawBoxSolid(badge, BilibiliUplinkStyle.PauseBadgeBg);

            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            GameFont prevFont = Text.Font;
            try
            {
                GUI.color = borderColor;
                Widgets.DrawBox(badge, 1);
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = BilibiliUplinkStyle.TitleText;
                Widgets.Label(badge, text);
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
                Text.Font = prevFont;
            }
        }

        private static void DrawTopRightBanner(Rect bounds, string text, Color borderColor)
        {
            float width = Mathf.Min(320f, bounds.width - 24f);
            Rect banner = new Rect(bounds.xMax - width - 10f, bounds.y + 10f, width, 28f);
            Widgets.DrawBoxSolid(banner, BilibiliUplinkStyle.PauseBadgeBg);

            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            bool prevWrap = Text.WordWrap;
            try
            {
                GUI.color = borderColor;
                Widgets.DrawBox(banner, 1);
                Text.WordWrap = false;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = BilibiliUplinkStyle.TitleText;
                Widgets.Label(banner.ContractedBy(6f, 0f), text);
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
                Text.WordWrap = prevWrap;
            }
        }

        private static void DrawTimeLabel(Rect rect, string text, TextAnchor anchor)
        {
            Color prevColor = GUI.color;
            TextAnchor prevAnchor = Text.Anchor;
            try
            {
                GUI.color = BilibiliUplinkStyle.MutedText;
                Text.Anchor = anchor;
                Widgets.Label(rect, text);
            }
            finally
            {
                GUI.color = prevColor;
                Text.Anchor = prevAnchor;
            }
        }
    }
}
