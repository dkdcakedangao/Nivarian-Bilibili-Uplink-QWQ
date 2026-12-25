using Verse;

namespace NivarianBilibiliUplink
{
    // 协调大窗（上行链路哔哩哔哩页）与右下角小窗之间的自动显隐与生命周期同步。
    internal static class BilibiliPipCoordinator
    {
        private static bool installed;

        internal static void Install()
        {
            if (installed)
            {
                return;
            }

            installed = true;
            BilibiliPlaybackController.Instance.FrameTick += OnFrameTick;
            BilibiliPlaybackController.Instance.PlaybackEnded += OnPlaybackEnded;
        }

        private static void OnPlaybackEnded()
        {
            Window_BilibiliPip pip = Find.WindowStack?.WindowOfType<Window_BilibiliPip>();
            if (pip != null && !pip.IsClosing)
            {
                pip.BeginFadeOutClose();
            }
        }

        private static void OnFrameTick()
        {
            WindowStack stack = Find.WindowStack;
            if (stack == null)
            {
                return;
            }

            Window_BilibiliPip pip = stack.WindowOfType<Window_BilibiliPip>();
            if (Current.ProgramState != ProgramState.Playing)
            {
                pip?.CloseImmediately();
                return;
            }

            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;
            bool tabVisible = BilibiliUplinkTabAdapter.IsBilibiliTabVisible();
            bool shouldShowPip = BilibiliUplinkMod.Enabled && controller.HasActiveMedia && !tabVisible;

            if (shouldShowPip)
            {
                if (pip == null)
                {
                    stack.Add(new Window_BilibiliPip());
                }
                else if (pip.IsClosing)
                {
                    pip.CancelFadeOutAndShow();
                }
            }
            else if (pip != null && !pip.IsClosing)
            {
                pip.BeginFadeOutClose();
            }
        }
    }
}
