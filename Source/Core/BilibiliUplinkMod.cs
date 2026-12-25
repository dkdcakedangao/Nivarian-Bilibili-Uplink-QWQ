using RimWorld;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    public sealed class BilibiliUplinkSettings : ModSettings
    {
        public const float MinPipScale = 0.5f;
        public const float MaxPipScale = 2.0f;

        public bool Enabled = true;
        public float Volume = 0.8f;
        public float PlaybackSpeed = 1f;
        public float PipScale = 1f;
        public float PipX = -1f;
        public float PipY = -1f;
        public string YtDlpPath = string.Empty;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref Enabled, "Enabled", true);
            Scribe_Values.Look(ref Volume, "Volume", 0.8f);
            Scribe_Values.Look(ref PlaybackSpeed, "PlaybackSpeed", 1f);
            Scribe_Values.Look(ref PipScale, "PipScale", 1f);
            Scribe_Values.Look(ref PipX, "PipX", -1f);
            Scribe_Values.Look(ref PipY, "PipY", -1f);
            Scribe_Values.Look(ref YtDlpPath, "YtDlpPath", string.Empty);
            Volume = Mathf.Clamp01(Volume);
            PlaybackSpeed = Mathf.Clamp(PlaybackSpeed, 0.5f, 2f);
            PipScale = ClampAndSnapPipScale(PipScale);
            YtDlpPath = YtDlpPath ?? string.Empty;
        }

        public static float ClampAndSnapPipScale(float value)
        {
            float clamped = Mathf.Clamp(value, MinPipScale, MaxPipScale);
            return Mathf.Round(clamped / 0.05f) * 0.05f;
        }
    }

    public sealed class BilibiliUplinkMod : Mod
    {
        private static BilibiliUplinkMod instance;
        internal static ModContentPack ContentPack { get; private set; }
        public static BilibiliUplinkSettings Settings { get; private set; }

        private Vector2 settingsScrollPos;
        private string cachedYtDlpInput;
        private string cachedYtDlpResolved;
        private float nextYtDlpCheckRealtime = -1f;

        public static bool Enabled => Settings == null || Settings.Enabled;

        public BilibiliUplinkMod(ModContentPack content) : base(content)
        {
            instance = this;
            ContentPack = content;
            Settings = GetSettings<BilibiliUplinkSettings>();
        }

        public static void SaveSettings()
        {
            instance?.WriteSettings();
        }

        public static void OpenSettingsWindow()
        {
            if (instance == null || Find.WindowStack == null)
            {
                return;
            }

            Find.WindowStack.Add(new Dialog_ModSettings(instance));
        }

        public override string SettingsCategory()
        {
            return "NBU_SettingsCategory".Translate();
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            if (Settings == null)
            {
                Settings = GetSettings<BilibiliUplinkSettings>();
            }

            float contentHeight = !BilibiliUplinkHost.Available && !string.IsNullOrEmpty(BilibiliUplinkHost.Error) ? 560f : 500f;
            Rect viewRect = new Rect(0f, 0f, Mathf.Max(200f, inRect.width - 16f), Mathf.Max(inRect.height, contentHeight));
            Widgets.BeginScrollView(inRect, ref settingsScrollPos, viewRect);

            Listing_Standard listing = new Listing_Standard();
            listing.Begin(viewRect);

            listing.CheckboxLabeled("NBU_Enabled".Translate(), ref Settings.Enabled, "NBU_EnabledTip".Translate());
            listing.GapLine(12f);

            // 悬浮小窗口大小倍率（0.50x ~ 2.00x，步长 0.05，实时生效）
            int previewW = Mathf.RoundToInt(336f * Settings.PipScale) + 8;
            int previewH = Mathf.RoundToInt(189f * Settings.PipScale) + 8;
            listing.Label("NBU_PipScaleLabel".Translate(Settings.PipScale.ToString("0.00"), previewW, previewH));

            Rect sliderRow = listing.GetRect(28f);
            float resetW = 110f;
            Rect sliderRect = new Rect(sliderRow.x, sliderRow.y + 4f, Mathf.Max(120f, sliderRow.width - resetW - 10f), 22f);
            Rect resetRect = new Rect(sliderRect.xMax + 10f, sliderRow.y, resetW, 28f);

            float rawScale = Widgets.HorizontalSlider(
                sliderRect,
                Settings.PipScale,
                BilibiliUplinkSettings.MinPipScale,
                BilibiliUplinkSettings.MaxPipScale,
                middleAlignment: true);
            Settings.PipScale = BilibiliUplinkSettings.ClampAndSnapPipScale(rawScale);

            if (Widgets.ButtonText(resetRect, "NBU_PipScaleReset".Translate()))
            {
                Settings.PipScale = 1f;
            }

            listing.GapLine(12f);

            // B 站账号安全登录区（凭证通过 Windows DPAPI 加密独立存放于 %LOCALAPPDATA%，绝不随模组文件移动）
            BilibiliAuthManager auth = BilibiliAuthManager.Instance;
            bool loggedIn = auth.IsLoggedIn;
            bool loggingOut = auth.IsLoggingOut;

            Color prevColor = GUI.color;
            try
            {
                GUI.color = loggedIn ? new Color(0.25f, 0.90f, 0.92f, 1f) : new Color(0.75f, 0.78f, 0.82f, 1f);
                string statusText = loggedIn ? "NBU_AuthStatusLoggedIn".Translate() : "NBU_AuthStatusLoggedOut".Translate();
                listing.Label("NBU_SettingsAuthHeader".Translate(statusText));
            }
            finally
            {
                GUI.color = prevColor;
            }

            listing.Label("NBU_SettingsAuthSecurityDesc".Translate());
            listing.Gap(6f);

            Rect authBtnRow = listing.GetRect(34f);
            if (!loggedIn)
            {
                Rect loginRect = new Rect(authBtnRow.x, authBtnRow.y, 200f, authBtnRow.height);
                if (Widgets.ButtonText(loginRect, "NBU_BtnLoginQr".Translate()))
                {
                    OpenLoginFlowWithDisclaimer();
                }
            }
            else
            {
                Rect reloginRect = new Rect(authBtnRow.x, authBtnRow.y, 180f, authBtnRow.height);
                Rect logoutRect = new Rect(reloginRect.xMax + 12f, authBtnRow.y, 210f, authBtnRow.height);

                if (Widgets.ButtonText(reloginRect, "NBU_BtnReloginQr".Translate(), active: !loggingOut))
                {
                    OpenLoginFlowWithDisclaimer();
                }

                if (Widgets.ButtonText(logoutRect, (loggingOut ? "NBU_BtnLoggingOut" : "NBU_BtnLogout").Translate(), active: !loggingOut))
                {
                    auth.LogoutAsync();
                }
            }

            listing.GapLine(12f);

            // YouTube 可选本地 yt-dlp 路径配置（不填则自动查 PATH，无则回退内置直连；探测结果缓存防每帧扫盘）
            string detectedYtDlp = GetCachedYtDlpPath(Settings.YtDlpPath);
            string ytDlpStatus = !string.IsNullOrEmpty(detectedYtDlp)
                ? "NBU_YtDlpStatusReady".Translate().ToString()
                : "NBU_YtDlpStatusBuiltin".Translate().ToString();
            listing.Label("NBU_YtDlpHeader".Translate(ytDlpStatus));
            listing.Label("NBU_YtDlpDesc".Translate());
            Rect ytPathRow = listing.GetRect(28f);
            float clearW = 80f;
            Rect ytFieldRect = new Rect(ytPathRow.x, ytPathRow.y, Mathf.Max(140f, ytPathRow.width - clearW - 8f), ytPathRow.height);
            Rect ytClearRect = new Rect(ytFieldRect.xMax + 8f, ytPathRow.y, clearW, ytPathRow.height);
            string editedYtPath = Widgets.TextField(ytFieldRect, Settings.YtDlpPath ?? string.Empty);
            Settings.YtDlpPath = editedYtPath.Replace("\r", string.Empty).Replace("\n", string.Empty);
            if (Widgets.ButtonText(ytClearRect, "NBU_BtnClear".Translate()))
            {
                Settings.YtDlpPath = string.Empty;
                nextYtDlpCheckRealtime = -1f;
            }

            if (!BilibiliUplinkHost.Available && !string.IsNullOrEmpty(BilibiliUplinkHost.Error))
            {
                listing.GapLine(12f);
                Color errPrev = GUI.color;
                try
                {
                    GUI.color = ColorLibrary.RedReadable;
                    listing.Label("NBU_HostUnavailable".Translate(BilibiliUplinkHost.Error));
                }
                finally
                {
                    GUI.color = errPrev;
                }
            }

            listing.End();
            Widgets.EndScrollView();
        }

        private string GetCachedYtDlpPath(string inputPath)
        {
            string normalized = inputPath ?? string.Empty;
            float now = Time.realtimeSinceStartup;
            if (!string.Equals(normalized, cachedYtDlpInput, System.StringComparison.Ordinal) || now >= nextYtDlpCheckRealtime)
            {
                cachedYtDlpInput = normalized;
                cachedYtDlpResolved = YouTubeClient.ResolveYtDlpExecutable(normalized);
                nextYtDlpCheckRealtime = now + 5f;
            }

            return cachedYtDlpResolved;
        }

        private static void OpenLoginFlowWithDisclaimer()
        {
            if (Find.WindowStack == null)
            {
                return;
            }

            // 每次点击登录均强制先弹免责声明，确认后才打开带 180 秒时效的扫码窗。
            Find.WindowStack.Add(new Dialog_BilibiliLoginDisclaimer(delegate
            {
                Find.WindowStack.Add(new Dialog_BilibiliQrLogin());
            }));
        }
    }
}
