using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Verse;

namespace NivarianBilibiliUplink
{
    public enum BilibiliQrPollStatus
    {
        WaitingScan,
        ScannedWaitingConfirm,
        Success,
        Expired,
        Error
    }

    public sealed class BilibiliQrGenerateResult
    {
        public string Url { get; }
        public string QrcodeKey { get; }

        public BilibiliQrGenerateResult(string url, string qrcodeKey)
        {
            Url = url;
            QrcodeKey = qrcodeKey;
        }
    }

    public sealed class BilibiliQrPollResult
    {
        public BilibiliQrPollStatus Status { get; }
        public string Message { get; }

        public BilibiliQrPollResult(BilibiliQrPollStatus status, string message = null)
        {
            Status = status;
            Message = message;
        }
    }

    // 管理 B 站官方二维码登录、云端注销与本地 DPAPI 加密会话。凭证仅在内存与 %LOCALAPPDATA% 密文中流转。
    public sealed class BilibiliAuthManager
    {
        public static readonly BilibiliAuthManager Instance = new BilibiliAuthManager();
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private const string Referer = "https://www.bilibili.com/";

        private readonly object stateLock = new object();
        private readonly HttpClient authClient;
        private BilibiliSessionSecret currentSecret;
        private bool loaded;
        private bool loggingOut;

        public bool IsLoggedIn
        {
            get
            {
                EnsureLoaded();
                lock (stateLock)
                {
                    return currentSecret != null && currentSecret.IsValid;
                }
            }
        }

        public bool IsLoggingOut
        {
            get
            {
                lock (stateLock)
                {
                    return loggingOut;
                }
            }
        }

        public event Action AuthStateChanged;

        private BilibiliAuthManager()
        {
            HttpClientHandler handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                UseCookies = false
            };

            authClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            authClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            authClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", Referer);
        }

        public void EnsureLoaded()
        {
            lock (stateLock)
            {
                if (loaded)
                {
                    return;
                }

                loaded = true;
                currentSecret = BilibiliAuthStore.Load();
            }
        }

        internal string GetCookieHeader()
        {
            EnsureLoaded();
            lock (stateLock)
            {
                if (currentSecret == null || !currentSecret.IsValid)
                {
                    return null;
                }

                List<string> parts = new List<string>(3)
                {
                    "SESSDATA=" + currentSecret.SessData
                };
                if (!string.IsNullOrWhiteSpace(currentSecret.BiliJct))
                {
                    parts.Add("bili_jct=" + currentSecret.BiliJct);
                }

                if (!string.IsNullOrWhiteSpace(currentSecret.DedeUserId))
                {
                    parts.Add("DedeUserID=" + currentSecret.DedeUserId);
                }

                return string.Join("; ", parts);
            }
        }

        public async Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken token)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "https://passport.bilibili.com/x/passport-login/web/qrcode/generate"))
            using (HttpResponseMessage response = await authClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                string payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                using (JsonDocument doc = JsonDocument.Parse(payload))
                {
                    JsonElement root = doc.RootElement;
                    int code = GetInt32(root, "code", -1);
                    if (code != 0 || !root.TryGetProperty("data", out JsonElement data))
                    {
                        throw new InvalidOperationException("Generate QR failed (code " + code + ").");
                    }

                    string url = GetString(data, "url");
                    string key = GetString(data, "qrcode_key");
                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
                    {
                        throw new InvalidOperationException("Bilibili returned an empty QR code payload.");
                    }

                    return new BilibiliQrGenerateResult(url, key);
                }
            }
        }

        public async Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(qrcodeKey))
            {
                return new BilibiliQrPollResult(BilibiliQrPollStatus.Expired);
            }

            string endpoint = "https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key=" + Uri.EscapeDataString(qrcodeKey);
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, endpoint))
            using (HttpResponseMessage response = await authClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                string payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                using (JsonDocument doc = JsonDocument.Parse(payload))
                {
                    JsonElement root = doc.RootElement;
                    int outerCode = GetInt32(root, "code", -1);
                    if (outerCode != 0 || !root.TryGetProperty("data", out JsonElement data))
                    {
                        return new BilibiliQrPollResult(BilibiliQrPollStatus.Error, "API code " + outerCode);
                    }

                    int statusCode = GetInt32(data, "code", -1);
                    if (statusCode == 86101)
                    {
                        return new BilibiliQrPollResult(BilibiliQrPollStatus.WaitingScan);
                    }

                    if (statusCode == 86090)
                    {
                        return new BilibiliQrPollResult(BilibiliQrPollStatus.ScannedWaitingConfirm);
                    }

                    if (statusCode == 86038)
                    {
                        return new BilibiliQrPollResult(BilibiliQrPollStatus.Expired);
                    }

                    if (statusCode == 0)
                    {
                        token.ThrowIfCancellationRequested();
                        string callbackUrl = GetString(data, "url");
                        BilibiliSessionSecret secret = ExtractSessionSecret(response, callbackUrl);
                        if (secret == null || !secret.IsValid)
                        {
                            return new BilibiliQrPollResult(BilibiliQrPollStatus.Error, "Session token missing in login response.");
                        }

                        token.ThrowIfCancellationRequested();
                        BilibiliAuthStore.Save(secret);
                        lock (stateLock)
                        {
                            loaded = true;
                            currentSecret = secret;
                        }

                        NotifyAuthStateChanged();
                        return new BilibiliQrPollResult(BilibiliQrPollStatus.Success);
                    }

                    return new BilibiliQrPollResult(BilibiliQrPollStatus.Error, "Login status code " + statusCode);
                }
            }
        }

        // 立即同步清空内存与本地 DPAPI 密文，随后后台尽力调 B 站官方注销接口使云端会话失效。
        public void LogoutAsync()
        {
            BilibiliSessionSecret snapshot;
            string cookieHeader;
            lock (stateLock)
            {
                if (loggingOut)
                {
                    return;
                }

                loggingOut = true;
                snapshot = currentSecret;
                cookieHeader = GetCookieHeaderUnsafe(snapshot);
                loaded = true;
                currentSecret = null;
            }

            // 先彻底删除本地密文并广播未登录，避免退游或并发请求残留旧凭证。
            BilibiliAuthStore.Delete();
            NotifyAuthStateChanged();

            Task.Run(async () =>
            {
                try
                {
                    if (snapshot != null && !string.IsNullOrWhiteSpace(snapshot.BiliJct) && !string.IsNullOrWhiteSpace(cookieHeader))
                    {
                        using (CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                        using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "https://passport.bilibili.com/login/exit/v2"))
                        {
                            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                            request.Content = new FormUrlEncodedContent(new[]
                            {
                                new KeyValuePair<string, string>("biliCSRF", snapshot.BiliJct)
                            });
                            using (HttpResponseMessage resp = await authClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                            {
                                // 忽略网络响应结果，本地密文已同步销毁。
                            }
                        }
                    }
                }
                catch
                {
                    // 网络失败绝不影响本地登出，也不输出任何凭证信息。
                }
                finally
                {
                    lock (stateLock)
                    {
                        loggingOut = false;
                    }
                }
            });
        }

        // 当 B 站接口明确返回未登录时调用，自动清除失效本地密文并转回未登录状态。
        internal void InvalidateExpiredSession()
        {
            bool hadSession;
            lock (stateLock)
            {
                hadSession = currentSecret != null && currentSecret.IsValid;
            }

            if (hadSession)
            {
                Log.Warning("[Nivarian Bilibili Uplink] 检测到 B 站登录凭证已过期或失效，已自动清除本地凭证。");
                ClearLocalSessionInternal();
            }
        }

        private void ClearLocalSessionInternal()
        {
            BilibiliAuthStore.Delete();
            lock (stateLock)
            {
                loaded = true;
                currentSecret = null;
                loggingOut = false;
            }

            NotifyAuthStateChanged();
        }

        private void NotifyAuthStateChanged()
        {
            try
            {
                AuthStateChanged?.Invoke();
            }
            catch
            {
            }
        }

        private static string GetCookieHeaderUnsafe(BilibiliSessionSecret secret)
        {
            if (secret == null || !secret.IsValid)
            {
                return null;
            }

            List<string> parts = new List<string>(3) { "SESSDATA=" + secret.SessData };
            if (!string.IsNullOrWhiteSpace(secret.BiliJct)) parts.Add("bili_jct=" + secret.BiliJct);
            if (!string.IsNullOrWhiteSpace(secret.DedeUserId)) parts.Add("DedeUserID=" + secret.DedeUserId);
            return string.Join("; ", parts);
        }

        private static BilibiliSessionSecret ExtractSessionSecret(HttpResponseMessage response, string callbackUrl)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string> setCookies))
            {
                foreach (string header in setCookies)
                {
                    int semi = header.IndexOf(';');
                    string pair = semi >= 0 ? header.Substring(0, semi) : header;
                    int eq = pair.IndexOf('=');
                    if (eq > 0)
                    {
                        string name = pair.Substring(0, eq).Trim();
                        string val = pair.Substring(eq + 1).Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            values[name] = val;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(callbackUrl) && Uri.TryCreate(callbackUrl, UriKind.Absolute, out Uri uri))
            {
                string query = uri.Query;
                if (!string.IsNullOrEmpty(query) && query[0] == '?')
                {
                    string[] pairs = query.Substring(1).Split('&');
                    for (int i = 0; i < pairs.Length; i++)
                    {
                        int eq = pairs[i].IndexOf('=');
                        if (eq <= 0) continue;
                        string name = Uri.UnescapeDataString(pairs[i].Substring(0, eq));
                        string val = Uri.UnescapeDataString(pairs[i].Substring(eq + 1));
                        if (!values.ContainsKey(name) && !string.IsNullOrEmpty(val))
                        {
                            values[name] = val;
                        }
                    }
                }
            }

            values.TryGetValue("SESSDATA", out string sessData);
            values.TryGetValue("bili_jct", out string biliJct);
            values.TryGetValue("DedeUserID", out string dedeUserId);

            return new BilibiliSessionSecret
            {
                SessData = sessData,
                BiliJct = biliJct,
                DedeUserId = dedeUserId,
                SavedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
        }

        private static string GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
                ? (prop.GetString() ?? string.Empty)
                : string.Empty;
        }

        private static int GetInt32(JsonElement element, string name, int fallback)
        {
            return element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int value)
                ? value
                : fallback;
        }
    }
}
