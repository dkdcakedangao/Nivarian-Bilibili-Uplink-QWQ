using Verse;

namespace NivarianBilibiliUplink
{
    // 随当前存档驱动真实时间播放，保证游戏暂停期间视频流畅推进，切档时自动重置。
    public sealed class BilibiliPlaybackGameComponent : GameComponent
    {
        private readonly Game game;

        public BilibiliPlaybackGameComponent(Game game)
        {
            this.game = game;
        }

        public override void FinalizeInit()
        {
            BilibiliPlaybackController.Instance.EnsureInitialized(game);
        }

        public override void GameComponentUpdate()
        {
            BilibiliPlaybackController.Instance.Update();
        }
    }
}
