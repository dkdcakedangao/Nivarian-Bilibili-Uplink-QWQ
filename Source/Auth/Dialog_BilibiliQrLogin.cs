using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using RimWorld;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // 180 秒时效的官方二维码扫码登录窗；过期后立即销毁二维码，重登须关闭并重新走免责声明确认。
    internal sealed class Dialog_BilibiliQrLogin : Window
    {
        private const float QrLifetimeSeconds = 180f;
        private const float PollIntervalSeconds = 2.0f;

        private enum UiStage
        {
            Generating,
            WaitingScan,
            ScannedWaitingConfirm,
            Success,
            Expired,
            Error
        }

        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private CancellationTokenSource cts;
        private Texture2D qrTexture;
        private string qrcodeKey;
        private UiStage stage = UiStage.Generating;
        private string errorMessage;
        private float expiresAtRealtime;
        private float nextPollRealtime;
        private bool pollInFlight;

        public override Vector2 InitialSize => new Vector2(420f, 480f);

        internal Dialog_BilibiliQrLogin()
        {
            forcePause = true;
            doCloseX = true;
            closeOnCancel = true;
            closeOnAccept = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;
            onlyOneOfTypeAllowed = true;
        }

        public override void PostOpen()
        {
            base.PostOpen();
            StartGenerateQr();
        }

        public override void PreClose()
        {
            CancelAndDisposeQr();
            base.PreClose();
        }

        public override void WindowUpdate()
        {
            base.WindowUpdate();

            while (mainThreadQueue.TryDequeue(out Action action))
            {
                try
                {
                    action();
                }
                catch (Exception error)
                {
                    stage = UiStage.Error;
                    errorMessage = error.Message;
                }
            }

            if (stage == UiStage.WaitingScan || stage == UiStage.ScannedWaitingConfirm)
            {
                float remaining = expiresAtRealtime - Time.realtimeSinceStartup;
                if (remaining <= 0f)
                {
                    MarkExpired();
                    return;
                }

                if (!pollInFlight && Time.realtimeSinceStartup >= nextPollRealtime && !string.IsNullOrEmpty(qrcodeKey))
                {
                    StartPollOnce();
                }
            }
        }

        public override void DoWindowContents(Rect inRect)
        {
            TextAnchor prevAnchor = Text.Anchor;
            GameFont prevFont = Text.Font;
            Color prevColor = GUI.color;
            try
            {
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 32f), "NBU_QrLoginTitle".Translate());
                Text.Font = GameFont.Small;

                float qrSize = 240f;
                Rect qrBox = new Rect(inRect.center.x - qrSize * 0.5f, inRect.y + 44f, qrSize, qrSize);
                Widgets.DrawBoxSolid(qrBox, new Color(0.08f, 0.10f, 0.13f, 0.95f));
                GUI.color = new Color(0.28f, 0.45f, 0.54f, 0.85f);
                Widgets.DrawBox(qrBox, 1);
                GUI.color = Color.white;

                if (qrTexture != null && (stage == UiStage.WaitingScan || stage == UiStage.ScannedWaitingConfirm))
                {
                    GUI.DrawTexture(qrBox.ContractedBy(8f), qrTexture, ScaleMode.ScaleToFit, false);
                }
                else
                {
                    Text.Anchor = TextAnchor.MiddleCenter;
                    GUI.color = stage == UiStage.Error || stage == UiStage.Expired ? ColorLibrary.RedReadable : Color.white;
                    string boxText = stage == UiStage.Generating
                        ? "NBU_QrGenerating".Translate().ToString()
                        : stage == UiStage.Expired
                            ? "NBU_QrExpiredBox".Translate().ToString()
                            : stage == UiStage.Success
                                ? "NBU_QrLoginSuccess".Translate().ToString()
                                : "NBU_QrErrorBox".Translate().ToString();
                    Widgets.Label(qrBox.ContractedBy(14f), boxText);
                    GUI.color = Color.white;
                }

                Rect statusRect = new Rect(inRect.x, qrBox.yMax + 14f, inRect.width, 64f);
                Text.Anchor = TextAnchor.MiddleCenter;
                DrawStatusText(statusRect);

                Rect securityRect = new Rect(inRect.x, statusRect.yMax + 4f, inRect.width, 38f);
                GUI.color = new Color(0.72f, 0.80f, 0.86f, 0.9f);
                Text.Font = GameFont.Tiny;
                Widgets.Label(securityRect, "NBU_QrSecurityNote".Translate());
                Text.Font = GameFont.Small;
                GUI.color = Color.white;

                Rect closeBtn = new Rect(inRect.center.x - 75f, inRect.yMax - 36f, 150f, 36f);
                if (Widgets.ButtonText(closeBtn, "Close".Translate()))
                {
                    Close();
                }
            }
            finally
            {
                Text.Anchor = prevAnchor;
                Text.Font = prevFont;
                GUI.color = prevColor;
            }
        }

        private void DrawStatusText(Rect rect)
        {
            int remainingSec = Mathf.Max(0, Mathf.CeilToInt(expiresAtRealtime - Time.realtimeSinceStartup));
            switch (stage)
            {
                case UiStage.Generating:
                    Widgets.Label(rect, "NBU_QrGenerating".Translate());
                    break;
                case UiStage.WaitingScan:
                    Widgets.Label(rect, "NBU_QrWaitingScan".Translate(remainingSec));
                    break;
                case UiStage.ScannedWaitingConfirm:
                    GUI.color = new Color(0.25f, 0.90f, 0.92f, 1f);
                    Widgets.Label(rect, "NBU_QrScannedConfirm".Translate(remainingSec));
                    GUI.color = Color.white;
                    break;
                case UiStage.Expired:
                    GUI.color = ColorLibrary.RedReadable;
                    Widgets.Label(rect, "NBU_QrExpiredTip".Translate());
                    GUI.color = Color.white;
                    break;
                case UiStage.Success:
                    GUI.color = ColorLibrary.Green;
                    Widgets.Label(rect, "NBU_QrLoginSuccess".Translate());
                    GUI.color = Color.white;
                    break;
                default:
                    GUI.color = ColorLibrary.RedReadable;
                    Widgets.Label(rect, "NBU_QrErrorTip".Translate(errorMessage ?? "Unknown error"));
                    GUI.color = Color.white;
                    break;
            }
        }

        private void StartGenerateQr()
        {
            CancelAndDisposeQr();
            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            stage = UiStage.Generating;
            errorMessage = null;

            Task.Run(async () =>
            {
                try
                {
                    BilibiliQrGenerateResult result = await BilibiliAuthManager.Instance.GenerateQrCodeAsync(token).ConfigureAwait(false);
                    mainThreadQueue.Enqueue(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        DestroyQrTexture();
                        qrTexture = QrCodeEncoder.CreateTexture(result.Url, pixelsPerModule: 6, quietZoneModules: 4);
                        qrcodeKey = result.QrcodeKey;
                        expiresAtRealtime = Time.realtimeSinceStartup + QrLifetimeSeconds;
                        nextPollRealtime = Time.realtimeSinceStartup + PollIntervalSeconds;
                        stage = UiStage.WaitingScan;
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error)
                {
                    string message = error.GetBaseException().Message;
                    mainThreadQueue.Enqueue(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        stage = UiStage.Error;
                        errorMessage = message;
                    });
                }
            }, token);
        }

        private void StartPollOnce()
        {
            if (cts == null || cts.IsCancellationRequested)
            {
                return;
            }

            pollInFlight = true;
            string key = qrcodeKey;
            CancellationToken token = cts.Token;

            Task.Run(async () =>
            {
                try
                {
                    BilibiliQrPollResult result = await BilibiliAuthManager.Instance.PollQrCodeAsync(key, token).ConfigureAwait(false);
                    mainThreadQueue.Enqueue(() =>
                    {
                        pollInFlight = false;
                        if (token.IsCancellationRequested) return;
                        nextPollRealtime = Time.realtimeSinceStartup + PollIntervalSeconds;

                        switch (result.Status)
                        {
                            case BilibiliQrPollStatus.WaitingScan:
                                stage = UiStage.WaitingScan;
                                break;
                            case BilibiliQrPollStatus.ScannedWaitingConfirm:
                                stage = UiStage.ScannedWaitingConfirm;
                                break;
                            case BilibiliQrPollStatus.Expired:
                                MarkExpired();
                                break;
                            case BilibiliQrPollStatus.Success:
                                stage = UiStage.Success;
                                CancelAndDisposeQr();
                                Messages.Message("NBU_QrLoginSuccessToast".Translate(), MessageTypeDefOf.PositiveEvent, historical: false);
                                Close();
                                break;
                            default:
                                stage = UiStage.Error;
                                errorMessage = result.Message;
                                CancelAndDisposeQr();
                                break;
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    mainThreadQueue.Enqueue(() => pollInFlight = false);
                }
                catch (Exception error)
                {
                    string errorType = error.GetBaseException().GetType().Name;
                    mainThreadQueue.Enqueue(() =>
                    {
                        pollInFlight = false;
                        if (token.IsCancellationRequested) return;
                        nextPollRealtime = Time.realtimeSinceStartup + PollIntervalSeconds;
                        // 仅记异常类型名，避免可能携带 qrcode_key URL 的原始异常消息落入日志。
                        Log.Warning("[Nivarian Bilibili Uplink] 扫码状态轮询异常 (" + errorType + ")。");
                    });
                }
            }, token);
        }

        private void MarkExpired()
        {
            stage = UiStage.Expired;
            CancelAndDisposeQr();
        }

        private void CancelAndDisposeQr()
        {
            qrcodeKey = null;
            pollInFlight = false;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                    cts.Dispose();
                }
                catch
                {
                }

                cts = null;
            }

            DestroyQrTexture();
        }

        private void DestroyQrTexture()
        {
            if (qrTexture != null)
            {
                try
                {
                    UnityEngine.Object.Destroy(qrTexture);
                }
                catch
                {
                }

                qrTexture = null;
            }
        }
    }
}
