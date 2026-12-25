using System;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // 每次点击登录前必弹一次的风险免责声明，绝不跳过或记忆“不再提示”。
    internal sealed class Dialog_BilibiliLoginDisclaimer : Window
    {
        private readonly Action onConfirmed;
        private Vector2 scrollPos;

        public override Vector2 InitialSize => new Vector2(540f, 400f);

        internal Dialog_BilibiliLoginDisclaimer(Action onConfirmed)
        {
            this.onConfirmed = onConfirmed;
            forcePause = true;
            doCloseX = true;
            closeOnCancel = true;
            closeOnAccept = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;
            onlyOneOfTypeAllowed = true;
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Color prevColor = GUI.color;
            try
            {
                GUI.color = ColorLibrary.RedReadable;
                Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 34f), "NBU_DisclaimerTitle".Translate());
            }
            finally
            {
                GUI.color = prevColor;
                Text.Font = GameFont.Small;
            }

            float buttonHeight = 36f;
            float buttonAreaY = inRect.yMax - buttonHeight;
            Rect bodyOuter = new Rect(inRect.x, inRect.y + 42f, inRect.width, buttonAreaY - inRect.y - 54f);
            string bodyText = "NBU_DisclaimerBody".Translate();
            float textHeight = Text.CalcHeight(bodyText, bodyOuter.width - 20f) + 12f;
            Rect viewRect = new Rect(0f, 0f, bodyOuter.width - 16f, Mathf.Max(bodyOuter.height, textHeight));

            Widgets.BeginScrollView(bodyOuter, ref scrollPos, viewRect);
            Widgets.Label(viewRect, bodyText);
            Widgets.EndScrollView();

            float btnWidth = (inRect.width - 12f) * 0.5f;
            Rect cancelRect = new Rect(inRect.x, buttonAreaY, btnWidth, buttonHeight);
            Rect confirmRect = new Rect(cancelRect.xMax + 12f, buttonAreaY, btnWidth, buttonHeight);

            if (Widgets.ButtonText(cancelRect, "NBU_BtnCancel".Translate()))
            {
                Close();
                return;
            }

            if (Widgets.ButtonText(confirmRect, "NBU_DisclaimerConfirm".Translate()))
            {
                Close();
                onConfirmed?.Invoke();
            }
        }
    }
}
